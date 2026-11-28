using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// MARKED stamp on the marked player's own HUD (#1741): a hostile-red framed box under the
    /// vanilla clock reading "MARKED" and the seconds left, pulsing while it lasts. Same canvas
    /// choice as <see cref="CctvSpottingAlertHud"/> (themed Y4NGZ HUD host, then vanilla's
    /// player-screen canvas, then an owned overlay canvas) and the vanilla HUD tip font.
    ///
    /// Presentation only: it reads <see cref="SecurityMarkService.TryGetLocalMarkSecondsLeft"/>,
    /// which every peer derives from the replicated mark.
    /// </summary>
    internal sealed class SecurityMarkHud : MonoBehaviour
    {
        private const float PulseHz = 1.5f;
        private const float MinPulseAlpha = 0.55f;
        private const float FrameInsetPx = 3f;

        private static SecurityMarkHud _instance;
        private static Canvas _fallbackCanvas;

        private Canvas _canvas;
        private GameObject _stamp;
        private Image _frame;
        private TextMeshProUGUI _label;
        private int _shownSeconds = -1;
        private bool _fontAssigned;

        /// <summary>Builds the stamp once the HUD canvas exists and rebuilds it if that canvas was replaced.</summary>
        internal static void Ensure()
        {
            Canvas canvas = ResolveCanvas();
            if (canvas == null) return;
            Transform parent = canvas.transform;

            if (_instance != null)
            {
                if (_instance._canvas == canvas)
                {
                    if (_instance.transform.parent != parent)
                        _instance.transform.SetParent(parent, worldPositionStays: false);
                    return;
                }
                Destroy(_instance.gameObject);
                _instance = null;
            }

            var go = new GameObject("Y4NGZ_SecurityMarkHud");
            go.transform.SetParent(parent, worldPositionStays: false);
            SecurityMarkHud hud = go.AddComponent<SecurityMarkHud>();
            hud._canvas = canvas;
            hud.Build();
            _instance = hud;
        }

        private static Canvas ResolveCanvas()
        {
            Canvas themed = GameplayHudHostBridge.SourceCanvas;
            if (themed != null)
                return themed;

            HUDManager hud = HUDManager.Instance;
            if (hud != null && hud.playerScreenTexture != null)
                return hud.playerScreenTexture.canvas;

            if (_fallbackCanvas != null)
                return _fallbackCanvas;

            var go = new GameObject("Y4NGZ_SecurityMarkCanvas");
            DontDestroyOnLoad(go);
            Canvas canvas = go.AddComponent<Canvas>();
            canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            canvas.sortingOrder = 120;
            go.AddComponent<CanvasScaler>().uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            _fallbackCanvas = canvas;
            return canvas;
        }

        private void Build()
        {
            RectTransform root = gameObject.AddComponent<RectTransform>();
            root.anchorMin = Vector2.zero;
            root.anchorMax = Vector2.one;
            root.offsetMin = Vector2.zero;
            root.offsetMax = Vector2.zero;

            _stamp = new GameObject("MarkedStamp", typeof(RectTransform));
            _stamp.transform.SetParent(transform, worldPositionStays: false);
            RectTransform stampRect = _stamp.GetComponent<RectTransform>();
            stampRect.anchorMin = new Vector2(0.39f, 0.71f);
            stampRect.anchorMax = new Vector2(0.61f, 0.79f);
            stampRect.offsetMin = Vector2.zero;
            stampRect.offsetMax = Vector2.zero;

            _frame = _stamp.AddComponent<Image>();
            _frame.raycastTarget = false;

            var backingGo = new GameObject("Backing", typeof(RectTransform));
            backingGo.transform.SetParent(_stamp.transform, worldPositionStays: false);
            RectTransform backingRect = backingGo.GetComponent<RectTransform>();
            backingRect.anchorMin = Vector2.zero;
            backingRect.anchorMax = Vector2.one;
            backingRect.offsetMin = new Vector2(FrameInsetPx, FrameInsetPx);
            backingRect.offsetMax = new Vector2(-FrameInsetPx, -FrameInsetPx);
            Image backing = backingGo.AddComponent<Image>();
            backing.raycastTarget = false;
            backing.color = new Color(0.03f, 0.03f, 0.03f, 0.8f);

            var labelGo = new GameObject("Label", typeof(RectTransform));
            labelGo.transform.SetParent(_stamp.transform, worldPositionStays: false);
            RectTransform labelRect = labelGo.GetComponent<RectTransform>();
            labelRect.anchorMin = Vector2.zero;
            labelRect.anchorMax = Vector2.one;
            labelRect.offsetMin = new Vector2(FrameInsetPx * 3f, FrameInsetPx);
            labelRect.offsetMax = new Vector2(-FrameInsetPx * 3f, -FrameInsetPx);
            _label = labelGo.AddComponent<TextMeshProUGUI>();
            _label.raycastTarget = false;
            _label.richText = false;
            _label.enableWordWrapping = false;
            _label.alignment = TextAlignmentOptions.Center;
            _label.fontStyle = FontStyles.Bold;
            _label.enableAutoSizing = true;
            _label.fontSizeMin = 8f;
            _label.fontSizeMax = 48f;
            _fontAssigned = TryAssignHudFont(_label);

            _stamp.SetActive(false);
        }

        private void LateUpdate()
        {
            if (_stamp == null) return;

            if (!GameplayHudHostBridge.GameplayUiVisible ||
                !SecurityMarkService.TryGetLocalMarkSecondsLeft(out float secondsLeft))
            {
                if (_stamp.activeSelf)
                {
                    _stamp.SetActive(false);
                    _shownSeconds = -1;
                }
                return;
            }

            if (!_fontAssigned)
                _fontAssigned = TryAssignHudFont(_label);

            int seconds = Mathf.CeilToInt(secondsLeft);
            if (seconds != _shownSeconds)
            {
                _shownSeconds = seconds;
                _label.text = "MARKED  " + seconds.ToString() + "s";
            }

            Color hostile = CctvHudSkinState.Colors.MarkerHostile;
            float wave = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * Mathf.PI * 2f * PulseHz);
            float alpha = Mathf.Lerp(MinPulseAlpha, 1f, wave);
            _frame.color = new Color(hostile.r, hostile.g, hostile.b, alpha);
            _label.color = new Color(hostile.r, hostile.g, hostile.b, Mathf.Lerp(0.8f, 1f, wave));

            if (!_stamp.activeSelf)
            {
                _stamp.SetActive(true);
                transform.SetAsLastSibling();
            }
        }

        private void OnDestroy()
        {
            if (ReferenceEquals(_instance, this))
                _instance = null;
        }

        // The vanilla HUD tip font, as the CCTV focus overlay uses; false until HUDManager has it.
        private static bool TryAssignHudFont(TextMeshProUGUI target)
        {
            HUDManager hud = HUDManager.Instance;
            TextMeshProUGUI[] tips = hud != null ? hud.controlTipLines : null;
            if (tips == null || tips.Length == 0 || tips[0] == null || tips[0].font == null)
                return false;

            target.font = tips[0].font;
            return true;
        }
    }
}
