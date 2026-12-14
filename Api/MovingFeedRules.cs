using System;
using Y4NGZCompany.ShipSystems.Surveillance;

namespace LethalCCTV.Api
{
    /// <summary>The plate a moving feed's state word sits in (<c>MovingCameraFeeds.SetStatus</c>).</summary>
    internal enum MovingFeedTone
    {
        /// <summary>Dim four-bar frame, light word.</summary>
        Dim,
        /// <summary>Red frame and red word, blinking.</summary>
        Warning,
        /// <summary>Solid red plate, dark word.</summary>
        Alert,
    }

    /// <summary>
    /// Unity-free parsers for the strings another plugin passes to <c>MovingCameraFeeds</c>.
    /// Every comparison is ordinal and ignores case; an unknown value takes the default.
    /// </summary>
    internal static class MovingFeedRules
    {
        internal const string StyleFacility = "facility";
        internal const string StyleType05 = "type05";
        internal const string ToneDim = "dim";
        internal const string ToneWarning = "warning";
        internal const string ToneAlert = "alert";
        internal const string FallbackLabel = "FEED";

        /// <summary><c>type05</c> is the TYPE-05 look; anything else the facility frame.</summary>
        internal static LeftFeedStyle ResolveStyle(string style) =>
            string.Equals(style, StyleType05, StringComparison.OrdinalIgnoreCase) ? LeftFeedStyle.Type05 : LeftFeedStyle.Facility;

        /// <summary><c>warning</c> and <c>alert</c> are their tones; anything else is dim.</summary>
        internal static MovingFeedTone ResolveTone(string tone)
        {
            if (string.Equals(tone, ToneWarning, StringComparison.OrdinalIgnoreCase))
                return MovingFeedTone.Warning;
            if (string.Equals(tone, ToneAlert, StringComparison.OrdinalIgnoreCase))
                return MovingFeedTone.Alert;
            return MovingFeedTone.Dim;
        }

        /// <summary>The trimmed label; a null or blank one is <c>FEED</c>.</summary>
        internal static string ResolveLabel(string label) =>
            string.IsNullOrWhiteSpace(label) ? FallbackLabel : label.Trim();

        /// <summary>A given distance in metres; a negative or NaN one means "measure each repaint" (-1).</summary>
        internal static float ResolveDistance(float distance) =>
            distance >= 0f ? distance : -1f;
    }
}
