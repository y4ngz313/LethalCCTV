namespace Y4NGZCompany.ShipSystems.Surveillance
{
    // #1433 S6: Unity-free decision for the vanilla ship-monitor render gate
    // (VanillaMonitorRenderGate). Source-linked into tests/CctvGameplayRegression.
    internal static class VanillaMonitorRenderGatePolicy
    {
        // Surface visibility is re-evaluated at most this often while looking steadily,
        // and immediately when the view camera rotates past ~10 degrees (cos 10° ≈ 0.985).
        internal const float VisibilityRefreshSeconds = 0.25f;
        internal const float ViewTurnRefreshDotThreshold = 0.985f;

        // The ship room and its open doorway lie within ~16 m of the monitor wall,
        // so 20 m keeps every in-ship and doorway view while excluding the facility
        // (interiors sit ~200 m below the moon surface) and the open moon.
        internal const float MaxViewDistanceMeters = 20f;
        internal const float MaxViewDistanceSqr = MaxViewDistanceMeters * MaxViewDistanceMeters;

        internal static bool IsSurfaceViewed(bool insideViewFrustum, float sqrDistanceToSurface)
            => insideViewFrustum && sqrDistanceToSurface <= MaxViewDistanceSqr;

        internal static bool ShouldForceVisibilityRefresh(bool hasLastForward, float forwardDot)
            => !hasLastForward || forwardDot < ViewTurnRefreshDotThreshold;

        internal static bool AllowsRender(
            bool gateEnabled, bool viewKnown, bool inTerminalMenu, bool operatorSeatFocused, bool anySurfaceViewed,
            bool displacedMap = false, bool externalView = false, bool warmedUp = true)
        {
            if (!gateEnabled) return true;                         // config off: vanilla unchanged
            if (inTerminalMenu || externalView) return true;
            // CCTV uses its own radar. Seat focus alone does not consume the
            // covered vanilla map, but an active bodycam still can.
            if (operatorSeatFocused && !displacedMap) return true;
            // Allow one initial frame per lobby so each non-displaced monitor RT is initialized
            // instead of holding stale or aliased previous-lobby pixels while facing away.
            if (!warmedUp && !displacedMap) return true;
            if (!viewKnown) return true;                           // no view camera / no surface: fail open
            return anySurfaceViewed;
        }

        // Mirrors ManualCameraRenderer.Update's cadence (decompile 841-866): true on frames
        // where vanilla would have enabled the camera, so skipped renders are counted in the
        // same units as the profiler's render counts. fps <= 0 never fires (1/0 = +inf), as in vanilla.
        internal static bool AdvanceVanillaCadence(ref float elapsed, float deltaTime, bool renderAtLowerFramerate, float fps)
        {
            if (!renderAtLowerFramerate) return true;
            elapsed += deltaTime;
            if (elapsed > 1f / fps) { elapsed = 0f; return true; }
            return false;
        }
    }
}
