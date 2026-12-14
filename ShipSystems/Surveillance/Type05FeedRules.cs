using System;
using System.Globalization;
using LethalCCTV.Api;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>The ink of the TYPE-05 state word.</summary>
    internal enum Type05WordInk
    {
        /// <summary>Pale scanner pink.</summary>
        Light,
        /// <summary>Scanner red.</summary>
        Red,
        /// <summary>The dark plate colour, on the solid red bar.</summary>
        Dark,
    }

    /// <summary>Which pieces of the TYPE-05 state plate draw, and the word's ink.</summary>
    internal readonly struct Type05PlateLook
    {
        internal readonly bool DarkBar;
        internal readonly bool DimFrame;
        internal readonly bool RedFrame;
        internal readonly bool SolidBar;
        internal readonly bool WordShown;
        internal readonly Type05WordInk WordInk;
        internal readonly float WordAlpha;

        internal Type05PlateLook(bool darkBar, bool dimFrame, bool redFrame, bool solidBar, bool wordShown,
            Type05WordInk wordInk, float wordAlpha)
        {
            DarkBar = darkBar;
            DimFrame = dimFrame;
            RedFrame = redFrame;
            SolidBar = solidBar;
            WordShown = wordShown;
            WordInk = wordInk;
            WordAlpha = wordAlpha;
        }
    }

    /// <summary>A target's projected box in viewport space (0..1, y up), already clamped to the view.</summary>
    internal readonly struct Type05ViewportBox
    {
        internal readonly float MinX;
        internal readonly float MinY;
        internal readonly float MaxX;
        internal readonly float MaxY;

        internal Type05ViewportBox(float minX, float minY, float maxX, float maxY)
        {
            MinX = minX;
            MinY = minY;
            MaxX = maxX;
            MaxY = maxY;
        }
    }

    /// <summary>
    /// Unity-free rules of the TYPE-05 left-monitor style: the state plate per tone, the distance text,
    /// framing the target box from projected corners and its canvas layout. Canvas numbers are units of
    /// the 768x576 monitor canvas, origin top-left, y down.
    /// </summary>
    internal static class Type05FeedRules
    {
        /// <summary>The target volume: an upright person 0.6 m wide and 1.9 m tall standing on the target point.</summary>
        internal const float PersonHalfWidth = 0.3f;
        internal const float PersonHeight = 1.9f;
        internal const int PersonCornerCount = 8;
        // Padding between the projected volume and the box, and the TARGET tag's rise above the box.
        internal const float BoxPadding = 10f;
        internal const float TagRise = 44f;
        internal const float TagHeight = 40f;
        // The distance shown beside TARGET is clamped to 0.0M..999.9M.
        internal const int MaxDistanceTenths = 9999;

        /// <summary>Only the WAKING tone blinks.</summary>
        internal static bool Blinks(MovingFeedTone tone) => tone == MovingFeedTone.Warning;

        /// <summary>
        /// Dim: a dark bar, a dim light frame and a light word. Warning: the dark bar, a red frame and a red
        /// word; while the blink is off only the dark bar stays. Alert: a solid red bar with a dark word.
        /// </summary>
        internal static Type05PlateLook Plate(MovingFeedTone tone, bool blinkOn)
        {
            switch (tone)
            {
                case MovingFeedTone.Warning:
                    return new Type05PlateLook(true, false, blinkOn, false, blinkOn, Type05WordInk.Red, 1f);
                case MovingFeedTone.Alert:
                    return new Type05PlateLook(false, false, false, true, true, Type05WordInk.Dark, 1f);
                default:
                    return new Type05PlateLook(true, true, false, false, true, Type05WordInk.Light, 0.8f);
            }
        }

        /// <summary>The idle window's corner brackets: faint for a dim tone, bright otherwise.</summary>
        internal static float IdleWindowAlpha(MovingFeedTone tone) => tone == MovingFeedTone.Dim ? 0.5f : 0.9f;

        /// <summary>The idle window's centre dot.</summary>
        internal static float IdleDotAlpha(MovingFeedTone tone) => tone == MovingFeedTone.Dim ? 0.6f : 0.9f;

        /// <summary>Metres in whole tenths, rounded half away from zero, clamped to 0..999.9; NaN is 0.</summary>
        internal static int DistanceTenths(float metres)
        {
            if (!(metres > 0f))
                return 0;
            double tenths = Math.Round(metres * 10.0, MidpointRounding.AwayFromZero);
            return tenths >= MaxDistanceTenths ? MaxDistanceTenths : (int)tenths;
        }

        /// <summary>The distance beside TARGET, one decimal and an M, in the invariant culture: <c>7.4M</c>.</summary>
        internal static string DistanceText(float metres) => TenthsText(DistanceTenths(metres));

        internal static string TenthsText(int tenths) =>
            (tenths / 10.0).ToString("0.0", CultureInfo.InvariantCulture) + "M";

        /// <summary>
        /// Frames the target from its projected corners (viewport x, y and depth z). No box when any corner
        /// is at or behind the camera plane, or when the box lies wholly outside the view; otherwise the box
        /// clamped to the view.
        /// </summary>
        internal static bool TryFrameBox(float[] x, float[] y, float[] z, int count, out Type05ViewportBox box)
        {
            box = default;
            if (count <= 0)
                return false;

            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            for (int i = 0; i < count; i++)
            {
                if (!(z[i] > 0f))
                    return false;
                minX = Math.Min(minX, x[i]);
                maxX = Math.Max(maxX, x[i]);
                minY = Math.Min(minY, y[i]);
                maxY = Math.Max(maxY, y[i]);
            }

            if (maxX < 0f || minX > 1f || maxY < 0f || minY > 1f)
                return false;

            box = new Type05ViewportBox(Clamp01(minX), Clamp01(minY), Clamp01(maxX), Clamp01(maxY));
            return true;
        }

        /// <summary>The box on the canvas: the viewport box padded by <see cref="BoxPadding"/> and kept on the canvas.</summary>
        internal static void LayoutBox(in Type05ViewportBox box, float canvasWidth, float canvasHeight,
            out float left, out float top, out float right, out float bottom)
        {
            left = Clamp(box.MinX * canvasWidth - BoxPadding, 0f, canvasWidth);
            right = Clamp(box.MaxX * canvasWidth + BoxPadding, 0f, canvasWidth);
            top = Clamp((1f - box.MaxY) * canvasHeight - BoxPadding, 0f, canvasHeight);
            bottom = Clamp((1f - box.MinY) * canvasHeight + BoxPadding, 0f, canvasHeight);
        }

        /// <summary>The TARGET tag's top: <see cref="TagRise"/> above the box, never above the canvas.</summary>
        internal static float TagTop(float boxTop) => Math.Max(0f, boxTop - TagRise);

        /// <summary>The tag's left edge: the box's, moved left so the tag and the distance stay on the canvas.</summary>
        internal static float TagLeft(float boxLeft, float groupWidth, float canvasWidth) =>
            Math.Max(0f, Math.Min(boxLeft, canvasWidth - groupWidth));

        private static float Clamp01(float value) => Clamp(value, 0f, 1f);

        private static float Clamp(float value, float min, float max) => value < min ? min : value > max ? max : value;
    }

    /// <summary>
    /// The WAKING plate's blink, stepped by the left compositor's repaints. The plate flips at most once
    /// per compositor render (only after a render showed the last state, read from the time of the last
    /// render) and only once a half period passed since the last flip. On a flip the next half period
    /// starts where this one was due, so at high repaint rates it averages
    /// <see cref="HalfPeriodSeconds"/>; after a gap of a whole period or more it restarts from now. At
    /// 24 repaints a second that is about two blinks a second; at 3 or 2 repaints a second every repaint
    /// alternates.
    /// </summary>
    internal sealed class Type05BlinkStepper
    {
        internal const float HalfPeriodSeconds = 0.25f;
        // Float noise on render times at exactly a half period must not push a flip to the next render.
        private const float ToleranceSeconds = 0.001f;

        private float _dueFrom;
        private float _renderStamp;

        /// <summary>Whether the plate is lit.</summary>
        internal bool On { get; private set; } = true;

        /// <summary>Starts the blink lit at <paramref name="now"/>; it may first flip after the next render.</summary>
        internal void Restart(float now, float lastRenderAt)
        {
            On = true;
            _dueFrom = now;
            _renderStamp = lastRenderAt;
        }

        /// <summary>
        /// One readout pass at <paramref name="now"/>; <paramref name="lastRenderAt"/> is the time of the
        /// last finished compositor render. True when the plate flipped.
        /// </summary>
        internal bool Step(float now, float lastRenderAt)
        {
            if (lastRenderAt == _renderStamp)
                return false;

            float since = now - _dueFrom;
            if (since < HalfPeriodSeconds - ToleranceSeconds)
                return false;

            On = !On;
            _dueFrom = since < 2f * HalfPeriodSeconds ? _dueFrom + HalfPeriodSeconds : now;
            _renderStamp = lastRenderAt;
            return true;
        }
    }
}
