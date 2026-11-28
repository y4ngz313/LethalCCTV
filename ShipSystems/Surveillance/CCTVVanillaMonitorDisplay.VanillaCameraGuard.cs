using UnityEngine;
using Y4NGZCompany.Core.Compat;
using Y4NGZCore.Diagnostics;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class CCTVVanillaMonitorDisplay
    {
        // Always-running sweep over the two vanilla cameras that can render every
        // frame with no visible consumer. Runs from the very top of Tick, BEFORE the
        // purchase/mode early returns, so it stays engaged across round transitions
        // and after CCTV releases the monitor wall.
        private const float VanillaCameraGuardIntervalSeconds = 0.5f;
        private const float VanillaCameraGuardReportIntervalSeconds = 60f;
        private const float HeadMountedLookupIntervalSeconds = 5f;

        private static float _nextVanillaCameraGuardAt;
        private static float _nextVanillaCameraGuardReportAt;
        private static float _nextHeadMountedLookupAt;
        private static Camera _vanillaHeadMountedCamera;
        private static long _headMountedGuardDisables;
        private static long _mapCameraGuardDisables;
        private static bool _headMountedGuardLogged;
        private static bool _headMountedGuardDisabled;
        private static bool _mapScreenUnfreezeLogged;
        // One Info per Shutdown cycle when the guard/render gate first reports skips;
        // the 60 s count line itself prints only with Performance Timing Logging on.
        private static bool _vanillaCameraGuardStartLogged;

        private static void TickVanillaCameraGuard(float now)
        {
            if (now < _nextVanillaCameraGuardAt)
                return;
            _nextVanillaCameraGuardAt = now + VanillaCameraGuardIntervalSeconds;

            try
            {
                GuardVanillaHeadMountedCamera(now);
                GuardVanillaMapCamera();
            }
            catch (System.Exception ex)
            {
                if (LogGate.Once("LethalCCTV.Monitor.vanillaCameraGuard", LogScope.Round))
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Vanilla-camera guard sweep failed; the vanilla cameras can keep rendering this round; check the OpenBodyCams and vanilla camera state: {ex.Message}");
            }

            ReportVanillaCameraGuard(now);
        }

        /// <summary>
        /// The vanilla 'HeadMountedCamera' body-cam rig starts rendering
        /// every frame (~3 ms) as soon as OpenBodyCams is loaded and the CCTV Terminal
        /// is purchased, and stays on regardless of whether anything actually displays
        /// its output. The only visible consumers are the vanilla right-monitor
        /// headMountedCamUI RawImage and OBC's active bodycam focus slot. When neither
        /// is consuming the output the camera is forced off so it stops costing the
        /// render budget.
        /// </summary>
        private static void GuardVanillaHeadMountedCamera(float now)
        {
            bool hasConsumer = OpenBodyCamsCompat.HasVisibleConsumer();

            if (hasConsumer)
            {
                // Re-enable the camera if the guard previously disabled it. A
                // destroyed instance (scene rebuild) was never disabled by us;
                // the replacement starts in vanilla's state, so just drop the flag.
                if (_headMountedGuardDisabled)
                {
                    if (_vanillaHeadMountedCamera != null)
                        _vanillaHeadMountedCamera.enabled = true;
                    _headMountedGuardDisabled = false;
                }
                return;
            }

            // No visible consumer: locate and disable the camera.
            if (_vanillaHeadMountedCamera == null)
            {
                if (now < _nextHeadMountedLookupAt)
                    return;
                _nextHeadMountedLookupAt = now + HeadMountedLookupIntervalSeconds;
                // Search Camera.allCameras, not the scene hierarchy: only an ENABLED
                // camera ever needs the guard (a disabled one renders nothing), and
                // allCameras contains exactly the enabled set — typically a dozen entries.
                _vanillaHeadMountedCamera = FindEnabledCameraByName("HeadMountedCamera");
                if (_vanillaHeadMountedCamera == null)
                    return;
            }

            if (!_vanillaHeadMountedCamera.enabled)
                return;

            _vanillaHeadMountedCamera.enabled = false;
            _headMountedGuardDisabled = true;
            _headMountedGuardDisables++;
            if (!_headMountedGuardLogged)
            {
                _headMountedGuardLogged = true;
                SurveillanceBootstrap.Log?.LogWarning(
                    "[LethalCCTV] Vanilla-camera guard disabled the always-on vanilla HeadMountedCamera " +
                    "(no visible consumer; y4ngz313/Y4NGZCompany#303, #1139).");
            }
        }

        // Reused buffer for Camera.GetAllCameras so the 5s lookup allocates nothing
        // beyond occasional growth. Entries are cleared after each scan so the
        // buffer never pins destroyed cameras.
        private static Camera[] _cameraScanBuffer = new Camera[16];

        private static Camera FindEnabledCameraByName(string cameraName)
        {
            int count = Camera.allCamerasCount;
            if (count <= 0)
                return null;
            if (_cameraScanBuffer.Length < count)
                _cameraScanBuffer = new Camera[Mathf.NextPowerOfTwo(count)];

            int written = Camera.GetAllCameras(_cameraScanBuffer);
            Camera found = null;
            for (int i = 0; i < written; i++)
            {
                Camera candidate = _cameraScanBuffer[i];
                if (found == null && candidate != null && candidate.name == cameraName)
                    found = candidate;
                _cameraScanBuffer[i] = null;
            }

            return found;
        }

        /// <summary>
        /// After CCTV releases the lower monitors, RestoreVanillaLowerMonitorFeeds
        /// puts mapScreen.enabled back to its captured value; if that capture (or any
        /// later teardown) left the ManualCameraRenderer disabled, nothing manages
        /// cam.enabled and whatever state the round-end sequence set freezes for the
        /// whole next round. Un-freeze the MCR so vanilla resumes
        /// management, and independently re-apply vanilla's own observability
        /// conditions — SwitchScreenOn-style paths set cam.enabled directly without
        /// consulting MeetsCameraEnabledConditions, bypassing the Harmony guard in
        /// OpenBodyCamsCompat.
        /// </summary>
        private static void GuardVanillaMapCamera()
        {
            // While CCTV suppression owns the wall the Reassert paths keep the map
            // camera off; this guard covers everything outside that window.
            if (_suppressionCaptured)
                return;

            // A cooperating feature (for example the quota unlock screen)
            // owns the same material slot and deliberately suspended this
            // writer. Do not undo that ownership from the recovery guard.
            if (CCTVShipSystemsBridge.IsPrimaryMonitorTakeoverActive())
                return;

            // The quota presentation suspends the same vanilla producers for
            // the ceremony's length (the announcement holds the map screen,
            // the ceremony ribbon holds the interior-camera monitor) without
            // necessarily holding the primary scope. Re-enabling a suspended
            // writer here would put a live feed back over the broadcast; the
            // feeds resume at scope release, when the ceremony restores them.
            if (CCTVShipSystemsBridge.IsQuotaPresentationActive())
                return;

            StartOfRound sor = StartOfRound.Instance;
            ManualCameraRenderer mapScreen = sor != null ? sor.mapScreen : null;
            if (mapScreen == null)
                return;

            if (!mapScreen.enabled)
            {
                mapScreen.enabled = true;
                if (!_mapScreenUnfreezeLogged)
                {
                    _mapScreenUnfreezeLogged = true;
                    SurveillanceBootstrap.Log?.LogWarning(
                        "[LethalCCTV] Vanilla-camera guard re-enabled the frozen vanilla mapScreen renderer " +
                        "so vanilla resumes managing its camera (y4ngz313/Y4NGZCompany#304).");
                }
            }

            Camera mapCam = mapScreen.mapCamera != null ? mapScreen.mapCamera : mapScreen.cam;
            if (mapCam == null || !mapCam.enabled)
                return;

            var player = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (player == null)
                return;

            // Mirror of the vanilla hard disable/location conditions used by
            // OpenBodyCamsCompat.GateOpenBodyCamsMapCameraPostfix.
            bool disabledByVanilla = mapScreen.currentCameraDisabled;
            if (!sor.inShipPhase)
            {
                disabledByVanilla |= !player.isInHangarShipRoom && !mapScreen.overrideRadarCameraOnAlways;
                disabledByVanilla |= !sor.shipDoorsEnabled
                    && (sor.currentPlanetPrefab == null || !sor.currentPlanetPrefab.activeSelf);
            }

            if (!disabledByVanilla)
                return;

            mapCam.enabled = false;
            _mapCameraGuardDisables++;
        }

        /// <summary>Warning level on purpose, same rationale as the compositor gate
        /// report: Info is filtered off disk in the diagnostic profiles. The 60 s
        /// count prints only while Performance Timing Logging is on; otherwise one Info
        /// line when skipping first starts. The counters drain every window either way.</summary>
        private static void ReportVanillaCameraGuard(float now)
        {
            if (_nextVanillaCameraGuardReportAt <= 0f)
            {
                _nextVanillaCameraGuardReportAt = now + VanillaCameraGuardReportIntervalSeconds;
                return;
            }

            if (now < _nextVanillaCameraGuardReportAt)
                return;

            _nextVanillaCameraGuardReportAt = now + VanillaCameraGuardReportIntervalSeconds;
            // Drained every window, printed or not, so each count covers 60s.
            VanillaMonitorRenderGate.TakeSkippedRenderCounts(
                out long gateMap, out long gateHeadMounted, out long gateSecurity, out long gateShip);
            if (_headMountedGuardDisables <= 0L && _mapCameraGuardDisables <= 0L
                && gateMap <= 0L && gateHeadMounted <= 0L && gateSecurity <= 0L && gateShip <= 0L)
                return;

            bool firstSkipReport = !_vanillaCameraGuardStartLogged;
            _vanillaCameraGuardStartLogged = true;
            if (SurveillanceBootstrap.PerformanceTimingEnabled)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV.Timing] vanilla-camera guard re-disabled HeadMountedCamera x{_headMountedGuardDisables}, " +
                    $"MapCamera x{_mapCameraGuardDisables}; render gate skipped MapCamera x{gateMap}, " +
                    $"HeadMountedCamera x{gateHeadMounted}, SecurityCamera x{gateSecurity}, ShipCamera x{gateShip} " +
                    $"in the last {VanillaCameraGuardReportIntervalSeconds:0}s (see #303/#304/#1433).");
            }
            else if (firstSkipReport)
            {
                SurveillanceBootstrap.Log?.LogInfo(
                    "[LethalCCTV.Timing] vanilla-camera guard / render gate started skipping vanilla camera renders " +
                    "(see #303/#304/#1433); per-window counts print only with Performance Timing Logging on.");
            }
            _headMountedGuardDisables = 0L;
            _mapCameraGuardDisables = 0L;
        }
    }
}
