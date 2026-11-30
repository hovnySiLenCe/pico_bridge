using UnityEngine;
using UnityEngine.UI;

namespace PicoBridge.UI
{
    /// <summary>
    /// Text from the PC over the top of the video (or of the panel while there is no video):
    /// a "status" line (refreshed by the PC, e.g. reach limits) and a "flash" line (one-off
    /// messages). Each line hides when its duration runs out, so it vanishes when the PC stops.
    /// Built at runtime (no scene or prefab change); uses Unity's dynamic font, which falls back
    /// to the system fonts for characters it lacks (e.g. Chinese).
    /// </summary>
    public class PicoBridgeHud : MonoBehaviour
    {
        private const float LineHeight = 52f;
        private const float LineGap = 4f;
        private const float Inset = 10f;
        private const int MaxFontSize = 30;
        private static readonly Color BackgroundColor = new Color(0f, 0f, 0f, 0.62f);
        private static readonly Color InfoColor = new Color(0.94f, 0.975f, 0.985f, 1f);
        private static readonly Color WarnColor = new Color(1f, 0.78f, 0.2f, 1f);
        private static readonly Color ErrorColor = new Color(1f, 0.36f, 0.36f, 1f);

        private class Line
        {
            public GameObject root;
            public Text text;
            public float until = -1f;
        }

        private PicoBridgePanelView _view;
        private RectTransform _root;
        private Line _status;
        private Line _flash;
        private Font _font;

        /// <summary>slot "status" or "flash"; level "info", "warn" or "error"; empty text or 0 s hides it.</summary>
        public void Show(string slot, string text, string level, float durationS)
        {
            if (!EnsureBuilt())
                return;

            var line = slot == "flash" ? _flash : _status;
            if (string.IsNullOrEmpty(text) || durationS <= 0f)
            {
                line.until = -1f;
                line.root.SetActive(false);
                return;
            }

            line.text.text = text;
            line.text.color = level == "error" ? ErrorColor : level == "warn" ? WarnColor : InfoColor;
            line.until = Time.realtimeSinceStartup + durationS;
            line.root.SetActive(true);
        }

        private void Update()
        {
            if (_root == null)
                return;

            float now = Time.realtimeSinceStartup;
            foreach (var line in new[] { _status, _flash })
            {
                if (line.root.activeSelf && now > line.until)
                    line.root.SetActive(false);
            }

            // Status on the first row; the flash line takes it while there is no status.
            float y = 0f;
            foreach (var line in new[] { _status, _flash })
            {
                if (!line.root.activeSelf)
                    continue;
                ((RectTransform)line.root.transform).anchoredPosition = new Vector2(0f, -y);
                y += LineHeight + LineGap;
            }

            AttachToVisibleArea();
        }

        private bool EnsureBuilt()
        {
            if (_root != null)
                return true;

            _view = FindObjectOfType<PicoBridgePanelView>();
            if (_view == null)
                return false;

            _font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            var go = new GameObject("PicoBridgeHud", typeof(RectTransform));
            go.layer = _view.gameObject.layer;
            _root = (RectTransform)go.transform;
            _root.anchorMin = new Vector2(0f, 1f);
            _root.anchorMax = new Vector2(1f, 1f);
            _root.pivot = new Vector2(0.5f, 1f);
            _root.sizeDelta = new Vector2(-2f * Inset, 2f * LineHeight + LineGap);
            var layout = go.AddComponent<LayoutElement>();
            layout.ignoreLayout = true;

            _status = BuildLine("Status");
            _flash = BuildLine("Flash");
            AttachToVisibleArea();
            return true;
        }

        private Line BuildLine(string name)
        {
            var go = new GameObject(name, typeof(RectTransform));
            go.layer = _root.gameObject.layer;
            var rect = (RectTransform)go.transform;
            rect.SetParent(_root, false);
            rect.anchorMin = new Vector2(0f, 1f);
            rect.anchorMax = new Vector2(1f, 1f);
            rect.pivot = new Vector2(0.5f, 1f);
            rect.sizeDelta = new Vector2(0f, LineHeight);

            var background = go.AddComponent<Image>();
            background.color = BackgroundColor;
            background.raycastTarget = false;

            var textGo = new GameObject("Text", typeof(RectTransform));
            textGo.layer = go.layer;
            var textRect = (RectTransform)textGo.transform;
            textRect.SetParent(rect, false);
            textRect.anchorMin = Vector2.zero;
            textRect.anchorMax = Vector2.one;
            textRect.offsetMin = new Vector2(14f, 2f);
            textRect.offsetMax = new Vector2(-14f, -2f);
            var text = textGo.AddComponent<Text>();
            text.font = _font;
            text.fontSize = MaxFontSize;
            text.fontStyle = FontStyle.Bold;
            text.alignment = TextAnchor.MiddleCenter;
            text.horizontalOverflow = HorizontalWrapMode.Wrap;
            text.verticalOverflow = VerticalWrapMode.Truncate;
            text.resizeTextForBestFit = true;
            text.resizeTextMinSize = 14;
            text.resizeTextMaxSize = MaxFontSize;
            text.raycastTarget = false;

            go.SetActive(false);
            return new Line { root = go, text = text };
        }

        /// <summary>Over the video while it is shown, else over the panel.</summary>
        private void AttachToVisibleArea()
        {
            if (_view == null)
                return;

            Transform target = _view.cameraPreviewRoot != null && _view.cameraPreviewRoot.gameObject.activeInHierarchy
                ? _view.cameraPreviewRoot
                : _view.transform;
            if (_root.parent != target)
            {
                _root.SetParent(target, false);
                _root.anchoredPosition = new Vector2(0f, -Inset);
            }
            if (_root.GetSiblingIndex() != target.childCount - 1)
                _root.SetAsLastSibling();
        }
    }
}
