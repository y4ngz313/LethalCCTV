using System.Text;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Bindings;
using FocusAction = Y4NGZCompany.ShipSystems.Surveillance.MonitorFocus.FocusAction;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static class CCTVFocusControlsOverlay
    {
        private static GameObject _root;
        private static Canvas _canvas;
        private static Image _background;
        private static RectTransform _panelRect;
        private static RectTransform _textRect;
        private static TextMeshProUGUI _text;
        private static string _lastText;

        private const float PanelPaddingX = 18f;
        private const float PanelPaddingY = 12f;
        private const float PanelMinWidth = 260f;
        private const float PanelMaxWidth = 620f;
        private const float PanelMinHeight = 56f;

        // Each bound key is upper-cased and cut to this length, so a long key name keeps the panel narrow.
        private const int KeyLabelLength = 10;

        // One row per key cell, in the order BuildText writes the cells. The ping key owns station
        // interactions and squad outlines; the crew, suggested camera and zoom rows are the radar-view key
        // held with another key, and the radar preset key works on its own.
        private static readonly string[] RowNames =
        {
            "AIM CAMERA", "CAMERA LIST", "CAMERA LIST", "HOLD RADAR", "CYCLE CREW", "VIEW CAMERA",
            "CAMERA ZOOM", "RADAR ZOOM", "RADAR PRESET", "HACK / SQUAD PING", "WALKIE", "EXIT",
        };

        private static readonly FocusAction[] LabelActions =
            (FocusAction[])System.Enum.GetValues(typeof(FocusAction));

        // The label references the text was built from, indexed by FocusAction.
        private static readonly string[] _labels = new string[LabelActions.Length];

        internal static Transform RootTransform => _root != null ? _root.transform : null;

        // The sticky-note prop is the shipped controls reference, so the panel is
        // off by default and a missing config entry reads as off.
        private static bool ConfiguredOn =>
            SurveillanceBootstrap.Config?.ShowOperatorControlsOverlay != null &&
            SurveillanceBootstrap.Config.ShowOperatorControlsOverlay.Value;

        /// <summary>
        /// The panel's visibility rule.
        ///
        /// The config value is authoritative. The one override is a failed note
        /// registration: the note is the only shipped controls reference, so if it
        /// never registered the panel is forced on rather than leaving the player
        /// with no reference at all.
        /// </summary>
        private static bool OverlayEnabled =>
            ConfiguredOn || CCTVStickyNoteItem.RegistrationFailed;

        internal static void Tick()
        {
            if (!OverlayEnabled)
            {
                // Tear down rather than hide. MonitorFocus.HudDimming reads
                // RootTransform to exempt this panel from focus HUD dimming and
                // already null-guards, so a destroyed canvas is the cheaper and
                // more honest "off" — nothing stays parented and invisible.
                Shutdown();
                return;
            }

            if (!MonitorFocus.IsFocused)
            {
                SetVisible(false);
                return;
            }

            Ensure();
            SetVisible(true);
            RefreshText();
        }

        internal static void Shutdown()
        {
            if (_root != null)
                Object.Destroy(_root);

            _root = null;
            _canvas = null;
            _background = null;
            _panelRect = null;
            _textRect = null;
            _text = null;
            _lastText = null;
            System.Array.Clear(_labels, 0, _labels.Length);
        }

        private static void Ensure()
        {
            if (_root != null)
                return;

            _root = new GameObject("LethalCCTV_FocusControlsOverlay", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler), typeof(GraphicRaycaster));
            Object.DontDestroyOnLoad(_root);

            _canvas = _root.GetComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            _canvas.sortingOrder = 32760;

            CanvasScaler scaler = _root.GetComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1920f, 1080f);
            scaler.screenMatchMode = CanvasScaler.ScreenMatchMode.MatchWidthOrHeight;
            scaler.matchWidthOrHeight = 0.5f;

            GraphicRaycaster raycaster = _root.GetComponent<GraphicRaycaster>();
            raycaster.enabled = false;

            GameObject panel = new GameObject("ControlsPanel", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            panel.transform.SetParent(_root.transform, worldPositionStays: false);
            _panelRect = panel.GetComponent<RectTransform>();
            _panelRect.anchorMin = new Vector2(0f, 1f);
            _panelRect.anchorMax = new Vector2(0f, 1f);
            _panelRect.pivot = new Vector2(0f, 1f);
            _panelRect.anchoredPosition = new Vector2(26f, -86f);
            _panelRect.sizeDelta = new Vector2(PanelMinWidth, PanelMinHeight);

            _background = panel.GetComponent<Image>();
            _background.color = new Color(0f, 0f, 0f, 0.56f);
            _background.raycastTarget = false;

            GameObject textGo = new GameObject("ControlsText", typeof(RectTransform), typeof(CanvasRenderer), typeof(TextMeshProUGUI));
            textGo.transform.SetParent(panel.transform, worldPositionStays: false);
            _textRect = textGo.GetComponent<RectTransform>();
            _textRect.anchorMin = Vector2.zero;
            _textRect.anchorMax = Vector2.one;
            _textRect.offsetMin = new Vector2(PanelPaddingX, PanelPaddingY);
            _textRect.offsetMax = new Vector2(-PanelPaddingX, -PanelPaddingY);

            _text = textGo.GetComponent<TextMeshProUGUI>();
            _text.raycastTarget = false;
            _text.enableWordWrapping = false;
            _text.richText = true;
            _text.alignment = TextAlignmentOptions.TopLeft;
            _text.fontSize = 24f;
            _text.lineSpacing = -7f;
            _text.color = new Color(1f, 0.58f, 0.14f, 0.96f);
            TryAssignHudFont(_text);
        }

        // Per frame this is one cached label lookup per action; the text is built only when a label changes.
        private static void RefreshText()
        {
            if (_text == null)
                return;

            bool changed = false;
            for (int i = 0; i < LabelActions.Length; i++)
            {
                string label = BindingLabel.Of(MonitorFocus.GetFocusAction(LabelActions[i]));
                if (!ReferenceEquals(label, _labels[i]))
                {
                    _labels[i] = label;
                    changed = true;
                }
            }

            if (changed)
                SetText(BuildText());
        }

        // Default bindings read as ARROWS, PGUP/DN and WHEEL; any other binding prints its keys. The key column is
        // padded to its longest cell, and each cell sits in noparse so a key name never reads as rich text.
        private static string BuildText()
        {
            string navigate = Is(FocusAction.NavigateLeft, "Left Arrow") && Is(FocusAction.NavigateRight, "Right Arrow") &&
                              Is(FocusAction.NavigateUp, "Up Arrow") && Is(FocusAction.NavigateDown, "Down Arrow")
                ? "ARROWS"
                : Key(FocusAction.NavigateLeft) + "/" + Key(FocusAction.NavigateRight) + "/" +
                  Key(FocusAction.NavigateUp) + "/" + Key(FocusAction.NavigateDown);
            string page = Is(FocusAction.PageUp, "Page Up") && Is(FocusAction.PageDown, "Page Down")
                ? "PGUP/DN"
                : Key(FocusAction.PageUp) + "/" + Key(FocusAction.PageDown);
            string zoom = Is(FocusAction.ZoomIn, "Wheel Up") && Is(FocusAction.ZoomOut, "Wheel Down")
                ? "WHEEL"
                : Key(FocusAction.ZoomIn) + "/" + Key(FocusAction.ZoomOut);
            string radar = Key(FocusAction.RadarHold);
            string crew = Is(FocusAction.NavigateLeft, "Left Arrow") && Is(FocusAction.NavigateRight, "Right Arrow")
                ? "LEFT/RIGHT" : Key(FocusAction.NavigateLeft) + "/" + Key(FocusAction.NavigateRight);

            string[] cells =
            {
                "MOUSE", navigate, page, radar, radar + "+" + crew,
                radar + "+" + Key(FocusAction.Ping),
                zoom, radar + "+" + zoom, Key(FocusAction.RadarZoomPreset), Key(FocusAction.Ping),
                Key(FocusAction.WalkiePushToTalk) + " HOLD",
                Key(FocusAction.ExitFocus) + "/" + Key(FocusAction.ExitFocusAlternate),
            };
            int width = 0;
            for (int i = 0; i < cells.Length; i++)
                width = Mathf.Max(width, cells[i].Length);

            var text = new StringBuilder("CCTV CONTROLS");
            for (int i = 0; i < cells.Length; i++)
            {
                text.Append("\n<noparse>").Append(cells[i]).Append("</noparse>")
                    .Append(' ', width - cells[i].Length + 1).Append(RowNames[i]);
            }
            return text.ToString();
        }

        private static bool Is(FocusAction action, string label) => _labels[(int)action] == label;

        private static string Key(FocusAction action)
        {
            string label = _labels[(int)action].ToUpperInvariant();
            return label.Length > KeyLabelLength ? label.Substring(0, KeyLabelLength) : label;
        }

        private static void SetText(string value)
        {
            if (value == _lastText)
                return;

            _lastText = value;
            _text.text = value;
            ResizePanelToText();
        }

        private static void ResizePanelToText()
        {
            if (_panelRect == null || _text == null)
                return;

            _text.ForceMeshUpdate(ignoreActiveState: true);
            Vector2 preferred = _text.GetPreferredValues(_text.text, PanelMaxWidth - PanelPaddingX * 2f, 0f);
            float width = Mathf.Clamp(Mathf.Ceil(preferred.x + PanelPaddingX * 2f), PanelMinWidth, PanelMaxWidth);
            float height = Mathf.Max(PanelMinHeight, Mathf.Ceil(preferred.y + PanelPaddingY * 2f));
            _panelRect.sizeDelta = new Vector2(width, height);
            if (_textRect != null)
            {
                _textRect.offsetMin = new Vector2(PanelPaddingX, PanelPaddingY);
                _textRect.offsetMax = new Vector2(-PanelPaddingX, -PanelPaddingY);
            }
        }

        private static void SetVisible(bool visible)
        {
            if (_root != null && _root.activeSelf != visible)
                _root.SetActive(visible);
        }

        private static void TryAssignHudFont(TextMeshProUGUI target)
        {
            if (target == null)
                return;

            HUDManager hud = HUDManager.Instance;
            TextMeshProUGUI[] tips = hud != null ? hud.controlTipLines : null;
            if (tips != null && tips.Length > 0 && tips[0] != null && tips[0].font != null)
                target.font = tips[0].font;
        }
    }
}
