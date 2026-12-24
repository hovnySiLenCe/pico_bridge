using PicoBridge.Network;
using PicoBridge.Tracking;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.XR.Interaction.Toolkit;

namespace PicoBridge.UI
{
    public class PicoBridgePanelController : MonoBehaviour
    {
        [SerializeField] private PicoBridgeManager manager;
        [SerializeField] private PicoBridgePanelView view;
        [SerializeField] private float refreshInterval = 0.25f;
        [SerializeField, Range(MinUiOpacity, 1f)] private float uiOpacity = 1f;
        [SerializeField] private bool uiCollapsed;

        private float _refreshTimer;
        private bool _cameraPreviewRequested;
        private Vector2Int _requestedVideoSize;
        private bool _cameraSignalVisible;
        private bool _hasExpandedRect;
        private Vector2 _expandedAnchorMin;
        private Vector2 _expandedAnchorMax;
        private Vector2 _expandedPivot;
        private Vector2 _expandedSizeDelta;
        private Vector2 _expandedAnchoredPosition;
        private float _extraContentHeight;
        private HeadGazeCanvasFollower _follower;
        private Button _followButton;
        private TMP_Text _followLabel;
        private ScreenRecorder _recorder;
        private Button _recordButton;
        private TMP_Text _recordLabel;
        private Color _recordIdleColor;
        private XRRayInteractor[] _rays = new XRRayInteractor[0];
        private float _nextRayLookup;

        private const float MinUiOpacity = 0.05f;
        private const string FollowHeadPrefKey = "PicoBridge.PanelFollowHead";  // 0 = fixed in the world (default)
        private static readonly Vector2 FollowButtonSize = new Vector2(96f, 34f);
        private const float FollowButtonGap = 8f;
        private const float CollapseExpandedRotationZ = -90f;
        private const float CollapseCollapsedRotationZ = 90f;
        private static readonly Vector2 CollapsedAnchor = new Vector2(0.5f, 0f);
        private static readonly Vector2 CollapsedSize = new Vector2(64f, 44f);
        private static readonly Vector2 CompactPanelAnchor = new Vector2(0.5f, 0f);
        private static readonly Vector2 CompactPanelSize = new Vector2(860f, 310f);
        private static readonly Vector2 CompactPanelPosition = new Vector2(0f, 20f);
        private static readonly Color PreviewEmptyColor = new Color(0.018f, 0.023f, 0.026f, 0.72f);
        private static readonly Color DisconnectedColor = new Color(0.88f, 0.22f, 0.29f, 1f);
        private static readonly Color ConnectingColor = new Color(0.96f, 0.63f, 0.16f, 1f);
        private static readonly Color ConnectedColor = new Color(0.16f, 0.74f, 0.43f, 1f);
        private static readonly Color SignalInactiveColor = new Color(0.16f, 0.19f, 0.205f, 1f);
        private static readonly Color TextColor = new Color(0.94f, 0.975f, 0.985f, 1f);
        private static readonly Color MutedTextColor = new Color(0.66f, 0.72f, 0.75f, 1f);
        private static readonly TrackingSignalKind[] TrackingSignals =
        {
            TrackingSignalKind.Head,
            TrackingSignalKind.LeftController,
            TrackingSignalKind.RightController,
            TrackingSignalKind.LeftHand,
            TrackingSignalKind.RightHand,
            TrackingSignalKind.Body,
            TrackingSignalKind.Motion
        };
        private void Awake()
        {
            if (view == null)
                view = GetComponent<PicoBridgePanelView>();
            if (manager == null)
                manager = FindObjectOfType<PicoBridgeManager>();

            CaptureExpandedRect();
            ConfigureOpacityControl();
            ConfigureCollapseControl();
            ConfigureFollowControl();
            ConfigureRecordControl();
            ApplyCollapseState();
        }

        private void Start()
        {
            EnableAutomaticTrackingStreams();
            RefreshAll();
        }

        private void OnDisable()
        {
            UiHover.Left = UiHover.Right = false;
            UiHover.LeftHand = UiHover.RightHand = false;
            if (_cameraPreviewRequested)
                manager?.WebRtcCamera?.StopPreview();

            _cameraPreviewRequested = false;
        }

        private void OnDestroy()
        {
            if (view != null && view.uiOpacitySlider != null)
                view.uiOpacitySlider.onValueChanged.RemoveListener(SetUiOpacity);
            if (view != null && view.collapseButton != null)
                view.collapseButton.onClick.RemoveListener(ToggleCollapsed);
            if (_followButton != null)
                _followButton.onClick.RemoveListener(ToggleFollowHead);
            if (_recordButton != null)
                _recordButton.onClick.RemoveListener(ToggleRecording);
        }

        private void Update()
        {
            if (manager == null)
                manager = FindObjectOfType<PicoBridgeManager>();

            EnableAutomaticTrackingStreams();
            UpdateAutomaticCameraPreview();
            UpdateFollowButtonHover();
            RefreshRecordButton();

            _refreshTimer += Time.deltaTime;
            if (_refreshTimer < refreshInterval)
                return;

            _refreshTimer = 0f;
            RefreshAll();
        }

        private void EnableAutomaticTrackingStreams()
        {
            if (manager == null)
                return;

            manager.sendHead = true;
            manager.sendControllers = true;
            manager.sendHands = true;
            manager.sendBody = true;
            manager.sendMotion = true;
        }

        private void UpdateAutomaticCameraPreview()
        {
            if (manager == null || manager.WebRtcCamera == null)
                return;

            if (!manager.AllowPcVideoPreview || !manager.AutoRequestPcVideoPreview)
            {
                if (_cameraPreviewRequested || manager.WebRtcCamera.IsActive)
                    manager.WebRtcCamera.StopPreview();

                _cameraPreviewRequested = false;
                return;
            }

            if (!manager.IsConnected || manager.TcpClient == null)
            {
                if (_cameraPreviewRequested || manager.WebRtcCamera.IsActive)
                    manager.WebRtcCamera.StopPreview();

                _cameraPreviewRequested = false;
                return;
            }

            var size = new Vector2Int(manager.VideoWidth, manager.VideoHeight);
            bool resized = _cameraPreviewRequested && size != _requestedVideoSize;
            if (_cameraPreviewRequested && !resized && !manager.WebRtcCamera.ShouldRetry)
                return;

            _cameraPreviewRequested = true;
            _requestedVideoSize = size;
            // Bitrate scales with the pixel count: 8 Mbit/s at 1280x720.
            int bitrate = Mathf.RoundToInt(8f * 1024f * 1024f * size.x * size.y / (1280f * 720f));
            manager.WebRtcCamera.StartPreview(manager.TcpClient, size.x, size.y, 30, bitrate);
        }

        private void RefreshAll()
        {
            if (view == null)
                return;

            RefreshConnectionStatus();
            RefreshTrackingStatus();
            RefreshCameraStatus();
        }

        private void RefreshConnectionStatus()
        {
            var state = manager != null && manager.TcpClient != null ? manager.TcpClient.State : SocketState.None;
            bool connected = manager != null && manager.IsConnected;
            bool connecting = state == SocketState.Connecting;
            string status = connected ? "Connected" : connecting ? "Connecting" : "Disconnected";
            Color color = connected ? ConnectedColor : connecting ? ConnectingColor : DisconnectedColor;

            if (view.statusPillImage != null)
                view.statusPillImage.color = color;
            if (view.statusPillText != null)
                view.statusPillText.text = status;
            if (view.endpointText != null)
            {
                view.endpointText.gameObject.SetActive(true);
                view.endpointText.text = manager != null ? $"{manager.serverAddress}:{manager.serverPort}" : "Endpoint waiting";
                view.endpointText.color = connected ? TextColor : MutedTextColor;
            }
        }

        private void RefreshTrackingStatus()
        {
            if (view.trackingSignalImages == null || view.trackingSignalLabels == null)
                return;

            for (int i = 0; i < TrackingSignals.Length; i++)
            {
                bool active = manager != null && TrackingSignalStatus.HasValidSignal(TrackingSignals[i]);
                if (i < view.trackingSignalImages.Length && view.trackingSignalImages[i] != null)
                    view.trackingSignalImages[i].color = active ? ConnectedColor : SignalInactiveColor;
                if (i < view.trackingSignalLabels.Length && view.trackingSignalLabels[i] != null)
                    view.trackingSignalLabels[i].color = active ? TextColor : MutedTextColor;
            }
        }

        private void RefreshCameraStatus()
        {
            bool connected = manager != null && manager.IsConnected;
            var camera = manager != null ? manager.WebRtcCamera : null;
            bool hasSignal = connected && camera != null && camera.HasVideoSignal;
            var texture = hasSignal ? camera.Texture : null;
            var previewRoot = ResolveCameraPreviewRoot();

            if (previewRoot != null && previewRoot.gameObject.activeSelf != hasSignal)
                previewRoot.gameObject.SetActive(hasSignal);
            if (_cameraSignalVisible != hasSignal)
            {
                _cameraSignalVisible = hasSignal;
                ApplyCollapseState();
            }

            if (view.cameraPreviewImage != null)
            {
                view.cameraPreviewImage.texture = texture;
                view.cameraPreviewImage.color = texture != null ? Color.white : PreviewEmptyColor;
            }

            if (view.cameraStatusText != null)
            {
                if (!connected)
                    view.cameraStatusText.text = "Video idle";
                else if (!manager.AllowPcVideoPreview)
                    view.cameraStatusText.text = "Video disabled by PC";
                else if (hasSignal)
                    view.cameraStatusText.text = camera.LastFrameIntervalMs > 0f
                        ? $"Video live  {camera.FrameCount}  {camera.LastFrameIntervalMs:0} ms"
                        : $"Video live  {camera.FrameCount}";
                else
                    view.cameraStatusText.text = camera != null ? camera.Status : "Video waiting";
            }
        }

        private RectTransform ResolveCameraPreviewRoot()
        {
            if (view == null)
                return null;
            if (view.cameraPreviewRoot != null)
                return view.cameraPreviewRoot;
            if (view.cameraPreviewImage == null)
                return null;

            var imageTransform = view.cameraPreviewImage.rectTransform;
            if (imageTransform.parent is RectTransform previewRoot)
            {
                view.cameraPreviewRoot = previewRoot;
                return previewRoot;
            }

            view.cameraPreviewRoot = imageTransform;
            return view.cameraPreviewRoot;
        }

        private void ConfigureOpacityControl()
        {
            if (view == null)
                return;

            if (view.rootCanvasGroup == null)
                view.rootCanvasGroup = GetComponent<CanvasGroup>();

            if (view.rootCanvasGroup != null)
            {
                uiOpacity = Mathf.Clamp(uiOpacity, MinUiOpacity, 1f);
                view.rootCanvasGroup.alpha = uiOpacity;
                view.rootCanvasGroup.interactable = true;
                view.rootCanvasGroup.blocksRaycasts = true;
            }

            if (view.uiOpacitySlider == null)
                return;

            view.uiOpacitySlider.minValue = MinUiOpacity;
            view.uiOpacitySlider.maxValue = 1f;
            view.uiOpacitySlider.wholeNumbers = false;
            view.uiOpacitySlider.SetValueWithoutNotify(uiOpacity);
            view.uiOpacitySlider.onValueChanged.RemoveListener(SetUiOpacity);
            view.uiOpacitySlider.onValueChanged.AddListener(SetUiOpacity);
        }

        private void SetUiOpacity(float value)
        {
            uiOpacity = Mathf.Clamp(value, MinUiOpacity, 1f);
            if (view != null && view.rootCanvasGroup != null)
                view.rootCanvasGroup.alpha = uiOpacity;
        }

        private void ConfigureCollapseControl()
        {
            if (view == null || view.collapseButton == null)
                return;

            view.collapseButton.onClick.RemoveListener(ToggleCollapsed);
            view.collapseButton.onClick.AddListener(ToggleCollapsed);
        }

        /// <summary>
        /// A "Fixed / Follow" button right of the collapse button (a copy of it, so it looks the
        /// same and stays visible when collapsed): Fixed leaves the panel where it is in the world
        /// (placed in front of the head once at start), Follow makes it follow the head again.
        /// The choice is remembered.
        /// </summary>
        private void ConfigureFollowControl()
        {
            if (view == null || view.collapseButton == null)
                return;
            _follower = GetComponentInParent<HeadGazeCanvasFollower>();
            if (_follower == null)
                _follower = FindObjectOfType<HeadGazeCanvasFollower>();
            if (_follower == null)
                return;

            _follower.FollowHeadGaze = PlayerPrefs.GetInt(FollowHeadPrefKey, 0) != 0;

            _followButton = CreateBadgeButton("FollowHeadBadge", 1f, out _followLabel);
            _followButton.onClick.AddListener(ToggleFollowHead);
            RefreshFollowLabel();
        }

        /// <summary>
        /// A "Record" button left of the collapse button, the mirror image of Fixed / Follow:
        /// records what the wearer sees (ScreenRecorder). Red with the running time while recording.
        /// </summary>
        private void ConfigureRecordControl()
        {
            if (view == null || view.collapseButton == null)
                return;
            _recorder = gameObject.AddComponent<ScreenRecorder>();
            _recordButton = CreateBadgeButton("RecordBadge", -1f, out _recordLabel);
            _recordIdleColor = _recordButton.image.color;
            _recordButton.onClick.AddListener(ToggleRecording);
            RefreshRecordButton();
        }

        private void ToggleRecording()
        {
            _recorder.Toggle();
            RefreshRecordButton();
        }

        private void RefreshRecordButton()
        {
            if (_recordButton == null)
                return;

            string text;
            switch (_recorder.State)
            {
                case ScreenRecorder.RecordState.Starting: text = "Start..."; break;
                case ScreenRecorder.RecordState.Recording:
                    int seconds = Mathf.FloorToInt(_recorder.Seconds);
                    text = $"REC {seconds / 60}:{seconds % 60:00}";
                    break;
                case ScreenRecorder.RecordState.Stopping: text = "Saving..."; break;
                case ScreenRecorder.RecordState.Failed: text = "Failed"; break;
                default: text = "Record"; break;
            }
            if (_recordLabel.text != text)
                _recordLabel.text = text;
            bool red = _recorder.State == ScreenRecorder.RecordState.Recording
                       || _recorder.State == ScreenRecorder.RecordState.Stopping;
            _recordButton.image.color = red ? DisconnectedColor : _recordIdleColor;
        }

        /// <summary>A text button beside the collapse button (a copy of it), right (side 1) or
        /// left (side -1) of it at the same distance.</summary>
        private Button CreateBadgeButton(string name, float side, out TMP_Text label)
        {
            var badge = (RectTransform)view.collapseButton.transform;
            var copy = Instantiate(badge.gameObject, badge.parent, false);
            copy.name = name;
            foreach (Transform child in copy.transform)
                Destroy(child.gameObject);  // the collapse arrow
            var rect = (RectTransform)copy.transform;
            rect.sizeDelta = FollowButtonSize;
            float offset = (badge.sizeDelta.x + FollowButtonSize.x) * 0.5f + FollowButtonGap;
            rect.anchoredPosition = badge.anchoredPosition + new Vector2(side * offset, 0f);

            var labelGo = new GameObject("Label", typeof(RectTransform));
            labelGo.layer = copy.layer;
            var labelRect = (RectTransform)labelGo.transform;
            labelRect.SetParent(rect, false);
            labelRect.anchorMin = Vector2.zero;
            labelRect.anchorMax = Vector2.one;
            labelRect.offsetMin = Vector2.zero;
            labelRect.offsetMax = Vector2.zero;
            label = labelGo.AddComponent<TextMeshProUGUI>();
            if (view.endpointText != null)
            {
                label.font = view.endpointText.font;
                label.fontSharedMaterial = view.endpointText.fontSharedMaterial;
            }
            label.fontSize = 18f;
            label.fontStyle = FontStyles.Bold;
            label.alignment = TextAlignmentOptions.Center;
            label.color = TextColor;
            label.enableWordWrapping = false;
            label.raycastTarget = false;

            var button = copy.GetComponent<Button>();
            button.onClick = new Button.ButtonClickedEvent();
            return button;
        }

        /// <summary>
        /// Which controller's ray rests on the Fixed / Follow or the Record button (UiHover, sent with that
        /// controller's tracking data): the PC then ignores that controller for teleop, so aiming
        /// at and clicking the button only works the button. A hand's ray counts on every control
        /// of the panel: its click is a pinch, which would also move the gripper.
        /// </summary>
        private void UpdateFollowButtonHover()
        {
            bool left = false, right = false, leftHand = false, rightHand = false;
            if (_followButton != null && _followButton.isActiveAndEnabled)
            {
                if (_rays.Length == 0 && Time.unscaledTime >= _nextRayLookup)
                {
                    _rays = FindObjectsOfType<XRRayInteractor>(true);  // hand rays are off until tracked
                    _nextRayLookup = Time.unscaledTime + 1f;
                }
                foreach (var ray in _rays)
                {
                    if (ray == null || !ray.isActiveAndEnabled)
                        continue;
                    if (!ray.TryGetCurrentUIRaycastResult(out var hit) || hit.gameObject == null)
                        continue;
                    if (ray.xrController is HandRayController hand)
                    {
                        if (hit.gameObject.GetComponentInParent<Selectable>() == null)
                            continue;
                        if (hand.IsLeft) leftHand = true;
                        else rightHand = true;
                        continue;
                    }
                    if (!hit.gameObject.transform.IsChildOf(_followButton.transform) &&
                        (_recordButton == null || !hit.gameObject.transform.IsChildOf(_recordButton.transform)))
                        continue;
                    switch (UiHover.SideOf(ray.transform))
                    {
                        case UiHover.Side.Left: left = true; break;
                        case UiHover.Side.Right: right = true; break;
                        default: left = right = true; break;  // side unknown: hold both
                    }
                }
            }
            UiHover.Left = left;
            UiHover.Right = right;
            UiHover.LeftHand = leftHand;
            UiHover.RightHand = rightHand;
        }

        private void ToggleFollowHead()
        {
            if (_follower == null)
                return;

            _follower.FollowHeadGaze = !_follower.FollowHeadGaze;
            SaveFollowChoice();
        }

        private void SaveFollowChoice()
        {
            PlayerPrefs.SetInt(FollowHeadPrefKey, _follower.FollowHeadGaze ? 1 : 0);
            PlayerPrefs.Save();
            RefreshFollowLabel();
        }


        private void RefreshFollowLabel()
        {
            if (_followLabel != null && _follower != null)
                _followLabel.text = _follower.FollowHeadGaze ? "Follow" : "Fixed";
        }

        private void ToggleCollapsed()
        {
            uiCollapsed = !uiCollapsed;
            ApplyCollapseState();
        }

        private void ApplyCollapseState()
        {
            if (view == null)
                return;

            if (view.panelContentRoot != null)
                view.panelContentRoot.gameObject.SetActive(!uiCollapsed);
            if (view.panelImage != null)
                view.panelImage.enabled = !uiCollapsed;
            if (view.collapseButtonIcon != null)
            {
                float rotationZ = uiCollapsed ? CollapseCollapsedRotationZ : CollapseExpandedRotationZ;
                view.collapseButtonIcon.rectTransform.localRotation = Quaternion.Euler(0f, 0f, rotationZ);
            }

            var root = GetComponent<RectTransform>();
            if (root == null)
                return;

            if (uiCollapsed)
                SetCollapsedRect(root);
            else if (_cameraSignalVisible)
                RestoreExpandedRect(root, _extraContentHeight);
            else
                SetCompactRect(root, _extraContentHeight);
        }

        /// <summary>Height added to the panel for a row shown in its content (the teleop notices),
        /// so the video keeps its size.</summary>
        public void SetExtraContentHeight(float height)
        {
            height = Mathf.Max(0f, height);
            if (Mathf.Approximately(height, _extraContentHeight))
                return;

            _extraContentHeight = height;
            ApplyCollapseState();
        }

        private void CaptureExpandedRect()
        {
            var rectTransform = GetComponent<RectTransform>();
            if (rectTransform == null)
                return;

            _expandedAnchorMin = rectTransform.anchorMin;
            _expandedAnchorMax = rectTransform.anchorMax;
            _expandedPivot = rectTransform.pivot;
            _expandedSizeDelta = rectTransform.sizeDelta;
            _expandedAnchoredPosition = rectTransform.anchoredPosition;
            _hasExpandedRect = true;
        }

        private void RestoreExpandedRect(RectTransform rectTransform, float extraHeight)
        {
            if (!_hasExpandedRect)
                return;

            rectTransform.anchorMin = _expandedAnchorMin;
            rectTransform.anchorMax = _expandedAnchorMax;
            rectTransform.pivot = _expandedPivot;
            rectTransform.sizeDelta = _expandedSizeDelta + new Vector2(0f, extraHeight);
            rectTransform.anchoredPosition = _expandedAnchoredPosition;
        }

        private static void SetCollapsedRect(RectTransform rectTransform)
        {
            rectTransform.anchorMin = CollapsedAnchor;
            rectTransform.anchorMax = CollapsedAnchor;
            rectTransform.pivot = CollapsedAnchor;
            rectTransform.anchoredPosition = new Vector2(0f, 20f);
            rectTransform.sizeDelta = CollapsedSize;
        }

        private static void SetCompactRect(RectTransform rectTransform, float extraHeight)
        {
            rectTransform.anchorMin = CompactPanelAnchor;
            rectTransform.anchorMax = CompactPanelAnchor;
            rectTransform.pivot = CompactPanelAnchor;
            rectTransform.anchoredPosition = CompactPanelPosition;
            rectTransform.sizeDelta = CompactPanelSize + new Vector2(0f, extraHeight);
        }
    }
}
