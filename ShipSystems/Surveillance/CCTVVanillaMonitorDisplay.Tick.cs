using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;
using TMPro;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class CCTVVanillaMonitorDisplay
    {
        internal static void Tick()
        {
            EnsureDriverDiscoveryRound();
            long tickStepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            // Must run before every early return below so the guard
            // survives round transitions and CCTV teardown.
            TickVanillaCameraGuard(Time.unscaledTime);
            RecordBindMaintenanceStep("CCTVVanillaMonitorDisplay.Tick.VanillaCameraGuard", tickStepStartedAt);

            if (!CCTVTerminalUnlockable.IsPurchased())
            {
                CancelCompositorRenders();
                SetCctvModeActive(false, announce: false);
                SetActive(false);
                TickTargetOutlinesTimed(active: false);
                return;
            }

            if (!_cctvModeActive || QuadMonitor.QuadRTs == null)
            {
                CancelCompositorRenders();
                SetActive(false);
                TickTargetOutlinesTimed(active: false);
                return;
            }

            tickStepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            EnsureRenderRig();
            RecordBindMaintenanceStep("CCTVVanillaMonitorDisplay.Tick.EnsureRenderRig", tickStepStartedAt);
            if (_leftRenderTexture == null || _rightRenderTexture == null)
            {
                CancelCompositorRenders();
                TickTargetOutlinesTimed(active: false);
                return;
            }

            // Ship power gate. The vanilla blackout in ShipSystemsController
            // only collects MonitorWall renderers named 'Cube' and
            // 'SingleScreen', so the two large lower monitors CCTV owns on
            // 'Cube.001' would stay fully lit through a battery break while the
            // rest of the ship goes dark. CCTV owns those slots, so CCTV blanks
            // them: hold the bindings (releasing them every frame would thrash
            // the vanilla material restore) and clear both feeds to black until
            // power comes back.
            if (!CCTVShipSystemsBridge.IsShipPowerOnline())
            {
                // A render still queued from a powered frame would repaint over the blank.
                CancelCompositorRenders();
                ApplyMonitorPowerBlank();
                TickTargetOutlinesTimed(active: false);
                return;
            }

            ClearMonitorPowerBlank();

            float now = Time.unscaledTime;
            tickStepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            bool monitorVisible = IsMonitorWorkVisible();
            bool allowRadarWork = MonitorFocus.IsFocused || monitorVisible;
            VanillaRadarFeed.SetActive(allowRadarWork);

            ReassertCctvScreenOwnershipFast(now);
            UpdateLeftSwitchFlash(now);
            RecordBindMaintenanceStep("CCTVVanillaMonitorDisplay.Tick.VisibilityAndFastReassert", tickStepStartedAt);
            TickTargetOutlinesTimed(active: ShouldRunTargetOutlines());

            // The driver registry builds (or rescans) on its own ship-stage gate frame
            // before the maintenance, which then only does registry lookups.
            long registryStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            bool registryReady = StepDriverRegistry(monitorVisible);
            RecordBindMaintenanceStep("CCTVVanillaMonitorDisplay.Tick.DriverRegistry", registryStartedAt);
            if (registryReady && ShouldRunBindMaintenance(now, monitorVisible))
            {
                long maintenanceStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                bool maintenanceChanged = false;
                long maintenanceStepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                DumpMonitorDiagnosticsOnce();
                RecordBindMaintenanceStep(
                    "CCTVVanillaMonitorDisplay.BindMaintenance.Diagnostics",
                    maintenanceStepStartedAt);

                maintenanceStepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                maintenanceChanged |= EnsureWorldUiOverlays();
                RecordBindMaintenanceStep(
                    "CCTVVanillaMonitorDisplay.BindMaintenance.EnsureWorldUiOverlays",
                    maintenanceStepStartedAt);

                maintenanceStepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                SuppressVanillaLowerMonitorFeeds();
                RecordBindMaintenanceStep(
                    "CCTVVanillaMonitorDisplay.BindMaintenance.SuppressVanillaLowerMonitorFeeds",
                    maintenanceStepStartedAt);

                long bindStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                maintenanceStepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                maintenanceChanged |= BindLeftMonitorTexture();
                RecordBindMaintenanceStep(
                    "CCTVVanillaMonitorDisplay.BindMaintenance.BindLeftMonitorTexture",
                    maintenanceStepStartedAt);

                maintenanceStepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                maintenanceChanged |= BindRightMonitorTexture();
                RecordBindMaintenanceStep(
                    "CCTVVanillaMonitorDisplay.BindMaintenance.BindRightMonitorTexture",
                    maintenanceStepStartedAt);

                RecordBindMaintenanceStep("CCTVVanillaMonitorDisplay.BindMaintenance.Bind", bindStartedAt);
                QueueDriverRediscovery(now);

                maintenanceStepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                maintenanceChanged |= SyncSlotTextures();
                RecordBindMaintenanceStep(
                    "CCTVVanillaMonitorDisplay.BindMaintenance.SyncSlotTextures",
                    maintenanceStepStartedAt);

                maintenanceStepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                maintenanceChanged |= RefreshLeftCameraLabel(now, monitorVisible);
                RecordBindMaintenanceStep(
                    "CCTVVanillaMonitorDisplay.BindMaintenance.RefreshLeftCameraLabel",
                    maintenanceStepStartedAt);

                maintenanceStepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                if (_lowerLeftRoot != null && !_lowerLeftRoot.activeSelf)
                {
                    _lowerLeftRoot.SetActive(true);
                    _lowerLeftRoot.transform.SetAsLastSibling();
                    maintenanceChanged = true;
                }
                RecordBindMaintenanceStep(
                    "CCTVVanillaMonitorDisplay.BindMaintenance.ReactivateLowerLeftOverlay",
                    maintenanceStepStartedAt);

                if (maintenanceChanged)
                {
                    _compositorDirty = true;
                    _forceFastMaterialVerify = true;
                }
                RecordBindMaintenanceStep("CCTVVanillaMonitorDisplay.Tick.BindMaintenance", maintenanceStartedAt);
            }

            if ((monitorVisible || MonitorFocus.IsFocused) && StepDriverRediscovery())
            {
                _compositorDirty = true;
                _forceFastMaterialVerify = true;
            }

            // First frame after the monitor wall comes back into view must repaint
            // and immediately reassert ownership (since unobserved frames skip the
            // per-frame post-vanilla hooks and 1 s full reassert; #2166).
            bool becameVisible = monitorVisible && !_wasMonitorVisible;
            if (becameVisible)
            {
                _compositorDirty = true;
                _forceFastMaterialVerify = true;
                _nextFastReassertAt = 0f;
                _nextReassertAt = 0f;
                ReassertCctvScreenOwnershipFast(now, force: true);
                // The facility cameras were disabled while the wall was
                // out of view, so the compositor would repaint a stale frame.
                // RequestWakeAllSlots defers the wake to the throttle's Update,
                // which lets HDRP render the feed on its own pass instead of
                // spending the frame's one scheduled manual render.
                QuadCameraAssignment.RequestWakeAllSlots();
            }

            if (CctvUnmannedPerfPolicy.ShouldRunPeriodicReassert(
                monitorVisible, MonitorFocus.IsFocused, now, _nextReassertAt))
            {
                _nextReassertAt = now + ReassertIntervalSeconds;
                ReassertCctvScreenOwnership();
            }
            _wasMonitorVisible = monitorVisible;

            // The two compositor renders are CctvRenderScheduler requests; the pass work
            // runs in the render callbacks, so it stays at render cadence even when the
            // scheduler delays a request.
            tickStepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            if (ShouldRequestCompositor(monitorVisible))
            {
                _scheduledMonitorVisible = monitorVisible;
                _scheduledAllowRadarWork = allowRadarWork;
                CctvRenderScheduler.Request(
                    CctvRenderClient.LeftCompositor,
                    ResolveCompositorInterval(),
                    _lastCompositorRenderAt <= 0f || _compositorDirty ||
                    IsLeftSwitchAnimating(now) || CctvScreenOutlineOverlay.IsFading);
                CctvRenderScheduler.Request(
                    CctvRenderClient.RightCompositor,
                    ResolveRightCompositorInterval(),
                    _rightCompositorDirty);
            }
            else
            {
                CancelCompositorRenders();
            }
            RecordBindMaintenanceStep("CCTVVanillaMonitorDisplay.Tick.RenderEnqueue", tickStepStartedAt);

            ReportSuppressedUnobservedBindMaintenance(now);
            ReportSuppressedUnobservedRepaints(now);
        }

        private static void TickTargetOutlinesTimed(bool active)
        {
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            TickCctvTargetOutlines(active);
            RecordBindMaintenanceStep("CCTVVanillaMonitorDisplay.Tick.TargetOutlines", startedAt);
        }

        private static void RecordBindMaintenanceStep(string stepName, long startedAt)
        {
            SurveillanceBootstrap.RecordLateUpdateNestedStep(
                stepName,
                System.Diagnostics.Stopwatch.GetTimestamp() - startedAt);
        }

        private static bool ShouldRunBindMaintenance(float now, bool monitorVisible)
        {
            bool observable = monitorVisible || MonitorFocus.IsFocused;
            bool due = now >= _nextBindMaintenanceAt;
            if (!due && !(_bindMaintenancePending && observable))
                return false;

            _nextBindMaintenanceAt = now + BindMaintenanceIntervalSeconds;
            if (!observable)
            {
                _bindMaintenancePending = true;
                _suppressedUnobservedBindMaintenancePasses++;
                if (!_bindMaintenanceGateLogged)
                {
                    _bindMaintenanceGateLogged = true;
                    // Info, not Warning: a healthy look-away is not a fault. One line per reset
                    // cycle (_bindMaintenanceGateLogged, cleared by the ownership reset).
                    SurveillanceBootstrap.Log?.LogInfo(
                        "[LethalCCTV.Timing] bind-maintenance gate deferred an unobserved pass; " +
                        "one maintenance pass is pending for the first observable frame.");
                }
                return false;
            }

            bool releasedPendingPass = _bindMaintenancePending;
            _bindMaintenancePending = false;
            if (releasedPendingPass && !_bindMaintenanceResumeLogged)
            {
                _bindMaintenanceResumeLogged = true;
                SurveillanceBootstrap.Log?.LogInfo(
                    "[LethalCCTV.Timing] bind-maintenance gate released its pending pass " +
                    "on the first observable frame.");
            }
            return true;
        }

        private static void ReportSuppressedUnobservedBindMaintenance(float now)
        {
            if (_nextBindMaintenanceSuppressionReportAt <= 0f)
            {
                _nextBindMaintenanceSuppressionReportAt = now + SuppressionReportIntervalSeconds;
                return;
            }

            if (now < _nextBindMaintenanceSuppressionReportAt)
                return;

            _nextBindMaintenanceSuppressionReportAt = now + SuppressionReportIntervalSeconds;
            if (_suppressedUnobservedBindMaintenancePasses <= 0L)
                return;

            // The 30 s count is a diagnostics line; the counter drains either way.
            if (SurveillanceBootstrap.PerformanceTimingEnabled)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV.Timing] bind-maintenance gate suppressed " +
                    $"{_suppressedUnobservedBindMaintenancePasses} unobserved pass(es) in the last " +
                    $"{SuppressionReportIntervalSeconds:0}s (pending={_bindMaintenancePending}, " +
                    $"focused={MonitorFocus.IsFocused}).");
            }
            _suppressedUnobservedBindMaintenancePasses = 0L;
        }

        /// <summary>Warning level on purpose: Info is filtered off disk in the diagnostic
        /// profiles that read these logs, and this line exists to prove the gate fires.
        /// Printed only while Performance Timing Logging is on; the count drains either way.</summary>
        private static void ReportSuppressedUnobservedRepaints(float now)
        {
            if (_nextSuppressionReportAt <= 0f)
            {
                _nextSuppressionReportAt = now + SuppressionReportIntervalSeconds;
                return;
            }

            if (now < _nextSuppressionReportAt)
                return;

            _nextSuppressionReportAt = now + SuppressionReportIntervalSeconds;
            if (_suppressedUnobservedRepaints <= 0L)
                return;

            if (SurveillanceBootstrap.PerformanceTimingEnabled)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV.Timing] compositor gate suppressed {_suppressedUnobservedRepaints} " +
                    $"unobserved repaint(s) in the last {SuppressionReportIntervalSeconds:0}s " +
                    $"(dirty={_compositorDirty}, focused={MonitorFocus.IsFocused})");
            }
            _suppressedUnobservedRepaints = 0L;
        }

        /// <summary>
        /// Whether this frame may ask for compositor renders at all. Cadence and the dirty
        /// bypass are CctvRenderScheduler's job; this is the observability gate.
        /// The first render after <c>_lastCompositorRenderAt</c> resets waits for it too:
        /// the _wasMonitorVisible transition and the <c>_lastCompositorRenderAt &lt;= 0f</c>
        /// bypass in Tick make that first observable render immediate while in station focus;
        /// while unfocused it waits until the shared unfocused floor has passed since
        /// the last manual render of any client.
        /// </summary>
        private static bool ShouldRequestCompositor(bool monitorVisible)
        {
            // Observability is checked BEFORE the dirty flag on purpose. The two rig
            // Camera.Render calls cost 7-10ms a pass, and _compositorDirty is set by the
            // 1s maintenance pass whenever anything changed - SyncSlotTextures flips as
            // the facility cameras cycle, RefreshLeftCameraLabel sets it directly - so
            // checking dirty first would let an unobserved repaint run about once a second
            // and add large variance to LateUpdate frame time.
            //
            // Dirty therefore means "repaint pending", not "repaint now": the flag stays
            // set while hidden and is consumed by the first render after the monitor is
            // observable again, forced by the _wasMonitorVisible transition in Tick.
            // IsMonitorWorkVisible already returns true when focused, so monitorVisible
            // is the whole predicate.
            if (!monitorVisible)
            {
                _suppressedUnobservedRepaints++;
                return false;
            }

            return true;
        }

        private static void CancelCompositorRenders()
        {
            CctvRenderScheduler.Cancel(CctvRenderClient.LeftCompositor);
            CctvRenderScheduler.Cancel(CctvRenderClient.RightCompositor);
        }

        private static float ResolveCompositorInterval()
        {
            if (MonitorFocus.IsFocused)
                return MonitorFocus.IsStationCameraFeedInteractionActive
                    ? FocusedCompositorInteractiveIntervalSeconds
                    : FocusedCompositorPassiveIntervalSeconds;
            return VisibleAmbientCompositorIntervalSeconds;
        }

        private static bool IsMonitorWorkVisible()
        {
            if (MonitorFocus.IsFocused)
                return true;

            // Mirror VanillaMonitorRenderGate: Renderer.isVisible can be tripped by secondary
            // cameras/probes, so require the local player to be near or inside the ship first.
            var player = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (player == null || player.transform == null)
                return false;
            if (!player.isInHangarShipRoom && !player.isInElevator)
            {
                Transform shipTransform = StartOfRound.Instance != null
                    ? StartOfRound.Instance.elevatorTransform
                    : null;
                if (shipTransform != null && (player.transform.position - shipTransform.position).sqrMagnitude > 400f)
                    return false;
            }

            if (IsRendererVisible(_lowerLeftBinding.Renderer) ||
                IsRendererVisible(_lowerRightBinding.Renderer) ||
                IsRendererVisible(_lowerRightAuxBinding.Renderer))
            {
                return true;
            }

            // Before first bind, do a conservative ship-room fallback so the first
            // visible frame is already painted when a player walks up to the wall.
            if (_lowerLeftBinding.IsBound || _lowerRightBinding.IsBound || _lowerRightAuxBinding.IsBound)
                return false;

            if (!player.isInHangarShipRoom && !player.isInElevator)
                return false;

            Transform ship = StartOfRound.Instance != null
                ? StartOfRound.Instance.elevatorTransform
                : null;
            if (ship == null)
                return true;

            Transform monitorWall = ship.Find(MonitorWallLookup.WallShipPath);
            Vector3 target = monitorWall != null ? monitorWall.position : ship.position;
            return (player.transform.position - target).sqrMagnitude <= 144f;
        }

        private static bool IsRendererVisible(Renderer renderer)
        {
            return renderer != null &&
                   renderer.enabled &&
                   renderer.gameObject.activeInHierarchy &&
                   renderer.isVisible;
        }

    }
}
