using UnityEngine;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>The stock spotting-arc and world-marker colours; a HUD theme package restyles them through its CCTV surface renderers instead.</summary>
    internal static class CctvHudSkinPalette
    {
        internal const int HostileColorKind = 1;

        private static readonly Color MarkerGreen = new Color(0.10f, 1f, 0.35f, 1f);
        private static readonly Color MarkerRed = new Color(1f, 0.12f, 0.12f, 1f);

        internal static readonly CctvHudSkinColors Stock = new CctvHudSkinColors(MarkerGreen, MarkerRed);
    }

    internal readonly struct CctvHudSkinColors
    {
        internal readonly Color MarkerNeutral;
        internal readonly Color MarkerHostile;

        internal CctvHudSkinColors(Color markerNeutral, Color markerHostile)
        {
            MarkerNeutral = markerNeutral;
            MarkerHostile = markerHostile;
        }

        internal Color Arc(float progress01, float alpha)
        {
            Color color = CctvDetectionPalette.ForProgress(progress01);
            color.a = alpha;
            return color;
        }

        internal Color Marker(int colorKind)
        {
            return colorKind == CctvHudSkinPalette.HostileColorKind ? MarkerHostile : MarkerNeutral;
        }
    }
}
