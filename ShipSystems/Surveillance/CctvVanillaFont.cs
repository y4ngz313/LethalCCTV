using System;
using System.Collections.Generic;
using TMPro;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Experience.Fonts;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// The one place CCTV text asks Core for the game's true distance-field 3270 font.
    /// The terminal and clock fonts are bitmap atlases that lose strokes at small sizes; the
    /// distance-field asset draws the same face cleanly at any size. Callers try it first and keep
    /// their font chain (the ship terminal's own font and material, the control-tip line, the
    /// TMP default) as the fallback. A miss is logged
    /// at Info: Core's <c>VanillaFonts</c> already warns once per scan.
    /// </summary>
    internal static class CctvVanillaFont
    {
        // The choice last logged per consumer: the font instance, or null for a logged miss.
        private static readonly Dictionary<string, TMP_FontAsset> LoggedChoice =
            new Dictionary<string, TMP_FontAsset>(StringComparer.Ordinal);

        /// <summary>
        /// The loaded distance-field 3270 font, or false when the game has none loaded (the caller
        /// keeps its fallback chain). The choice is logged once per consumer per font instance, so a
        /// later scene that loads or loses the font shows up in the log again.
        /// </summary>
        internal static bool TryGetSdf3270(string consumer, out TMP_FontAsset font)
        {
            // A font without a material cannot be drawn by TMP at all, so it counts as a miss.
            if (!VanillaFonts.TryGetHud3270Sdf(out font) || font.material == null)
                font = null;

            // Reference identity, not Unity's ==: a destroyed font's wrapper still differs from the
            // instance that replaces it and from a miss.
            if (LoggedChoice.TryGetValue(consumer, out TMP_FontAsset logged) && ReferenceEquals(logged, font))
                return font != null;

            LoggedChoice[consumer] = font;
            if (font != null)
                SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] Fonts: {consumer} uses vanilla 3270 SDF '{font.name}'");
            else
                SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] Fonts: {consumer} found no true-SDF 3270 font; keeping its fallback chain");
            return font != null;
        }
    }
}
