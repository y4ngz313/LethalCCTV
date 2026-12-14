using System;
using LethalCCTV.Api;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// The TYPE-05 machine-vision look the left monitor draws over a moving feed registered with the
    /// <c>type05</c> style (<see cref="MovingCameraFeeds"/>): the picture tinted scanner red, static tick
    /// rulers down both sides, the unit label and the ship clock on small dark bars, the state word in a
    /// tone plate, an idle scan window or a box on the target, and a red framed SIGNAL LOST. Every
    /// element is a sprite-less bar, the vanilla FilledCircle sprite or the terminal font. Layout numbers
    /// are canvas units with the origin at the top-left, y down.
    /// </summary>
    internal static partial class CCTVVanillaMonitorDisplay
    {
        // RawImage.color on the feed picture: a multiply toward the unit's scanner red. The picked mock
        // multiplied by (1, 0.36, 0.46), but the ship monitor brightens and saturates what the canvas
        // draws, so that read as a bright, hard red in game; this darker, weaker multiply puts the
        // on-screen picture near the mock's dusty red (#2243).
        private static readonly Color Type05PictureTint = new Color(0.48f, 0.25f, 0.28f);
        private static readonly Color Type05Ink = new Color32(255, 214, 224, 255);
        private static readonly Color Type05Red = new Color32(255, 56, 110, 255);
        private static readonly Color Type05Dark = new Color32(20, 4, 9, 255);
        private static readonly Color Type05DarkBar = new Color(20f / 255f, 4f / 255f, 9f / 255f, 0.55f);

        private const float Type05BarTop = 10f;
        private const float Type05BarBottom = 50f;
        private const float Type05TopCentre = 30f;
        private const float Type05LabelLeft = 84f;
        private const float Type05LabelMaxWidth = 420f;
        private const float Type05ClockRight = MonitorWidth - 44f;
        private const float Type05StateLeft = 44f;
        private const float Type05StateCentre = MonitorHeight - 34f;
        private const float Type05PlateHalfHeight = 23f;
        private const float Type05WordMaxWidth = 360f;
        // Ruler rows: a 2-unit bar every 24 units from y 72 to 60 units above the bottom, every fourth long.
        private const float Type05RulerTop = 72f;
        private const float Type05RulerEnd = MonitorHeight - 60f;
        private const float Type05RulerStep = 24f;
        private const float Type05LeftRulerTop = 120f;
        private const float Type05RulerEdge = 18f;

        private static GameObject _type05Root;
        private static TextMeshProUGUI _type05UnitLabel;
        private static Image _type05UnitLabelBar;
        private static TextMeshProUGUI _type05ClockLabel;
        private static RectTransform _type05Plate;
        private static float _type05PlateLeft;
        private static GameObject _type05PlateDarkBar;
        private static GameObject _type05PlateDimFrame;
        private static GameObject _type05PlateRedFrame;
        private static GameObject _type05PlateSolidBar;
        private static TextMeshProUGUI _type05StateWord;
        private static GameObject _type05IdleRoot;
        private static Image[] _type05IdleBrackets;
        private static Image _type05IdleDot;
        private static GameObject _type05TargetRoot;
        private static RectTransform _type05Box;
        private static RectTransform _type05Tag;
        private static float _type05TagWidth;
        private static TextMeshProUGUI _type05Distance;
        private static float _type05DistanceWidth;

        private static readonly float[] _type05CornerX = new float[Type05FeedRules.PersonCornerCount];
        private static readonly float[] _type05CornerY = new float[Type05FeedRules.PersonCornerCount];
        private static readonly float[] _type05CornerZ = new float[Type05FeedRules.PersonCornerCount];
        private static readonly Type05BlinkStepper _type05Blink = new Type05BlinkStepper();

        // Change caches; null, false or -1: nothing applied since the build.
        private static string _lastType05Label;
        private static string _lastType05Word;
        private static bool _type05ToneApplied;
        private static MovingFeedTone _lastType05Tone;
        private static string _lastType05ClockText;
        private static int _lastType05DistanceTenths = -1;

        private static void CreateLeftType05Style(RectTransform canvas)
        {
            EnsureBodycamSprites();

            GameObject rootGo = new GameObject("CCTVType05Style", typeof(RectTransform));
            rootGo.transform.SetParent(canvas, worldPositionStays: false);
            SetLayerRecursive(rootGo, UiRenderLayer);
            RectTransform root = rootGo.GetComponent<RectTransform>();
            Stretch(root);
            _type05Root = rootGo;

            CreateType05Rulers(CreateLeftOverlayPart(root, "Type05Rulers", LeftOverlayPart.Type05Rulers));

            RectTransform label = CreateLeftOverlayPart(root, "Type05Label", LeftOverlayPart.Type05Label);
            _type05UnitLabelBar = CreateBodycamImage(label, "Bar", Type05DarkBar, null,
                Type05LabelLeft - 10f, Type05BarTop, Type05LabelLeft + 10f, Type05BarBottom);
            _type05UnitLabel = CreateBodycamLabel(label, "UnitLabel", string.Empty, Type05LabelLeft, Type05TopCentre, 0f,
                Type05LabelMaxWidth, 30f, TextAlignmentOptions.MidlineLeft, Type05Ink);

            RectTransform clock = CreateLeftOverlayPart(root, "Type05Clock", LeftOverlayPart.Type05Clock);
            Image clockBar = CreateBodycamImage(clock, "Bar", Type05DarkBar, null,
                Type05ClockRight, Type05BarTop, MonitorWidth - 34f, Type05BarBottom);
            _type05ClockLabel = CreateBodycamLabel(clock, "ClockLabel", CctvScreenClock.UnavailableText, Type05ClockRight,
                Type05TopCentre, 1f, 160f, 28f, TextAlignmentOptions.MidlineRight, Type05Ink);
            _lastType05ClockText = CctvScreenClock.UnavailableText;
            PlaceBodycamRect(clockBar.rectTransform, Type05ClockRight - _type05ClockLabel.GetPreferredValues("00:00").x - 10f,
                Type05BarTop, MonitorWidth - 34f, Type05BarBottom);

            CreateType05StateLine(CreateLeftOverlayPart(root, "Type05State", LeftOverlayPart.Type05State));
            CreateType05Aim(CreateLeftOverlayPart(root, "Type05Aim", LeftOverlayPart.Type05Aim));
            CreateFramedSignalLost(CreateLeftOverlayPart(root, "Type05SignalLost", LeftOverlayPart.Type05SignalLost), Type05Red);
        }

        private static void CreateType05Rulers(RectTransform part)
        {
            for (int row = 0; ; row++)
            {
                float y = Type05RulerTop + row * Type05RulerStep;
                if (y >= Type05RulerEnd)
                    break;

                bool longTick = row % 4 == 0;
                float width = longTick ? 20f : 10f;
                Color color = WithAlpha(Type05Ink, longTick ? 0.8f : 0.5f);
                // The left ruler starts below the sticky note.
                if (y >= Type05LeftRulerTop)
                    CreateBodycamImage(part, "TickLeft", color, null, Type05RulerEdge, y, Type05RulerEdge + width, y + 2f);
                CreateBodycamImage(part, "TickRight", color, null,
                    MonitorWidth - Type05RulerEdge - width, y, MonitorWidth - Type05RulerEdge, y + 2f);
            }
        }

        /// <summary>"STATE" on a dark bar, then the state word in its plate; the plate's pieces switch per tone.</summary>
        private static void CreateType05StateLine(RectTransform part)
        {
            Image backing = CreateBodycamImage(part, "StateBar", Type05DarkBar, null,
                34f, MonitorHeight - 62f, Type05StateLeft, MonitorHeight - 6f);
            TextMeshProUGUI state = CreateBodycamLabel(part, "StateLabel", "STATE", Type05StateLeft, Type05StateCentre, 0f,
                160f, 30f, TextAlignmentOptions.MidlineLeft, WithAlpha(Type05Ink, 0.8f));
            _type05PlateLeft = Type05StateLeft + state.GetPreferredValues("STATE").x + 14f;
            PlaceBodycamRect(backing.rectTransform, 34f, MonitorHeight - 62f, _type05PlateLeft, MonitorHeight - 6f);

            _type05Plate = CreateType05Container(part, "Plate");
            PlaceType05Plate(0f);
            _type05PlateDarkBar = CreateType05Fill(_type05Plate, "DarkBar", Type05DarkBar);
            _type05PlateDimFrame = CreateType05Frame(_type05Plate, "DimFrame", WithAlpha(Type05Ink, 0.55f), 2f);
            _type05PlateRedFrame = CreateType05Frame(_type05Plate, "RedFrame", Type05Red, 3f);
            _type05PlateSolidBar = CreateType05Fill(_type05Plate, "SolidBar", Type05Red);
            _type05StateWord = CreateBodycamLabel(_type05Plate, "StateWord", string.Empty, 10f, Type05PlateHalfHeight, 0f,
                Type05WordMaxWidth, 38f, TextAlignmentOptions.MidlineLeft, Type05Ink);
        }

        /// <summary>
        /// The idle window (four corner brackets and a centre dot) and the target group (a thin frame,
        /// four thick brackets, the TARGET tag and the distance); one of the two shows.
        /// </summary>
        private static void CreateType05Aim(RectTransform part)
        {
            const float centreX = MonitorWidth * 0.5f;
            const float centreY = MonitorHeight * 0.5f;
            RectTransform idle = CreateType05Container(part, "Idle");
            _type05IdleRoot = idle.gameObject;
            RectTransform window = CreateType05Container(idle, "Window");
            PlaceBodycamRect(window, centreX - 90f, centreY - 68f, centreX + 90f, centreY + 68f);
            _type05IdleBrackets = CreateType05Brackets(window, WithAlpha(Type05Ink, 0.5f), 20f, 2f);
            _type05IdleDot = CreateSpriteDisc(idle, "Dot", WithAlpha(Type05Ink, 0.6f), centreX, centreY, 4f);

            RectTransform target = CreateType05Container(part, "Target");
            _type05TargetRoot = target.gameObject;
            _type05Box = CreateType05Container(target, "Box");
            CreateType05Frame(_type05Box, "Frame", WithAlpha(Type05Ink, 0.55f), 1.5f);
            CreateType05Brackets(_type05Box, Color.white, 24f, 4f);
            _type05Tag = CreateType05Container(target, "Tag");
            CreateType05Fill(_type05Tag, "Bar", Type05Red);
            TextMeshProUGUI tagLabel = CreateBodycamLabel(_type05Tag, "TargetLabel", "TARGET", 8f, Type05FeedRules.TagHeight * 0.5f, 0f,
                200f, 34f, TextAlignmentOptions.MidlineLeft, Type05Dark);
            _type05TagWidth = tagLabel.GetPreferredValues("TARGET").x + 16f;
            _type05Distance = CreateBodycamLabel(target, "Distance", string.Empty, 0f, 0f, 0f, 200f, 34f,
                TextAlignmentOptions.MidlineLeft, Type05Ink);
            _type05DistanceWidth = _type05Distance.GetPreferredValues("000.0M").x;
            _type05TargetRoot.SetActive(false);
        }

        private static RectTransform CreateType05Container(RectTransform parent, string name)
        {
            GameObject go = new GameObject(name, typeof(RectTransform));
            go.transform.SetParent(parent, worldPositionStays: false);
            SetLayerRecursive(go, UiRenderLayer);
            RectTransform rt = go.GetComponent<RectTransform>();
            Stretch(rt);
            return rt;
        }

        private static GameObject CreateType05Fill(RectTransform parent, string name, Color color)
        {
            Image image = CreateBodycamImage(parent, name, color, null, 0f, 0f, 0f, 0f);
            Stretch(image.rectTransform);
            return image.gameObject;
        }

        private static GameObject CreateType05Frame(RectTransform parent, string name, Color color, float thickness)
        {
            RectTransform frame = CreateType05Container(parent, name);
            CreateBorder(frame, color, thickness);
            return frame.gameObject;
        }

        /// <summary>Four L-shaped corner brackets on <paramref name="frame"/>'s corners: two bars each.</summary>
        private static Image[] CreateType05Brackets(RectTransform frame, Color color, float arm, float thickness)
        {
            var bars = new Image[8];
            for (int corner = 0; corner < 4; corner++)
            {
                var anchor = new Vector2(corner & 1, corner >> 1);
                bars[corner * 2] = CreateBorderEdge(frame, "BracketH", anchor, anchor, anchor, new Vector2(arm, thickness), color);
                bars[corner * 2 + 1] = CreateBorderEdge(frame, "BracketV", anchor, anchor, anchor, new Vector2(thickness, arm), color);
            }
            return bars;
        }

        private static void PlaceType05Plate(float wordWidth)
        {
            PlaceBodycamRect(_type05Plate, _type05PlateLeft, Type05StateCentre - Type05PlateHalfHeight,
                _type05PlateLeft + wordWidth + 20f, Type05StateCentre + Type05PlateHalfHeight);
        }

        private static Color WithAlpha(Color color, float alpha)
        {
            color.a = alpha;
            return color;
        }

        /// <summary>
        /// Label, state word, plate tone and lost state are tracked every pass, so the overlay is right on
        /// the first frame the monitor comes back into view; the clock and the aim only advance while the
        /// monitor is observable. The aim follows its target at the repaint cadence without reporting a
        /// change; the WAKING blink reports each flip.
        /// </summary>
        private static bool RefreshType05Readouts(float now, bool monitorVisible, CCTVCamera shown)
        {
            bool lost = QuadCameraAssignment.IsFeedSignalLost(shown);
            bool changed = ApplyLeftOverlayParts(LeftFeedStyle.Type05, lost);
            MovingFeedState state = shown != null ? shown.MovingFeed : null;
            if (_type05UnitLabel == null || state == null)
            {
                if (changed)
                    _compositorDirty = true;
                return changed;
            }

            string label = shown.ResolvedLabel;
            if (!string.Equals(label, _lastType05Label, StringComparison.Ordinal))
            {
                _lastType05Label = label;
                _type05UnitLabel.text = label;
                float width = Mathf.Min(_type05UnitLabel.GetPreferredValues(label).x, Type05LabelMaxWidth);
                PlaceBodycamRect(_type05UnitLabelBar.rectTransform, Type05LabelLeft - 10f, Type05BarTop,
                    Type05LabelLeft + width + 10f, Type05BarBottom);
                changed = true;
            }

            string word = state.StatusText ?? string.Empty;
            if (!string.Equals(word, _lastType05Word, StringComparison.Ordinal))
            {
                _lastType05Word = word;
                _type05StateWord.text = word;
                PlaceType05Plate(Mathf.Min(_type05StateWord.GetPreferredValues(word).x, Type05WordMaxWidth));
                // No word, no plate: a fresh feed's status is empty until its owner sets one.
                _type05Plate.gameObject.SetActive(word.Length > 0);
                changed = true;
            }

            MovingFeedTone tone = state.Tone;
            bool toneChanged = !_type05ToneApplied || tone != _lastType05Tone;
            if (toneChanged)
            {
                _type05ToneApplied = true;
                _lastType05Tone = tone;
                _type05Blink.Restart(now, _lastCompositorRenderAt);
                Color bracket = WithAlpha(Type05Ink, Type05FeedRules.IdleWindowAlpha(tone));
                for (int i = 0; i < _type05IdleBrackets.Length; i++)
                    _type05IdleBrackets[i].color = bracket;
                _type05IdleDot.color = WithAlpha(Type05Ink, Type05FeedRules.IdleDotAlpha(tone));
            }

            bool blinkFlipped = !toneChanged && Type05FeedRules.Blinks(tone) && _type05Blink.Step(now, _lastCompositorRenderAt);
            if (toneChanged || blinkFlipped)
            {
                ApplyType05Plate(Type05FeedRules.Plate(tone, _type05Blink.On));
                changed = true;
            }

            if (monitorVisible && _cctvModeActive)
            {
                string clock = CctvScreenClock.GetShipTime24h();
                if (!string.Equals(clock, _lastType05ClockText, StringComparison.Ordinal))
                {
                    _lastType05ClockText = clock;
                    _type05ClockLabel.text = clock;
                    changed = true;
                }

                if (!lost)
                    PlaceType05Aim(shown, state);
            }

            if (changed)
                _compositorDirty = true;
            return changed;
        }

        private static void ApplyType05Plate(Type05PlateLook look)
        {
            _type05PlateDarkBar.SetActive(look.DarkBar);
            _type05PlateDimFrame.SetActive(look.DimFrame);
            _type05PlateRedFrame.SetActive(look.RedFrame);
            _type05PlateSolidBar.SetActive(look.SolidBar);
            _type05StateWord.gameObject.SetActive(look.WordShown);
            Color ink = look.WordInk == Type05WordInk.Red ? Type05Red
                : look.WordInk == Type05WordInk.Dark ? Type05Dark
                : Type05Ink;
            _type05StateWord.color = WithAlpha(ink, look.WordAlpha);
        }

        /// <summary>
        /// Frames the target's person volume through the shown feed camera, or shows the idle window when
        /// there is no target or the volume is behind the camera or out of view.
        /// </summary>
        private static void PlaceType05Aim(CCTVCamera shown, MovingFeedState state)
        {
            bool framed = false;
            Camera cam = shown.Cam;
            if (cam != null && state.HasTarget)
            {
                Transform target = state.Target;
                Vector3 foot = target != null ? target.position : state.TargetPoint;
                for (int i = 0; i < Type05FeedRules.PersonCornerCount; i++)
                {
                    Vector3 viewport = cam.WorldToViewportPoint(foot + new Vector3(
                        (i & 1) != 0 ? Type05FeedRules.PersonHalfWidth : -Type05FeedRules.PersonHalfWidth,
                        (i & 2) != 0 ? Type05FeedRules.PersonHeight : 0f,
                        (i & 4) != 0 ? Type05FeedRules.PersonHalfWidth : -Type05FeedRules.PersonHalfWidth));
                    _type05CornerX[i] = viewport.x;
                    _type05CornerY[i] = viewport.y;
                    _type05CornerZ[i] = viewport.z;
                }

                framed = Type05FeedRules.TryFrameBox(_type05CornerX, _type05CornerY, _type05CornerZ,
                    Type05FeedRules.PersonCornerCount, out Type05ViewportBox box);
                if (framed)
                {
                    Type05FeedRules.LayoutBox(box, MonitorWidth, MonitorHeight,
                        out float left, out float top, out float right, out float bottom);
                    PlaceBodycamRect(_type05Box, left, top, right, bottom);
                    float tagTop = Type05FeedRules.TagTop(top);
                    float tagLeft = Type05FeedRules.TagLeft(left, _type05TagWidth + 10f + _type05DistanceWidth, MonitorWidth);
                    PlaceBodycamRect(_type05Tag, tagLeft, tagTop, tagLeft + _type05TagWidth, tagTop + Type05FeedRules.TagHeight);
                    _type05Distance.rectTransform.anchoredPosition =
                        new Vector2(tagLeft + _type05TagWidth + 10f, -(tagTop + Type05FeedRules.TagHeight * 0.5f));

                    float metres = state.TargetDistance >= 0f
                        ? state.TargetDistance
                        : Vector3.Distance(cam.transform.position, foot + Vector3.up * (Type05FeedRules.PersonHeight * 0.5f));
                    int tenths = Type05FeedRules.DistanceTenths(metres);
                    if (tenths != _lastType05DistanceTenths)
                    {
                        _lastType05DistanceTenths = tenths;
                        _type05Distance.text = Type05FeedRules.TenthsText(tenths);
                    }
                }
            }

            if (_type05TargetRoot.activeSelf != framed)
                _type05TargetRoot.SetActive(framed);
            if (_type05IdleRoot.activeSelf == framed)
                _type05IdleRoot.SetActive(!framed);
        }

        /// <summary>Drops the TYPE-05 widget references and their change caches; the GameObjects die with the rig root.</summary>
        private static void ClearType05StyleRefs()
        {
            _type05Root = null;
            _type05UnitLabel = null;
            _type05UnitLabelBar = null;
            _type05ClockLabel = null;
            _type05Plate = null;
            _type05PlateLeft = 0f;
            _type05PlateDarkBar = null;
            _type05PlateDimFrame = null;
            _type05PlateRedFrame = null;
            _type05PlateSolidBar = null;
            _type05StateWord = null;
            _type05IdleRoot = null;
            _type05IdleBrackets = null;
            _type05IdleDot = null;
            _type05TargetRoot = null;
            _type05Box = null;
            _type05Tag = null;
            _type05TagWidth = 0f;
            _type05Distance = null;
            _type05DistanceWidth = 0f;
            _lastType05Label = null;
            _lastType05Word = null;
            _type05ToneApplied = false;
            _lastType05ClockText = null;
            _lastType05DistanceTenths = -1;
        }
    }
}
