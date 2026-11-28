using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Drives CCTV operator player animations through the Interactions API
    /// operator session (CCTVOperatorInteractionsBridge). When that session
    /// cannot start, the operator has no seated animation for that entry.
    ///
    /// The local player's session is fed by CCTVStationEvents; remote players'
    /// sessions are created by CCTVOperatorAnimSync from network messages so
    /// every client sees the operator lean in and work the console.
    /// </summary>
    internal static class Y4NGZPlayerAnimationBridge
    {
        internal const string SeatedBool = "Y4NGZ_CCTV_Seated";
        internal const string CameraControlBool = "Y4NGZ_CCTV_CameraControl";
        internal const string RadarLookBool = "Y4NGZ_CCTV_RadarLook";
        internal const string JoystickXFloat = "Y4NGZ_CCTV_JoystickX";
        internal const string JoystickYFloat = "Y4NGZ_CCTV_JoystickY";
        internal const string ActiveSlotInt = "Y4NGZ_CCTV_ActiveSlot";
        internal const string ActionButtonInt = "Y4NGZ_CCTV_ActionButton";
        internal const string EnterTrigger = "Y4NGZ_CCTV_Enter";
        internal const string JoystickGrabTrigger = "Y4NGZ_CCTV_JoystickGrab";
        internal const string JoystickReleaseTrigger = "Y4NGZ_CCTV_JoystickRelease";
        internal const string ButtonPressTrigger = "Y4NGZ_CCTV_ButtonPress";

        private static bool _initialized;
        private static OperatorAnimSession _localSession;

        // The operator-presentation family below is calibration, not
        // preference. Re-tuning means editing these constants.
        internal static bool UseLiveArmsForLocalOperator => true;

        internal static bool IsLocalInteractionsApiSessionActive =>
            _localSession != null && _localSession.UsesInteractionsApi &&
            (_localSession.IsActive || _localSession.IsWindingDown);

        // True only while _localSession holds a session that never started or
        // has completed; OnChairEntered or Tick drops such a session.
        internal static bool ShouldUseLegacyFirstPersonArmsPresentation =>
            _localSession != null && !_localSession.UsesInteractionsApi;

        // A live session that is not driving a dedicated viewmodel is
        // rendering the world body, so its first-person arms belong on screen;
        // otherwise `thisPlayerModelArms` stays in MonitorFocus's
        // hidden-obstructor set and the enter intro is armless.
        internal static bool ShouldShowAuthoredFirstPersonArms =>
            _localSession == null || !_localSession.UsesDedicatedLocalViewmodel;

        internal static bool UseManualFirstPersonArmIk => true;

        internal static bool UseFirstPersonShoulderAnchor => true;

        internal static bool UseApiOperatorRootAtFloorLevel => true;

        // The Api arm values below are calibration, not preference: re-tuning
        // means editing these constants; no runtime dial exists for them.
        internal static bool UseApiStationShoulderAnchor => true;

        internal static bool UseApiCameraRelativeIntroAnchor => true;

        internal static bool ApiKeepCameraAnchorDuringControl => true;

        internal static bool UseApiExitRetractToRest => true;

        internal static float ApiExitRetractSeconds => 0.30f;

        internal static bool UseApiShoulderCapPlugs => true;

        internal static float ApiShoulderCapPlugDiameter => 0.16f;

        internal static float ApiShoulderCapPlugThickness => 0.10f;

        internal static bool UseApiLeftTargetFromAuthoredTable => true;

        internal static bool UseApiElbowPoleHints => true;

        internal static Vector3 ApiLeftElbowPoleStation =>
            new Vector3(-0.10f, 0.90f, 1.05f);

        internal static Vector3 ApiRightElbowPoleStation =>
            new Vector3(0.05f, 0.72f, -0.13f);

        internal static bool PinRightHandRestToStationDuringApiSession => true;

        internal static bool ShoulderAnchorIgnoresCameraPitch => true;

        internal static bool HideRightFirstPersonArmDuringEnterAndExit => true;

        // Off: scaling the local third-person head bone does not hide the
        // visible helmet. No code reads this switch.
        internal static bool HideLocalPlayerHeadDuringApiSession => false;

        internal static Vector3 FirstPersonRightHandRestOffset =>
            new Vector3(0.24f, -0.70f, 0.05f);

        internal static Vector3 FirstPersonRightHandRestEuler => Vector3.zero;

        internal static Vector3 FirstPersonLeftHandRestOffset =>
            new Vector3(-0.24f, -0.70f, 0.05f);

        internal static Vector3 FirstPersonLeftHandRestEuler => Vector3.zero;

        internal static bool IsLocalSessionActive(PlayerControllerB player)
        {
            // Wind-down counts: the custom controller is still applied while the
            // exit lean plays, so vanilla animation sync must stay suppressed.
            return _localSession != null &&
                   (_localSession.IsActive || _localSession.IsWindingDown) &&
                   _localSession.Player == player;
        }

        // Read-only session flags for MonitorFocus.ResolveLocalArmsPhase.
        internal static bool IsLocalOperatorSessionActive =>
            _localSession != null && _localSession.IsActive;

        internal static bool IsLocalOperatorSessionWindingDown =>
            _localSession != null && _localSession.IsWindingDown;

        internal static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;

            CCTVOperatorInteractionsBridge.Initialize();

            CCTVStationEvents.ChairEntered += OnChairEntered;
            CCTVStationEvents.ChairExited += OnChairExited;
            CCTVStationEvents.CameraSelected += OnCameraSelected;
            CCTVStationEvents.CameraControlChanged += OnCameraControlChanged;
            CCTVStationEvents.JoystickMoved += OnJoystickMoved;
            CCTVStationEvents.ActionButtonPressed += OnActionButtonPressed;
            CCTVStationEvents.RadarViewChanged += OnRadarViewChanged;
            // HDRP never invokes Camera.onPreCull; the SRP begin-camera event
            // is the one that actually fires in game. Both stay registered so
            // the render-time hand preparation runs in either pipeline.
            Camera.onPreCull += OnCameraPreCull;
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
            CCTVOperatorAnimSync.Initialize();
        }

        internal static void CaptureInteractionBeginPresentation(PlayerControllerB player)
        {
            OperatorAnimSession.CaptureInteractionBeginPresentation(player);
        }

        internal static void AbortInteractionBeginPresentation(
            PlayerControllerB player,
            string reason)
        {
            OperatorAnimSession.AbortInteractionBeginPresentation(player, reason);
        }

        internal static bool TryMeasureLocalFirstPersonShoulders(
            PlayerControllerB player,
            out Vector3 midpoint,
            out Vector3 line)
        {
            return OperatorAnimSession.TryMeasureLocalFirstPersonShoulders(player, out midpoint, out line);
        }

        internal static void Shutdown()
        {
            if (!_initialized) return;

            CCTVStationEvents.ChairEntered -= OnChairEntered;
            CCTVStationEvents.ChairExited -= OnChairExited;
            CCTVStationEvents.CameraSelected -= OnCameraSelected;
            CCTVStationEvents.CameraControlChanged -= OnCameraControlChanged;
            CCTVStationEvents.JoystickMoved -= OnJoystickMoved;
            CCTVStationEvents.ActionButtonPressed -= OnActionButtonPressed;
            CCTVStationEvents.RadarViewChanged -= OnRadarViewChanged;
            Camera.onPreCull -= OnCameraPreCull;
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;

            OperatorAnimSession.AbortInteractionBeginPresentation(null, "shutdown");
            _localSession?.EndImmediate("shutdown");
            _localSession = null;
            CCTVOperatorAnimSync.Shutdown();
            CCTVOperatorInteractionsBridge.Shutdown();
            _initialized = false;
        }

        internal static void Tick()
        {
            CCTVOperatorInteractionsBridge.Tick();

            if (_localSession != null)
            {
                _localSession.Tick();
                if (!_localSession.IsActive && !_localSession.IsWindingDown)
                    _localSession = null;
                else
                    CCTVOperatorAnimSync.TickLocalJoystickSend(_localSession);
            }
            CCTVOperatorAnimSync.Tick();
        }

        internal static void EvaluateLocalEnterAnimationBeforeCamera(float presentationSeconds, bool complete)
            => _localSession?.EvaluateApiEnterAnimatorFromCameraClock(presentationSeconds, complete);

        /// <summary>
        /// Runs after MonitorFocus has applied the gameplay camera pose and moved
        /// the arms-only root into its captured camera-relative viewmodel pose.
        /// World-space hand targets and the rig graph must evaluate after that
        /// root movement or the visible wrist will lag in the old reference frame.
        /// </summary>
        internal static void TickLocalFirstPersonHandsAfterCamera()
        {
            _localSession?.TickFirstPersonHandsAfterCamera();
            long handStepT = System.Diagnostics.Stopwatch.GetTimestamp();
            CCTVOperatorAnimSync.TickRemoteHandsAfterCamera();
            OperatorAnimSession.RecordHandsAfterCameraStep("HandsAfterCamera.Remote", handStepT);
        }

        private static void OnCameraPreCull(Camera camera)
        {
            _localSession?.PrepareFirstPersonHandsForRender(camera);
        }

        private static void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            _localSession?.PrepareFirstPersonHandsForRender(camera);
        }

        internal static bool IsBlueRightHandAction(int actionButton)
        {
            return actionButton == 1 || actionButton == 4;
        }

        internal static bool IsGreenRightHandAction(int actionButton)
        {
            return actionButton == 0 || actionButton == 2;
        }

        private static void OnChairEntered(PlayerControllerB player)
        {
            if (player == null)
                return;

            long chairT0 = CctvChairEventTimer.Start();
            // The session-begin stamps feed only the timing-gated line below.
            bool chairPerfTiming = SurveillanceBootstrap.PerformanceTimingEnabled;
            long perfT0 = chairPerfTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;

            long chairT = CctvChairEventTimer.Start();
            _localSession?.EndImmediate("replaced");
            _localSession = new OperatorAnimSession(player, isLocal: true);
            bool began = _localSession.Begin();
            CctvChairEventTimer.Stop("Anim.OnChairEntered.session-begin", chairT);
            if (chairPerfTiming)
            {
                long perfT1 = System.Diagnostics.Stopwatch.GetTimestamp();
                double ticksToMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][EnterPerf] chair-entered: " +
                    $"session-begin={(perfT1 - perfT0) * ticksToMs:F1}ms began={began}.");
            }
            if (!began)
            {
                OperatorAnimSession.AbortInteractionBeginPresentation(
                    player,
                    "session-begin-failed");
                _localSession = null;
                CctvChairEventTimer.Stop("Anim.OnChairEntered", chairT0);
                return;
            }

            chairT = CctvChairEventTimer.Start();
            MonitorFocus.RefreshLocalOperatorFirstPersonVisibility();
            CctvChairEventTimer.Stop("Anim.OnChairEntered.visibility-refresh", chairT);
            chairT = CctvChairEventTimer.Start();
            CCTVOperatorAnimSync.SendEnter(player, MonitorFocus.ActiveSlot);
            CctvChairEventTimer.Stop("Anim.OnChairEntered.send-enter", chairT);
            CctvChairEventTimer.Stop("Anim.OnChairEntered", chairT0);
        }

        private static void OnChairExited(PlayerControllerB player)
        {
            if (_localSession == null)
                return;
            if (player != null && _localSession.Player != null && _localSession.Player != player)
                return;
            // ChairExited fires at the camera handback, after EndPhysicalFocusView
            // restored the root, camera and inSpecialInteractAnimation and IsFocused went
            // false. End the local session here so vanilla owns the first-person arms in this
            // same frame; waiting for the Interactions exit clip would keep them pinned to the seat
            // while the view had already stood up. The stand-up path (winding down) already
            // sent the peer exit; a forced exit has not.
            // Capture before EndImmediate: it nulls Player.
            PlayerControllerB sessionPlayer = _localSession.Player;
            if (!_localSession.IsWindingDown)
                CCTVOperatorAnimSync.SendExit(sessionPlayer);
            _localSession.EndImmediate("chair-exited");
        }

        private static void OnCameraSelected(int slot)
        {
            if (_localSession == null || !_localSession.IsActive) return;
            _localSession.SelectCamera(slot);
            CCTVOperatorAnimSync.SendSelectCamera(_localSession.Player, slot);
        }

        private static void OnCameraControlChanged(bool controllingCamera)
        {
            if (_localSession == null || !_localSession.IsActive) return;
            _localSession.SetCameraControl(controllingCamera);
            CCTVOperatorAnimSync.SendCameraControl(_localSession.Player, controllingCamera);
        }

        private static void OnJoystickMoved(Vector2 appliedDeltaDeg)
        {
            if (_localSession == null || !_localSession.IsActive) return;
            _localSession.OnJoystickMoved(appliedDeltaDeg);
        }

        private static void OnActionButtonPressed(string actionId)
        {
            if (_localSession == null || !_localSession.IsActive) return;
            if (ShouldSuppressCameraUnsafeRightHandAction(actionId))
                return;

            int buttonId = ResolveActionButtonId(actionId);
            PlayerControllerB sessionPlayer = _localSession.Player;
            _localSession.PressButton(buttonId, isStandUp: buttonId == 3);
            if (buttonId == 3)
                CCTVOperatorAnimSync.SendExit(sessionPlayer);
            else
                CCTVOperatorAnimSync.SendButtonPress(sessionPlayer, buttonId);
        }

        private static void OnRadarViewChanged(bool lookingAtRadar)
        {
            if (_localSession == null || !_localSession.IsActive) return;
            _localSession.SetRadarLook(lookingAtRadar);
            CCTVOperatorAnimSync.SendRadarLook(_localSession.Player, lookingAtRadar);
        }

        private static bool ShouldSuppressCameraUnsafeRightHandAction(string actionId)
        {
            return actionId != "device-command-open" && actionId != "object-action-accepted" && actionId != "stand-up";
        }

        internal static int ResolveActionButtonId(string actionId)
        {
            if (string.Equals(actionId, "camera-select", StringComparison.OrdinalIgnoreCase))
                return 1;
            if (string.Equals(actionId, "monitor-mode-toggle", StringComparison.OrdinalIgnoreCase))
                return 2;
            if (string.Equals(actionId, "stand-up", StringComparison.OrdinalIgnoreCase))
                return 3;
            if (string.Equals(actionId, "camera-page", StringComparison.OrdinalIgnoreCase))
                return 4;

            return 0;
        }

        /// <summary>
        /// World-space point the enter press should land on: the live access
        /// button cap's top surface (bezel red button as legacy fallback).
        /// Shared by the entry button contact and enter camera choreography.
        /// </summary>
        internal static Vector3? ResolveAccessButtonPressPoint()
        {
            return TryResolveAccessButtonPressSurface(out Vector3 point, out _) ? point : (Vector3?)null;
        }

        /// <summary>
        /// Live lever/throttle grip point resolved from the visible handle or
        /// knob bounds when possible. The station-owned target is parented to
        /// the animated lever pivot, so the planted hand follows lever tilt.
        /// </summary>
        internal static Vector3? ResolveLeverGripPoint()
        {
            return CCTVOperatorStation.TryResolveLeverGripPoint(
                out Vector3 point,
                out _)
                    ? point
                    : (Vector3?)null;
        }

        internal static bool TryResolveAccessButtonPressSurface(out Vector3 point, out Vector3 normal)
        {
            if (CCTVAccessButton.TryGetPressSurface(out point, out normal))
                return true;

            Transform button = CCTVVanillaMonitorButtons.RedButtonTransform;
            if (button == null)
            {
                point = Vector3.zero;
                normal = Vector3.up;
                return false;
            }

            Renderer renderer = button.GetComponentInChildren<Renderer>();
            Bounds bounds = renderer != null ? renderer.bounds : new Bounds(button.position, Vector3.zero);
            point = bounds.center;
            normal = Vector3.up;

            Camera camera = GameNetworkManager.Instance != null &&
                            GameNetworkManager.Instance.localPlayerController != null
                ? GameNetworkManager.Instance.localPlayerController.gameplayCamera
                : null;
            if (camera != null)
            {
                Vector3 toCamera = camera.transform.position - point;
                if (toCamera.sqrMagnitude > 0.0001f)
                    normal = toCamera.normalized;
            }

            Vector3 extents = bounds.extents;
            float projectedExtent =
                Mathf.Abs(normal.x) * extents.x +
                Mathf.Abs(normal.y) * extents.y +
                Mathf.Abs(normal.z) * extents.z;
            point += normal * Mathf.Max(projectedExtent, 0.015f);
            return true;
        }
    }
}
