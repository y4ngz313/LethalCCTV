using System;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Unity-free scheduling and gating rules for unmanned/unobserved CCTV monitor upkeep
    /// (#2166). Kept pure so <c>CctvGameplayRegression</c> exercises the exact production
    /// decisions without a running game.
    /// </summary>
    internal static class CctvUnmannedPerfPolicy
    {
        internal const float MinPositiveUnmannedRadarFps = 0.5f;

        /// <summary>
        /// Only schedule the 30 s safety diff scan when the monitor wall is observable
        /// (visible to the local player or in station focus). While the player is outside
        /// or inside the facility, scanning the whole scene for ManualCameraRenderer costs
        /// ~20-23 ms on the main thread for a wall nobody can see.
        /// </summary>
        internal static bool ShouldScheduleDriverSafetyScan(
            bool driverScanPending,
            bool observable,
            float now,
            float safetyScanAt)
        {
            return !driverScanPending && observable && now >= safetyScanAt;
        }

        /// <summary>
        /// Only execute a pending driver-registry scan when the monitor wall is observable
        /// (and never on the first observable frame, so look-back never hitches).
        /// </summary>
        internal static bool ShouldRunPendingDriverScan(
            bool driverScanPending,
            bool observable,
            bool firstObservable,
            int frameCount,
            int notBeforeFrame)
        {
            return driverScanPending
                && observable
                && !firstObservable
                && frameCount >= notBeforeFrame;
        }

        /// <summary>
        /// Resolves the radar ManualCameraRenderer cadence. In station focus it runs at
        /// full <paramref name="focusedFps"/>; while unmanned it tracks half of
        /// <paramref name="unmannedIdleHz"/> (matching the right compositor's share of the
        /// shared unmanned render floor) so it never burns 4 Hz HDRP renders that the
        /// unmanned monitor does not composite. Returns 0 when unmanned renders are frozen
        /// (<paramref name="unmannedIdleHz"/> &lt;= 0).
        /// </summary>
        internal static float ResolveRadarCameraFps(
            bool focused,
            float focusedFps,
            float unmannedIdleHz)
        {
            if (focused)
                return focusedFps > 0f ? focusedFps : 0f;
            if (unmannedIdleHz <= 0f)
                return 0f;

            float half = unmannedIdleHz * 0.5f;
            float clamped = half < MinPositiveUnmannedRadarFps ? MinPositiveUnmannedRadarFps : half;
            return focusedFps > 0f && clamped > focusedFps ? focusedFps : clamped;
        }

        /// <summary>
        /// Tracks whether the radar camera has completed at least one actual render pass
        /// since setup or moon change. Must be called during LateUpdate (before HDRP renders
        /// active cameras for the current frame): seeing <paramref name="mapCameraEnabled"/>
        /// arms the latch on <paramref name="currentFrame"/>, and a later frame promotes
        /// <paramref name="hasRenderedLiveFrame"/> once that render pass has finished.
        /// </summary>
        internal static void StepUnmannedRadarRenderLatch(
            bool mapCameraEnabled,
            int currentFrame,
            ref int armedFrame,
            ref bool hasRenderedLiveFrame)
        {
            if (hasRenderedLiveFrame)
                return;
            if (armedFrame >= 0 && currentFrame > armedFrame)
            {
                hasRenderedLiveFrame = true;
                armedFrame = -1;
                return;
            }
            if (mapCameraEnabled && armedFrame < 0)
                armedFrame = currentFrame;
        }

        /// <summary>
        /// Only freeze the unmanned radar camera when <paramref name="targetFps"/> is 0 and
        /// the camera has already completed at least one live render on the current level, so
        /// <c>Unmanned Idle Render Hz = 0</c> never leaves the right monitor blank or stuck on
        /// the previous moon's radar image.
        /// </summary>
        internal static bool ShouldFreezeUnmannedRadar(
            float targetFps,
            bool hasRenderedLiveFrame)
        {
            return targetFps <= 0f && hasRenderedLiveFrame;
        }

        /// <summary>
        /// Event-driven ownership reassert after vanilla StartOfRound/MCR hooks: only run
        /// when CCTV mode is active, a target texture exists, the wall is actually observable,
        /// and this Unity lifecycle phase (Update vs LateUpdate) has not already reasserted
        /// on <paramref name="currentFrame"/>. Keeping Update and LateUpdate coalescing
        /// independent lets duplicate MCR Update hooks coalesce without skipping the
        /// StartOfRound.LateUpdate backstop on the same frame.
        /// </summary>
        internal static bool ShouldRunAfterVanillaOwnershipReassert(
            bool cctvModeActive,
            bool hasRenderTexture,
            bool monitorVisible,
            bool focused,
            int currentFrame,
            int lastPhaseReassertFrame)
        {
            if (!cctvModeActive || !hasRenderTexture)
                return false;
            if (!monitorVisible && !focused)
                return false;
            return currentFrame != lastPhaseReassertFrame;
        }

        /// <summary>
        /// Full 1 s ownership reassert only runs while the monitor wall is observable;
        /// returning to the wall forces an immediate reassert on the visibility edge.
        /// </summary>
        internal static bool ShouldRunPeriodicReassert(
            bool monitorVisible,
            bool focused,
            float now,
            float nextReassertAt)
        {
            return (monitorVisible || focused) && now >= nextReassertAt;
        }

        /// <summary>
        /// Identifies CCTV's own graphics under the lower-left monitor target so they are
        /// excluded once at capture time rather than marshaling <c>transform.name</c> on
        /// every reassert pass.
        /// </summary>
        internal static bool IsOwnedLowerLeftGraphicName(string name)
        {
            return !string.IsNullOrEmpty(name)
                && name.StartsWith("LethalCCTV_", StringComparison.OrdinalIgnoreCase);
        }
    }
}
