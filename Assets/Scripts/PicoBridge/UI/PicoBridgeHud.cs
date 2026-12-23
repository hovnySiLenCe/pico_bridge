using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace PicoBridge.UI
{
    /// <summary>
    /// Text from the PC in a row of the panel just below the video (above the signals / video status
    /// box): a "status" cell (refreshed by the PC: reach limits, head view locked, why teleop is not
    /// running) and a "message" cell (one-off messages). Each cell falls back to a muted placeholder
    /// when its duration runs out, so stale text vanishes when the PC stops.
    /// Below it a second row (once the PC has sent it) says what each button or gesture does, one
    /// cell each: the button on top, its function under it.
    /// The row is built at runtime (no scene or prefab change) in the panel's own style: the cells
    /// copy the endpoint cell's background, outline and font, the colours are the panel's. It lives
    /// in the panel content, so collapsing the panel hides it; it shows only while the PC is
    /// connected, and the panel grows by its height then, so the video keeps its size.
    /// </summary>
    public class PicoBridgeHud : MonoBehaviour
    {
        private const float RowHeight = 56f;
        private const float CellSpacing = 14f;
        private const float MaxFontSize = 22f;
        private const float MinFontSize = 14f;
        private const float ControlsSpacing = 6f;
        private const float ControlsPadding = 7f;
        private const float ControlsFontSize = 20f;
        private const string StatusPlaceholder = "No warnings";
        private const string MessagePlaceholder = "No messages";
        private static readonly Color TextColor = new Color(0.94f, 0.975f, 0.985f, 1f);
        private static readonly Color MutedTextColor = new Color(0.66f, 0.72f, 0.75f, 1f);
        private static readonly Color WarnColor = new Color(0.96f, 0.63f, 0.16f, 1f);
        private static readonly Color ErrorColor = new Color(0.88f, 0.22f, 0.29f, 1f);
        private static readonly Color FallbackSurfaceColor = new Color(0.086f, 0.102f, 0.112f, 0.92f);

        private class Cell
        {
            public TMP_Text text;
            public string placeholder;
            public float until = -1f;
        }

        private PicoBridgeManager _manager;
        private PicoBridgePanelView _view;
        private PicoBridgePanelController _controller;
        private GameObject _row;
        private float _rowExtraHeight;
        private Cell _status;
        private Cell _message;
        private RectTransform _controlsRow;
        private readonly List<TMP_Text> _controls = new List<TMP_Text>();
        private string _controlsItems = "";
        private float _controlsWidth = -1f;  // the row width the cells were fitted to

        /// <summary>What each button or gesture does: "button=function|button=function|...";
        /// stays until replaced, cleared (empty) or disconnected.</summary>
        public void ShowControls(string items)
        {
            items = items ?? "";
            if (!EnsureBuilt() || items == _controlsItems)
                return;

            _controlsItems = items;
            _controlsWidth = -1f;
            foreach (var label in _controls)
                Destroy(label.transform.parent.gameObject);
            _controls.Clear();
            foreach (var item in items.Split('|'))
            {
                int split = item.IndexOf('=');
                if (split <= 0)
                    continue;
                var label = BuildLabel(_controlsRow, "Control", 1f, ControlsPadding);
                label.enableAutoSizing = false;
                label.enableWordWrapping = false;
                label.overflowMode = TextOverflowModes.Overflow;
                label.color = TextColor;
                string muted = ColorUtility.ToHtmlStringRGB(MutedTextColor);
                label.text = $"{item.Substring(0, split)}\n<color=#{muted}>{item.Substring(split + 1)}</color>";
                _controls.Add(label);
            }
        }

        /// <summary>One font size for the whole row, as large as fits, and cells as wide as their text.</summary>
        private void FitControls()
        {
            float width = _controlsRow.rect.width;
            if (_controls.Count == 0 || width <= 0f || Mathf.Approximately(width, _controlsWidth))
                return;

            _controlsWidth = width;
            float gaps = ControlsSpacing * (_controls.Count - 1) + 2f * ControlsPadding * _controls.Count;
            float total = 0f;
            var widths = new float[_controls.Count];
            for (int i = 0; i < widths.Length; i++)
            {
                _controls[i].fontSize = ControlsFontSize;
                widths[i] = _controls[i].GetPreferredValues(_controls[i].text).x;
                total += widths[i];
            }
            float scale = Mathf.Min(1f, 0.98f * (width - gaps) / Mathf.Max(1f, total));
            for (int i = 0; i < widths.Length; i++)
            {
                _controls[i].fontSize = ControlsFontSize * scale;
                var element = _controls[i].transform.parent.GetComponent<LayoutElement>();
                element.minWidth = widths[i] * scale + 2f * ControlsPadding;
                element.preferredWidth = element.minWidth;
            }
        }

        /// <summary>slot "status" or "flash"; level "info", "warn" or "error"; empty text or 0 s clears it.</summary>
        public void Show(string slot, string text, string level, float durationS)
        {
            if (!EnsureBuilt())
                return;

            var cell = slot == "flash" ? _message : _status;
            if (string.IsNullOrEmpty(text) || durationS <= 0f)
            {
                SetPlaceholder(cell);
                return;
            }

            cell.text.text = text;
            cell.text.color = level == "error" ? ErrorColor : level == "warn" ? WarnColor : TextColor;
            cell.until = Time.realtimeSinceStartup + durationS;
        }

        private void Update()
        {
            if (!EnsureBuilt())
                return;

            float now = Time.realtimeSinceStartup;
            foreach (var cell in new[] { _status, _message })
            {
                if (cell.until >= 0f && now > cell.until)
                    SetPlaceholder(cell);
            }

            if (_manager == null)
                _manager = GetComponent<PicoBridgeManager>();
            if (_manager == null)
                _manager = FindObjectOfType<PicoBridgeManager>();
            bool visible = _manager != null && _manager.IsConnected;
            if (_row.activeSelf != visible)
            {
                _row.SetActive(visible);
                if (!visible)
                {
                    SetPlaceholder(_status);
                    SetPlaceholder(_message);
                    ShowControls("");
                }
            }
            bool controls = visible && _controls.Count > 0;
            if (_controlsRow.gameObject.activeSelf != controls)
                _controlsRow.gameObject.SetActive(controls);
            if (controls)
                FitControls();
            if (_controller != null)
                _controller.SetExtraContentHeight((visible ? _rowExtraHeight : 0f) + (controls ? _rowExtraHeight : 0f));
        }

        private static void SetPlaceholder(Cell cell)
        {
            cell.until = -1f;
            cell.text.text = cell.placeholder;
            cell.text.color = MutedTextColor;
        }

        private bool EnsureBuilt()
        {
            if (_row != null)
                return true;

            _view = FindObjectOfType<PicoBridgePanelView>();
            if (_view == null || _view.panelContentRoot == null)
                return false;
            _controller = _view.GetComponent<PicoBridgePanelController>();

            var content = _view.panelContentRoot;
            var rowRect = BuildRow("TeleopNotices", content, CellSpacing);
            _row = rowRect.gameObject;
            _controlsRow = BuildRow("TeleopControls", content, ControlsSpacing);

            // Just below the video, above the signals / video status box.
            int index = _view.cameraPreviewRoot != null && _view.cameraPreviewRoot.parent == content
                ? _view.cameraPreviewRoot.GetSiblingIndex() + 1
                : content.childCount - 1;
            rowRect.SetSiblingIndex(index);
            _controlsRow.SetSiblingIndex(index + 1);

            var contentLayout = content.GetComponent<VerticalLayoutGroup>();
            _rowExtraHeight = RowHeight + (contentLayout != null ? contentLayout.spacing : 0f);

            _status = BuildCell("Status", rowRect, StatusPlaceholder, 3f);
            _message = BuildCell("Message", rowRect, MessagePlaceholder, 2f);
            _row.SetActive(false);
            _controlsRow.gameObject.SetActive(false);
            return true;
        }

        private static RectTransform BuildRow(string name, Transform parent, float spacing)
        {
            var rect = CreateRect(name, parent);
            var layout = rect.gameObject.AddComponent<HorizontalLayoutGroup>();
            layout.spacing = spacing;
            layout.childControlWidth = true;
            layout.childControlHeight = true;
            layout.childForceExpandWidth = true;
            layout.childForceExpandHeight = true;
            var element = rect.gameObject.AddComponent<LayoutElement>();
            element.preferredHeight = RowHeight;
            element.minHeight = RowHeight;
            element.flexibleHeight = 0f;
            element.flexibleWidth = 1f;
            return rect;
        }

        private Cell BuildCell(string name, RectTransform parent, string placeholder, float flexibleWidth)
        {
            var cell = new Cell { text = BuildLabel(parent, name, flexibleWidth, 14f), placeholder = placeholder };
            SetPlaceholder(cell);
            return cell;
        }

        /// <summary>A cell in the panel's style; returns its text.</summary>
        private TMP_Text BuildLabel(RectTransform parent, string name, float flexibleWidth, float padding)
        {
            var rect = CreateRect(name, parent);
            var element = rect.gameObject.AddComponent<LayoutElement>();
            element.preferredHeight = RowHeight;
            element.minHeight = RowHeight;
            element.flexibleWidth = flexibleWidth;

            // The endpoint cell's look (sliced sprite, surface colour, outline).
            var reference = _view.endpointText != null ? _view.endpointText.transform.parent : null;
            var referenceImage = reference != null ? reference.GetComponent<Image>() : null;
            var image = rect.gameObject.AddComponent<Image>();
            image.raycastTarget = false;
            if (referenceImage != null)
            {
                image.sprite = referenceImage.sprite;
                image.type = referenceImage.type;
                image.color = referenceImage.color;
            }
            else
            {
                image.color = FallbackSurfaceColor;
            }
            var referenceOutline = reference != null ? reference.GetComponent<Outline>() : null;
            if (referenceOutline != null)
            {
                var outline = rect.gameObject.AddComponent<Outline>();
                outline.effectColor = referenceOutline.effectColor;
                outline.effectDistance = referenceOutline.effectDistance;
                outline.useGraphicAlpha = referenceOutline.useGraphicAlpha;
            }

            var textRect = CreateRect("Label", rect);
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = new Vector2(padding, 4f);
            textRect.offsetMax = new Vector2(-padding, -4f);
            var label = textRect.gameObject.AddComponent<TextMeshProUGUI>();
            if (_view.endpointText != null)
            {
                label.font = _view.endpointText.font;
                label.fontSharedMaterial = _view.endpointText.fontSharedMaterial;
            }
            label.fontStyle = FontStyles.Bold;
            label.alignment = TextAlignmentOptions.Center;
            label.enableAutoSizing = true;
            label.fontSizeMin = MinFontSize;
            label.fontSizeMax = MaxFontSize;
            label.fontSize = MaxFontSize;
            label.enableWordWrapping = true;
            label.overflowMode = TextOverflowModes.Ellipsis;
            label.raycastTarget = false;
            return label;
        }

        private static RectTransform CreateRect(string name, Transform parent)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = parent.gameObject.layer;
            go.transform.SetParent(parent, false);
            return (RectTransform)go.transform;
        }
    }
}
