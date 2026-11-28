using System;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// The Unity-free half of <see cref="CrtDockLayout"/>: the design constants and the dock
    /// math. Kept apart so the regression harness runs the exact numbers the overlays lay out
    /// with (#1614 P6 HUD floors) instead of a copy that could drift.
    /// </summary>
    internal static partial class CrtDockLayout
    {
        internal const float DesignHeight = 356f;
        internal const float DefaultDesignWidth = 680f;
        internal const float MinDesignWidth = 400f;
        internal const float MaxDesignWidth = 1100f;

        /// <summary>
        /// Design width and uniform scale for a dock of the given size, with no current width to
        /// hold on to: what TryResolveDock settles on for a freshly docked overlay.
        /// </summary>
        internal static void ResolveDockMetrics(float dockWidth, float dockHeight, out float designWidth, out float scale)
        {
            designWidth = ResolveDesignWidth(dockWidth, dockHeight);
            scale = ResolveScale(dockWidth, dockHeight, designWidth);
        }

        /// <summary>The design width that fills a dock of this aspect at the fixed design height.</summary>
        internal static float ResolveDesignWidth(float dockWidth, float dockHeight)
        {
            float width = Math.Max(1f, dockWidth);
            float height = Math.Max(1f, dockHeight);
            return Math.Min(Math.Max(DesignHeight * (width / height), MinDesignWidth), MaxDesignWidth);
        }

        /// <summary>
        /// Height drives the scale so glyph sizes stay predictable; the width term only bites
        /// for docks whose aspect fell outside the design-width clamp.
        /// </summary>
        internal static float ResolveScale(float dockWidth, float dockHeight, float designWidth)
        {
            float width = Math.Max(1f, dockWidth);
            float height = Math.Max(1f, dockHeight);
            return Math.Min(height / DesignHeight, width / designWidth);
        }
    }
}
