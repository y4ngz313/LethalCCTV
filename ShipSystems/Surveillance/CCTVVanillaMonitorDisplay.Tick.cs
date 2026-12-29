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
        private static ObserverRefresh _observerRefresh;

        private static CCTVCamera _observerCamera;

        internal static void RequestObserverRefresh(CCTVCamera target, bool immediate)
        {
            if (_wasMonitorVisible || target == null || !target.IsInteriorFeed) return;
            if (_observerCamera != target) _observerRefresh = default;
            _observerCamera = target;
            _observerRefresh.Request(Time.unscaledTime, immediate);
        }

        private static bool CanRefreshObserver => _cctvModeActive &&
            _observerCamera != null && _observerCamera == MonitorFocus.GetActiveCamera() &&
            CCTVMonitorFeedSync.IsObserverTarget(_observerCamera) &&
            CCTVShipSystemsBridge.IsShipPowerOnline();

        internal static bool TakeObserverFrame(int slot)
        {
            if (slot != MonitorFocus.ActiveSlot || !CanRefreshObserver ||
                !_observerRefresh.TakeCamera(Time.unscaledTime, Time.frameCount,
                    NightVisionBaker.MeterPending(slot), out bool meter)) return false;
            if (meter) NightVisionBaker.RequestFreshMeter(slot);
            return true;
        }

        internal static bool IsObserverBake(Camera camera) =>
            _observerRefresh.IsFinalPass(Time.frameCount) && CanRefreshObserver && _observerCamera.Cam == camera;

        internal static void ObserverBaked() => _observerRefresh.Baked(Time.frameCount);

        internal static bool IsMonitorObservable =>
            _cctvModeActive &&
            CCTVShipSystemsBridge.IsShipPowerOnline() &&
            (MonitorFocus.IsFocused || IsMonitorWorkVisible());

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

            WarmFirstEntry();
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
                _observerRefresh = default;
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
            if (monitorVisible || !CanRefreshObserver)
                _observerRefresh = default;
            if (_observerRefresh.NeedsRepaint(Time.frameCount) && !IsLeftSwitchAnimating(now))
            {
                _scheduledMonitorVisible = true;
                _scheduledAllowRadarWork = false;
                CctvRenderScheduler.Cancel(CctvRenderClient.RightCompositor);
                CctvRenderScheduler.Request(CctvRenderClient.LeftCompositor, ResolveCompositorInterval(), true);
            }
            else if (ShouldRequestCompositor(monitorVisible))
            {
                _scheduledMonitorVisible = monitorVisible;
                _scheduledAllowRadarWork = allowRadarWork;
                CctvRenderScheduler.Request(
                    CctvRenderClient.LeftCompositor,
                    ResolveCompositorInterval(),
                    TakeIdleWallCameraFrame() ||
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
            CountIdleWall(now, monitorVisible);
        }

        /// <summary>
        /// Not at the station: true once for each wall camera frame the left screen has not asked for yet.
        /// HDRP renders a camera enabled this frame only after this LateUpdate, so only the
        /// frames counted by the previous Tick (<c>_idleWallCameraLastTick</c>) are in the feed
        /// a repaint this frame composites.
        /// </summary>
        private static bool TakeIdleWallCameraFrame()
        {
            if (MonitorFocus.IsFocused ||
                _idleWallCameraLastTick <= _idleWallCameraRequested)
                return false;
            _idleWallCameraRequested = _idleWallCameraLastTick;
            return true;
        }

        /// <summary>
        /// Recon Logging only: while the local player only watches the wall, one line
        /// per 10 s with the idle camera's frames, the left and right compositor repaints and the
        /// left repaints that showed a camera frame no earlier repaint had shown.
        /// </summary>
        private static void CountIdleWall(float now, bool monitorVisible)
        {
            long camera = CCTVCameraThrottle.IdleWallFrames;
            long left = CctvRenderScheduler.GetRenderCount(CctvRenderClient.LeftCompositor);
            // A repaint first seen here ran in the previous frame's Pump. It composited the feed
            // HDRP rendered by the end of the frame before that, whose enables the Tick two
            // frames back had already counted (the throttle enables in Update, before this Tick).
            if (left != _idleWallLeftSeen)
            {
                _idleWallLeftSeen = left;
                if (_idleWallCameraTwoTicksBack > _idleWallCameraShown)
                {
                    _idleWallCameraShown = _idleWallCameraTwoTicksBack;
                    _idleWallFresh++;
                }
            }
            _idleWallCameraTwoTicksBack = _idleWallCameraLastTick;
            _idleWallCameraLastTick = camera;

            bool counting = monitorVisible && _cctvModeActive && !MonitorFocus.IsFocused &&
                            SurveillanceBootstrap.Config?.ReconLoggingEnabled?.Value == true;
            if (!counting)
            {
                _idleWallWindowStartedAt = -1f;
                return;
            }

            long right = CctvRenderScheduler.GetRenderCount(CctvRenderClient.RightCompositor);
            if (_idleWallWindowStartedAt < 0f)
            {
                _idleWallWindowStartedAt = now;
                _idleWallWindowCamera = camera;
                _idleWallWindowLeft = left;
                _idleWallWindowRight = right;
                _idleWallWindowFresh = _idleWallFresh;
                return;
            }
            if (now - _idleWallWindowStartedAt < IdleWallReportSeconds)
                return;

            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] Idle wall {now - _idleWallWindowStartedAt:F1}s: cameraFrames={camera - _idleWallWindowCamera} " +
                $"leftRepaints={left - _idleWallWindowLeft} freshRepaints={_idleWallFresh - _idleWallWindowFresh} " +
                $"rightRepaints={right - _idleWallWindowRight} idleHz={QuadCameraAssignment.ResolveUnmannedIdleCameraFps():0.##} operator={CCTVMonitorFeedSync.HasOperator}");
            _idleWallWindowStartedAt = now;
            _idleWallWindowCamera = camera;
            _idleWallWindowLeft = left;
            _idleWallWindowRight = right;
            _idleWallWindowFresh = _idleWallFresh;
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
        /// while unfocused it waits until the unfocused floor has passed since that
        /// compositor's own last render.
        /// </summary>
        private static bool ShouldRequestCompositor(bool monitorVisible)
        {
            // Observability is checked BEFORE the dirty flag on purpose. A repaint
            // costs milliseconds when a rig camera draws it, and _compositorDirty is set by the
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
            return CctvRenderQueue.ResolveUnfocusedFloorSeconds(
                false, QuadCameraAssignment.ResolveUnmannedIdleCameraFps());
        }

        private static readonly Plane[] _viewPlanes = new Plane[6];
        private static int _workVisibleFrame = -1;
        private static bool _workVisible;
        // The wall counts as seen this far outside the picture, so a turn towards it finds a live feed.
        private const float ViewMarginMeters = 1.5f;

        private static bool IsMonitorWorkVisible()
        {
            if (MonitorFocus.IsFocused)
                return true;
            if (_workVisibleFrame == Time.frameCount)
                return _workVisible;
            _workVisibleFrame = Time.frameCount;
            return _workVisible = ResolveMonitorWorkVisible();
        }

        private static bool ResolveMonitorWorkVisible()
        {
            // The view the player really looks through, spectating included.
            Camera view = StartOfRound.Instance != null
                ? VanillaMonitorRenderGate.ResolveViewCamera(StartOfRound.Instance)
                : null;
            bool bound = _lowerLeftBinding.IsBound || _lowerRightBinding.IsBound || _lowerRightAuxBinding.IsBound;
            if (view != null && bound)
            {
                GeometryUtility.CalculateFrustumPlanes(view, _viewPlanes);
                Vector3 eye = view.transform.position;
                return IsInView(_lowerLeftBinding.Renderer, eye) ||
                       IsInView(_lowerRightBinding.Renderer, eye) ||
                       IsInView(_lowerRightAuxBinding.Renderer, eye);
            }

            // No view or nothing bound yet. Renderer.isVisible is also true for any other camera or
            // probe, so require the local player to be near or inside the ship first.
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
            if (bound)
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

        private static bool IsInView(Renderer renderer, Vector3 eye)
        {
            if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy)
                return false;
            Bounds bounds = renderer.bounds;
            if (bounds.SqrDistance(eye) > VanillaMonitorRenderGatePolicy.MaxViewDistanceSqr)
                return false;
            bounds.Expand(ViewMarginMeters * 2f);
            return GeometryUtility.TestPlanesAABB(_viewPlanes, bounds);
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
