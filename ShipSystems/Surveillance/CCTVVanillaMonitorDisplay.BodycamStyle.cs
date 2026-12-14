using System;
using HarmonyLib;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// The helmet-cam look the left monitor draws over an OpenBodyCams player feed: soft lens
    /// edges, a REC timer from this machine's touchdown, the ship clock, the crew member's name
    /// and location, and a ten-segment health bar. Layout numbers are canvas units with the
    /// origin at the top-left, y down.
    /// </summary>
    internal static partial class CCTVVanillaMonitorDisplay
    {
        private static readonly Color BodycamWhite = new Color32(236, 240, 232, 255);
        private static readonly Color BodycamRecRed = new Color32(255, 58, 48, 255);
        private static readonly Color BodycamLostRed = new Color(1f, 0.32f, 0.26f);
        private static readonly Color BodycamOfflineColor = new Color(1f, 0.55f, 0.35f);
        private static readonly Color BodycamPlate = new Color(4f / 255f, 8f / 255f, 10f / 255f, 0.45f);
        private static readonly Color BodycamUnlitSegment = new Color(236f / 255f, 240f / 255f, 232f / 255f, 0.16f);
        private const float BodycamLocationAlphaLive = 0.95f;
        private const float BodycamLocationAlphaLost = 0.5f;
        private const float BodycamNameMaxWidth = 470f;
        private const float BodycamEdge = 44f;
        // The mock's REC dot and OFFLINE ring: 18 units across, centred 96 units in; the ring is 2.5 units wide.
        private const float BodycamMarkCentreX = 96f;
        private const float BodycamMarkSize = 18f;
        private const float BodycamRingWidth = 2.5f;

        // Vanilla sprites, found once per process; a scan repeats only when a found sprite was destroyed.
        private static bool _bodycamSpritesScanned;
        private static Sprite _bodycamDiscSprite;
        private static Sprite _bodycamLensSprite;

        private static GameObject _bodycamRoot;
        private static TextMeshProUGUI _bodycamRecLabel;
        private static TextMeshProUGUI _bodycamClockLabel;
        private static TextMeshProUGUI _bodycamNameLabel;
        private static TextMeshProUGUI _bodycamLocationLabel;
        private static RectTransform _bodycamCrewPlate;
        private static TextMeshProUGUI _bodycamHealthLabel;
        private static Image[] _bodycamHealthSegments;

        // -1: nothing applied since the build.
        private static int _lastBodycamHealth = -1;
        private static bool _lastBodycamLost;
        private static string _lastBodycamLocationWord;
        private static string _lastBodycamCrewSource;
        private static int _lastBodycamRecSeconds = -1;
        private static string _lastBodycamClockText;

        private static void CreateLeftBodycamStyle(RectTransform canvas)
        {
            EnsureBodycamSprites();

            GameObject rootGo = new GameObject("CCTVBodycamStyle", typeof(RectTransform));
            rootGo.transform.SetParent(canvas, worldPositionStays: false);
            SetLayerRecursive(rootGo, UiRenderLayer);
            RectTransform root = rootGo.GetComponent<RectTransform>();
            Stretch(root);
            _bodycamRoot = rootGo;

            CreateBodycamLensEdge(CreateLeftOverlayPart(root, "BodycamLensEdge", LeftOverlayPart.BodycamLensEdge));
            CreateFramedSignalLost(CreateLeftOverlayPart(root, "BodycamSignalLost", LeftOverlayPart.BodycamSignalLost), BodycamLostRed);

            const float topCentre = 34f;
            RectTransform rec = CreateLeftOverlayPart(root, "BodycamRec", LeftOverlayPart.BodycamRec);
            Image recPlate = CreateBodycamImage(rec, "Plate", BodycamPlate, null, 80f, 14f, 80f, 54f);
            CreateSpriteDisc(rec, "Dot", BodycamRecRed, BodycamMarkCentreX, topCentre, BodycamMarkSize);
            _bodycamRecLabel = CreateBodycamLabel(rec, "RecLabel", BodycamFeedRules.RecText(0), 114f, topCentre, 0f, 260f, 30f,
                TextAlignmentOptions.MidlineLeft, BodycamWhite);
            _lastBodycamRecSeconds = 0;
            PlaceBodycamRect(recPlate.rectTransform, 80f, 14f, 114f + _bodycamRecLabel.GetPreferredValues("REC 00:00:00").x + 10f, 54f);

            RectTransform offline = CreateLeftOverlayPart(root, "BodycamOffline", LeftOverlayPart.BodycamOffline);
            // The solid ring: a disc in the ring colour under a black disc; the SIGNAL LOST picture behind it is black.
            CreateSpriteDisc(offline, "Ring", BodycamOfflineColor, BodycamMarkCentreX, topCentre, BodycamMarkSize);
            CreateSpriteDisc(offline, "RingHole", Color.black, BodycamMarkCentreX, topCentre, BodycamMarkSize - 2f * BodycamRingWidth);
            CreateBodycamLabel(offline, "OfflineLabel", "OFFLINE", 114f, topCentre, 0f, 260f, 30f,
                TextAlignmentOptions.MidlineLeft, BodycamOfflineColor);

            const float right = MonitorWidth - BodycamEdge;
            RectTransform clock = CreateLeftOverlayPart(root, "BodycamClock", LeftOverlayPart.BodycamClock);
            Image clockPlate = CreateBodycamImage(clock, "Plate", BodycamPlate, null, right, 14f, right + 10f, 54f);
            _bodycamClockLabel = CreateBodycamLabel(clock, "ClockLabel", CctvScreenClock.UnavailableText, right, topCentre, 1f, 160f, 30f,
                TextAlignmentOptions.MidlineRight, BodycamWhite);
            _lastBodycamClockText = CctvScreenClock.UnavailableText;
            PlaceBodycamRect(clockPlate.rectTransform, right - _bodycamClockLabel.GetPreferredValues("00:00").x - 10f, 14f, right + 10f, 54f);

            const float nameCentre = MonitorHeight - 66f;
            const float locationCentre = MonitorHeight - 27f;
            RectTransform crew = CreateLeftOverlayPart(root, "BodycamCrew", LeftOverlayPart.BodycamCrew);
            _bodycamCrewPlate = CreateBodycamImage(crew, "Plate", BodycamPlate, null, BodycamEdge - 10f, 488f, BodycamEdge + 10f, 568f).rectTransform;
            _bodycamNameLabel = CreateBodycamLabel(crew, "NameLabel", string.Empty, BodycamEdge, nameCentre, 0f, BodycamNameMaxWidth, 36f,
                TextAlignmentOptions.MidlineLeft, BodycamWhite);
            _bodycamLocationLabel = CreateBodycamLabel(crew, "LocationLabel", string.Empty, BodycamEdge, locationCentre, 0f, BodycamNameMaxWidth, 34f,
                TextAlignmentOptions.MidlineLeft, BodycamWhite);

            RectTransform health = CreateLeftOverlayPart(root, "BodycamHealth", LeftOverlayPart.BodycamHealth);
            CreateBodycamImage(health, "Plate", BodycamPlate, null, 524f, 488f, right + 10f, 568f);
            _bodycamHealthLabel = CreateBodycamLabel(health, "HealthLabel", string.Empty, right, nameCentre, 1f, 180f, 34f,
                TextAlignmentOptions.MidlineRight, BodycamWhite);
            GameObject barGo = new GameObject("BarFrame", typeof(RectTransform));
            barGo.transform.SetParent(health, worldPositionStays: false);
            SetLayerRecursive(barGo, UiRenderLayer);
            RectTransform bar = barGo.GetComponent<RectTransform>();
            PlaceBodycamRect(bar, 534f, 534f, right, 558f);
            CreateBorder(bar, BodycamWhite, 2f);
            _bodycamHealthSegments = new Image[BodycamFeedRules.HealthSegments];
            for (int i = 0; i < _bodycamHealthSegments.Length; i++)
            {
                float left = 538f + i * (16.4f + 2f);
                _bodycamHealthSegments[i] = CreateBodycamImage(health, "Segment", BodycamUnlitSegment, null, left, 538f, left + 16.4f, 554f);
            }
        }

        private static void CreateBodycamLensEdge(RectTransform part)
        {
            Sprite sprite = _bodycamLensSprite;
            if (sprite == null)
                return;

            // Only the sprite's soft top band: transparent at its top edge, opaque 24% down.
            Texture2D texture = sprite.texture;
            Rect tr = sprite.textureRect;
            float u0 = tr.xMin / texture.width;
            float du = tr.width / texture.width;
            float v1 = tr.yMax / texture.height;
            float v0 = (tr.yMax - 0.24f * tr.height) / texture.height;
            Rect opaqueOutward = new Rect(u0, v0, du, v1 - v0);
            float bandV = MonitorHeight * 0.21f;
            float bandH = MonitorWidth * 0.21f * 0.82f;

            RectTransform top = CreateBodycamLensBand(part, "LensTop", texture, new Rect(u0, v1, du, v0 - v1));
            top.anchorMin = new Vector2(0f, 1f);
            top.anchorMax = Vector2.one;
            top.pivot = new Vector2(0.5f, 1f);
            top.sizeDelta = new Vector2(0f, bandV);
            top.anchoredPosition = Vector2.zero;

            RectTransform bottom = CreateBodycamLensBand(part, "LensBottom", texture, opaqueOutward);
            bottom.anchorMin = Vector2.zero;
            bottom.anchorMax = new Vector2(1f, 0f);
            bottom.pivot = new Vector2(0.5f, 0f);
            bottom.sizeDelta = new Vector2(0f, bandV);
            bottom.anchoredPosition = Vector2.zero;

            RectTransform left = CreateBodycamLensBand(part, "LensLeft", texture, opaqueOutward);
            left.anchorMin = left.anchorMax = new Vector2(0f, 0.5f);
            left.pivot = new Vector2(0.5f, 0.5f);
            left.sizeDelta = new Vector2(MonitorHeight, bandH);
            left.anchoredPosition = new Vector2(bandH * 0.5f, 0f);
            left.localEulerAngles = new Vector3(0f, 0f, -90f);

            RectTransform right = CreateBodycamLensBand(part, "LensRight", texture, opaqueOutward);
            right.anchorMin = right.anchorMax = new Vector2(1f, 0.5f);
            right.pivot = new Vector2(0.5f, 0.5f);
            right.sizeDelta = new Vector2(MonitorHeight, bandH);
            right.anchoredPosition = new Vector2(-bandH * 0.5f, 0f);
            right.localEulerAngles = new Vector3(0f, 0f, 90f);
        }

        private static RectTransform CreateBodycamLensBand(RectTransform parent, string name, Texture texture, Rect uvRect)
        {
            RawImage band = new GameObject(name, typeof(RectTransform), typeof(RawImage)).GetComponent<RawImage>();
            band.transform.SetParent(parent, worldPositionStays: false);
            SetLayerRecursive(band.gameObject, UiRenderLayer);
            band.texture = texture;
            band.uvRect = uvRect;
            band.color = Color.white;
            band.raycastTarget = false;
            return band.rectTransform;
        }

        /// <summary>
        /// A vanilla FilledCircle disc whose visible part is <paramref name="visible"/> units across,
        /// centred on (<paramref name="centreX"/>, <paramref name="centreY"/>). The sprite's disc fills only
        /// the packed part of its rect (170 of 256 pixels), so the rect grows by that margin.
        /// </summary>
        private static Image CreateSpriteDisc(RectTransform parent, string name, Color color, float centreX, float centreY, float visible)
        {
            Sprite sprite = _bodycamDiscSprite;
            float size = visible;
            if (sprite != null)
            {
                Vector4 padding = UnityEngine.Sprites.DataUtility.GetPadding(sprite);
                size *= sprite.rect.width / (sprite.rect.width - padding.x - padding.z);
            }

            float half = size * 0.5f;
            return CreateBodycamImage(parent, name, color, sprite,
                centreX - half, centreY - half, centreX + half, centreY + half);
        }

        /// <summary>A centred SIGNAL LOST readout, TMP 50, in a 3-unit four-bar frame of the same colour.</summary>
        private static void CreateFramedSignalLost(RectTransform part, Color color)
        {
            TextMeshProUGUI label = CreateMachineVisionLabel(part, "SignalLostLabel", new Vector2(0.5f, 0.5f),
                Vector2.zero, new Vector2(600f, 88f), 50f, TextAlignmentOptions.Center);
            label.text = "SIGNAL LOST";
            label.color = color;

            GameObject frameGo = new GameObject("SignalLostFrame", typeof(RectTransform));
            frameGo.transform.SetParent(part, worldPositionStays: false);
            SetLayerRecursive(frameGo, UiRenderLayer);
            RectTransform frame = frameGo.GetComponent<RectTransform>();
            frame.anchorMin = frame.anchorMax = frame.pivot = new Vector2(0.5f, 0.5f);
            frame.anchoredPosition = Vector2.zero;
            frame.sizeDelta = new Vector2(label.GetPreferredValues("SIGNAL LOST").x + 52f, 88f);
            CreateBorder(frame, color, 3f);
        }

        // Canvas units, origin top-left, y down.
        private static void PlaceBodycamRect(RectTransform rt, float left, float top, float right, float bottom)
        {
            rt.anchorMin = rt.anchorMax = rt.pivot = Vector2.up;
            rt.anchoredPosition = new Vector2(left, -top);
            rt.sizeDelta = new Vector2(right - left, bottom - top);
        }

        private static Image CreateBodycamImage(RectTransform parent, string name, Color color, Sprite sprite,
            float left, float top, float right, float bottom)
        {
            Image image = new GameObject(name, typeof(RectTransform), typeof(Image)).GetComponent<Image>();
            image.transform.SetParent(parent, worldPositionStays: false);
            SetLayerRecursive(image.gameObject, UiRenderLayer);
            PlaceBodycamRect(image.rectTransform, left, top, right, bottom);
            image.sprite = sprite;
            image.color = color;
            image.raycastTarget = false;
            return image;
        }

        /// <summary>A one-line label whose left (pivotX 0) or right (pivotX 1) edge sits at x, vertically centred on centreY.</summary>
        private static TextMeshProUGUI CreateBodycamLabel(RectTransform parent, string name, string text, float x, float centreY,
            float pivotX, float width, float fontSize, TextAlignmentOptions alignment, Color color)
        {
            TextMeshProUGUI label = CreateMachineVisionLabel(parent, name, Vector2.up, Vector2.zero, Vector2.zero, fontSize, alignment);
            RectTransform rt = label.rectTransform;
            rt.pivot = new Vector2(pivotX, 0.5f);
            rt.anchoredPosition = new Vector2(x, -centreY);
            rt.sizeDelta = new Vector2(width, fontSize * 1.4f);
            label.text = text;
            label.color = color;
            return label;
        }

        private static void EnsureBodycamSprites()
        {
            if (_bodycamSpritesScanned && !IsDestroyed(_bodycamDiscSprite) && !IsDestroyed(_bodycamLensSprite))
                return;

            _bodycamSpritesScanned = true;
            _bodycamDiscSprite = null;
            _bodycamLensSprite = null;
            foreach (Sprite sprite in Resources.FindObjectsOfTypeAll<Sprite>())
            {
                switch (sprite.name)
                {
                    case "FilledCircle":
                        if (ReferenceEquals(_bodycamDiscSprite, null)) _bodycamDiscSprite = sprite;
                        break;
                    case "blackCoverBlurry":
                        if (ReferenceEquals(_bodycamLensSprite, null)) _bodycamLensSprite = sprite;
                        break;
                }
            }

            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] Bodycam overlay sprites: FilledCircle {FoundWord(_bodycamDiscSprite)}, " +
                $"blackCoverBlurry {FoundWord(_bodycamLensSprite)}.");
        }

        private static bool IsDestroyed(UnityEngine.Object value) => !ReferenceEquals(value, null) && value == null;

        private static string FoundWord(Sprite sprite) => sprite != null ? "found" : "missing";

        /// <summary>
        /// Health, location and lost state are tracked every pass, so the overlay is right on the
        /// first frame the monitor comes back into view; the REC timer and clock only advance while
        /// the monitor is observable.
        /// </summary>
        private static bool RefreshBodycamReadouts(float now, bool monitorVisible)
        {
            bool vitals = OpenBodyCamsCompat.TryGetFeedVitals(MonitorFocus.ActiveBodycamFeedIndex, out int health, out bool dead, out CrewLocation location);
            bool lost = !vitals || dead;
            bool changed = ApplyLeftOverlayParts(LeftFeedStyle.Bodycam, lost);
            if (_bodycamHealthLabel == null)
                return changed;

            bool firstPass = _lastBodycamHealth < 0;
            bool lostChanged = firstPass || lost != _lastBodycamLost;
            int shownHealth = lost ? 0 : health;
            if (lostChanged || shownHealth != _lastBodycamHealth)
            {
                _lastBodycamHealth = shownHealth;
                _bodycamHealthLabel.text = "HP " + shownHealth;
                _bodycamHealthLabel.color = lost ? BodycamLostRed : BodycamWhite;
                RadarColor tint = BodycamFeedRules.HealthTint(shownHealth);
                Color lit = new Color32(tint.R, tint.G, tint.B, tint.A);
                int litSegments = BodycamFeedRules.LitSegments(shownHealth);
                // A dead player's bar is empty: frame only, no segments.
                for (int i = 0; i < _bodycamHealthSegments.Length; i++)
                {
                    Image segment = _bodycamHealthSegments[i];
                    segment.enabled = !lost;
                    segment.color = i < litSegments ? lit : BodycamUnlitSegment;
                }
                changed = true;
            }

            if (lostChanged)
            {
                _lastBodycamLost = lost;
                Color locationColor = BodycamWhite;
                locationColor.a = lost ? BodycamLocationAlphaLost : BodycamLocationAlphaLive;
                _bodycamLocationLabel.color = locationColor;
                changed = true;
            }

            bool crewTextChanged = false;
            if (vitals)
            {
                string word = BodycamFeedRules.LocationWord(location);
                if (!string.Equals(word, _lastBodycamLocationWord, StringComparison.Ordinal))
                {
                    _lastBodycamLocationWord = word;
                    _bodycamLocationLabel.text = word;
                    crewTextChanged = true;
                }
            }

            string crewSource = _lastLeftCameraLabel;
            if (!string.Equals(crewSource, _lastBodycamCrewSource, StringComparison.Ordinal))
            {
                _lastBodycamCrewSource = crewSource;
                _bodycamNameLabel.text = crewSource != null ? crewSource.ToUpperInvariant() : string.Empty;
                crewTextChanged = true;
            }

            if (crewTextChanged)
            {
                float nameWidth = Mathf.Min(_bodycamNameLabel.GetPreferredValues(_bodycamNameLabel.text).x, BodycamNameMaxWidth);
                float locationWidth = _bodycamLocationLabel.GetPreferredValues(_bodycamLocationLabel.text).x;
                PlaceBodycamRect(_bodycamCrewPlate, BodycamEdge - 10f, 488f, BodycamEdge + Mathf.Max(nameWidth, locationWidth) + 10f, 568f);
                changed = true;
            }

            if (monitorVisible && _cctvModeActive)
            {
                StartOfRound round = StartOfRound.Instance;
                int recSeconds = BodycamFeedRules.RecSeconds(
                    BodycamRecLandingPatch.LandedAtRoundTime,
                    round != null ? round.timeSinceRoundStarted : 0f);
                if (recSeconds != _lastBodycamRecSeconds)
                {
                    _lastBodycamRecSeconds = recSeconds;
                    _bodycamRecLabel.text = BodycamFeedRules.RecText(recSeconds);
                    changed = true;
                }

                string clock = CctvScreenClock.GetShipTime24h();
                if (!string.Equals(clock, _lastBodycamClockText, StringComparison.Ordinal))
                {
                    _lastBodycamClockText = clock;
                    _bodycamClockLabel.text = clock;
                    changed = true;
                }
            }

            if (changed)
                _compositorDirty = true;
            return changed;
        }

        /// <summary>Drops the bodycam widget references and their change caches; the GameObjects die with the rig root.</summary>
        private static void ClearBodycamStyleRefs()
        {
            _bodycamRoot = null;
            _bodycamRecLabel = null;
            _bodycamClockLabel = null;
            _bodycamNameLabel = null;
            _bodycamLocationLabel = null;
            _bodycamCrewPlate = null;
            _bodycamHealthLabel = null;
            _bodycamHealthSegments = null;
            _lastBodycamHealth = -1;
            _lastBodycamLost = false;
            _lastBodycamLocationWord = null;
            _lastBodycamCrewSource = null;
            _lastBodycamRecSeconds = -1;
            _lastBodycamClockText = null;
        }
    }

    [HarmonyPatch]
    internal static class BodycamRecLandingPatch
    {
        // Round-clock time of this machine's touchdown, NaN until it sees one; the REC timer counts
        // from it. A client that joins after the landing never sees one and shows no time.
        internal static float LandedAtRoundTime = float.NaN;

        [HarmonyPatch(typeof(StartOfRound), "OnShipLandedMiscEvents")]
        [HarmonyPostfix]
        private static void OnLanded(StartOfRound __instance) => LandedAtRoundTime = __instance.timeSinceRoundStarted;

        [HarmonyPatch(typeof(StartOfRound), "ShipLeave")]
        [HarmonyPostfix]
        private static void OnShipLeave() => LandedAtRoundTime = float.NaN;

        [HarmonyPatch(typeof(GameNetworkManager), "Disconnect")]
        [HarmonyPostfix]
        private static void OnDisconnect() => LandedAtRoundTime = float.NaN;
    }
}
