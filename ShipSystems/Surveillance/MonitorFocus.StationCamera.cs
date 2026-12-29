using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using DunGen;
using GameNetcodeStuff;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Core.Compat;
using LethalCompanyInputUtils.Api;
using LethalCompanyInputUtils.BindingPathEnums;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Networking;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class MonitorFocus
    {
        private static void BeginStationPlayerPoseTracking(PlayerControllerB player)
        {
            if (_stationPlayerPoseLockActive)
                RestoreStationPlayerPoseTracking("station-reentry");

            if (player == null)
                return;

            Transform pose = CCTVOperatorStation.OperatorPoseAnchor;
            if (pose == null)
            {
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Station player pose lock skipped: CCTVStationOperatorPoseAnchor is missing.");
                return;
            }

            try
            {
                bool useSettleStartSnapshot = _stationPoseSettleTransferToFocus &&
                    _stationPoseSettleSnapshot.Valid &&
                    ReferenceEquals(_stationPoseSettleSnapshot.Player, player);
                StationPlayerPoseSnapshot snapshot = useSettleStartSnapshot
                    ? _stationPoseSettleSnapshot
                    : CaptureStationPlayerPoseSnapshot(player);
                if (!snapshot.Valid)
                    throw new InvalidOperationException("station pose snapshot unavailable");

                bool floorRootRequested = Y4NGZPlayerAnimationBridge.UseApiOperatorRootAtFloorLevel;
                Transform floorAnchor = CCTVOperatorStation.PlayerRootAnchor;
                bool useFloorRoot = floorRootRequested && floorAnchor != null &&
                    !ReferenceEquals(floorAnchor, pose);
                if (floorRootRequested && !useFloorRoot)
                {
                    SurveillanceBootstrap.Log?.LogWarning(
                        "[LethalCCTV][ApiPose] floor root requested but a distinct " +
                        "CCTVStationPlayerRootAnchor is unavailable; using OperatorPoseAnchor.");
                }

                float groundedWorldY = useSettleStartSnapshot
                    ? _stationPoseSettleTargetPosition.y
                    : snapshot.Position.y;
                Vector3 targetPosition = useFloorRoot
                    ? new Vector3(floorAnchor.position.x, groundedWorldY, floorAnchor.position.z)
                    : pose.position;
                Quaternion targetRotation = useFloorRoot
                    ? Quaternion.Euler(0f, pose.eulerAngles.y, 0f)
                    : pose.rotation;
                // The pre-snap root read only feeds the timing-gated [ApiPose] root-snap line.
                bool poseTimingEnabled = SurveillanceBootstrap.PerformanceTimingEnabled;
                Vector3 preRootWorldPosition = poseTimingEnabled ? player.transform.position : default;

                _stationPlayerPosePlayer = player;
                _stationPlayerPoseTargetPosition = targetPosition;
                _stationPlayerPoseTargetRotation = targetRotation;
                _stationPlayerPoseTargetAnchorKind = useFloorRoot
                    ? "player-root-grounded-y+operator-pose-yaw"
                    : "operator-pose";
                _stationPlayerPoseUsesApiFloorRoot = useFloorRoot;
                _stationPlayerPoseFloorDeltaWorldY = 0f;
                _stationPlayerPoseNextRootTelemetryAt = float.PositiveInfinity;
                _stationPlayerPoseSavedPosition = snapshot.Position;
                _stationPlayerPoseSavedRotation = snapshot.Rotation;
                _stationPlayerPoseHandbackRotation = FlattenToYaw(snapshot.Rotation);
                _stationPlayerPoseHandbackCameraPitch = 0f;
                _stationPlayerPoseSavedServerPosition = snapshot.ServerPosition;
                _stationPlayerPoseSavedSnapToServerPosition = snapshot.SnapToServerPosition;
                _stationPlayerPoseSavedDisableSyncInAnimation = snapshot.DisableSyncInAnimation;
                _stationPlayerPoseSavedFreeRotationInInteractAnimation = snapshot.FreeRotationInInteractAnimation;
                _stationPlayerPoseSavedInSpecialInteractAnimation = snapshot.InSpecialInteractAnimation;
                _stationPlayerPoseSavedEnteringSpecialAnimation = snapshot.EnteringSpecialAnimation;
                _stationPlayerPoseHadController = snapshot.HadController;
                _stationPlayerPoseSavedControllerDetectCollisions = snapshot.ControllerDetectCollisions;
                _stationPlayerPoseSavedControllerEnabled = snapshot.ControllerEnabled;
                _stationPlayerPoseSavedWasCrouching = snapshot.WasCrouching;
                _stationPlayerCameraBaselineCaptured = snapshot.CameraBaselineCaptured;
                _stationPlayerCameraPlayerLocalPosition = snapshot.CameraPlayerLocalPosition;
                ArmStationPlayerCameraStabilizer(player);
                _stationPlayerPoseLockActive = true;

                ApplyStationPlayerPoseLock();

                if (_stationPlayerPoseLockActive)
                {
                    Vector3 postRootWorldPosition = player.transform.position;
                    _stationPlayerPoseFloorDeltaWorldY = useFloorRoot
                        ? pose.position.y - postRootWorldPosition.y
                        : 0f;
                    if (poseTimingEnabled)
                    {
                        SurveillanceBootstrap.Log?.LogInfo(
                            "[LethalCCTV][ApiPose] root-snap " +
                            $"anchor={_stationPlayerPoseTargetAnchorKind} " +
                            $"preRootWorld={FormatDebugVector(preRootWorldPosition)} " +
                            $"postRootWorld={FormatDebugVector(postRootWorldPosition)} " +
                            $"delta={FormatDebugVector(postRootWorldPosition - preRootWorldPosition)} " +
                            $"poseAnchorWorldY={pose.position.y:F3} " +
                            $"floorDeltaWorldY={_stationPlayerPoseFloorDeltaWorldY:F3} " +
                            $"targetYaw={targetRotation.eulerAngles.y:F1}.");
                    }
                    _stationPlayerPoseNextRootTelemetryAt =
                        Time.unscaledTime + API_ROOT_WORLD_TELEMETRY_INTERVAL_SECONDS;
                }

                if (!_stationPoseTrackingLogged)
                {
                    _stationPoseTrackingLogged = true;
                    SurveillanceBootstrap.Log?.LogInfo(
                        "[LethalCCTV] Station player pose lock active: " +
                        $"targetAnchor={_stationPlayerPoseTargetAnchorKind}, " +
                        $"targetWorld={FormatDebugVector(_stationPlayerPoseTargetPosition)}, " +
                        $"operatorPose={FormatDebugVector(pose.position)}, " +
                        $"savedWorld={FormatDebugVector(_stationPlayerPoseSavedPosition)}, " +
                        $"cameraPlayerLocal={(_stationPlayerCameraBaselineCaptured ? FormatDebugVector(_stationPlayerCameraPlayerLocalPosition) : "<missing>")}.");
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Station player pose lock failed to start: {ex.Message}");
                RestoreStationPlayerPoseTracking("begin-failed");
            }
        }

        private static void EndStationPlayerPoseTracking()
        {
            RestoreStationPlayerPoseTracking("end");
        }

        private static bool UseVanillaStationCamera => StationOverlayBridge.IsAvailable;

        private static void ArmStationPlayerCameraStabilizer(PlayerControllerB player)
        {
            if (UseVanillaStationCamera)
                return;
            StopStationCameraPositionStabilizer();
            Transform cameraContainer = ResolveCameraContainerTransform(player);
            if (!_stationPlayerCameraBaselineCaptured || player == null || cameraContainer == null)
                return;

            try
            {
                GameObject containerObject = cameraContainer.gameObject;
                // Destroy() is deferred until end-of-frame; never reuse a stopped/pending-destroy component.
                CCTVLocalCameraPositionStabilizer existing =
                    containerObject.GetComponent<CCTVLocalCameraPositionStabilizer>();
                _stationPlayerCameraPositionStabilizer = existing != null && !existing.IsStopped
                    ? existing
                    : containerObject.AddComponent<CCTVLocalCameraPositionStabilizer>();
                _stationPlayerCameraPositionStabilizer.Initialize(
                    player,
                    player.transform,
                    cameraContainer,
                    _stationPlayerCameraPlayerLocalPosition);
            }
            catch (Exception ex)
            {
                _stationPlayerCameraPositionStabilizer = null;
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] Station camera baseline guard failed to arm: {ex.Message}");
            }
        }

        private static void StopStationCameraPositionStabilizer()
        {
            CCTVLocalCameraPositionStabilizer stabilizer = _stationPlayerCameraPositionStabilizer;
            _stationPlayerCameraPositionStabilizer = null;
            if (stabilizer != null)
            {
                try
                {
                    stabilizer.StopNow();
                }
                catch (Exception ex)
                {
                    SurveillanceBootstrap.Log?.LogWarning(
                        $"[LethalCCTV] Station camera baseline guard stop failed: {ex.Message}");
                }
            }
        }

        private const float UNEXPECTED_DISPLACEMENT_MAX_DISTANCE_M = 4.0f;

        internal static bool HasUnexpectedPlayerDisplacement(PlayerControllerB player)
        {
            if (player == null)
                return false;

            Vector3 anchorPos;
            if (_stationPlayerPoseLockActive)
            {
                anchorPos = _stationPlayerPoseTargetPosition;
            }
            else if (CCTVOperatorStation.PlayerRootAnchor != null)
            {
                anchorPos = CCTVOperatorStation.PlayerRootAnchor.position;
            }
            else
            {
                return false;
            }

            Vector3 delta = player.transform.position - anchorPos;
            return delta.sqrMagnitude > UNEXPECTED_DISPLACEMENT_MAX_DISTANCE_M * UNEXPECTED_DISPLACEMENT_MAX_DISTANCE_M;
        }

        private static void ApplyStationPlayerPoseLock()
        {
            if (!_stationPlayerPoseLockActive)
                return;

            PlayerControllerB player = _stationPlayerPosePlayer;
            if (player == null)
                return;

            if (player.isPlayerDead
                || !player.isPlayerControlled
                || player.inAnimationWithEnemy != null
                || player.teleportedLastFrame
                || player.isInsideFactory
                || !player.isInHangarShipRoom)
            {
                string abortReason = player.isPlayerDead ? "player-death"
                    : player.inAnimationWithEnemy != null ? "enemy-grab"
                    : player.teleportedLastFrame ? "player-teleported"
                    : player.isInsideFactory ? "entered-factory"
                    : !player.isInHangarShipRoom ? "left-ship-room"
                    : "player-not-controlled";
                ForceExit(abortReason);
                return;
            }

            try
            {
                if (!UseVanillaStationCamera)
                {
                    player.transform.SetPositionAndRotation(
                        _stationPlayerPoseTargetPosition,
                        _stationPlayerPoseTargetRotation);
                }
                player.serverPlayerPosition = player.transform.localPosition;
                player.snapToServerPosition = false;
                player.disableSyncInAnimation = true;
                player.freeRotationInInteractAnimation = !UseVanillaStationCamera;
                player.inSpecialInteractAnimation = true;
                player.enteringSpecialAnimation = false;
                if (player.isCrouching)
                    player.Crouch(false);
                player.ResetFallGravity();

                if (Time.unscaledTime >= _stationPlayerPoseNextRootTelemetryAt)
                {
                    _stationPlayerPoseNextRootTelemetryAt =
                        Time.unscaledTime + API_ROOT_WORLD_TELEMETRY_INTERVAL_SECONDS;
                    if (SurveillanceBootstrap.PerformanceTimingEnabled)
                    {
                        SurveillanceBootstrap.Log?.LogInfo(
                            "[LethalCCTV][ApiPose] root-world " +
                            $"anchor={_stationPlayerPoseTargetAnchorKind} " +
                            $"world={FormatDebugVector(player.transform.position)} " +
                            $"target={FormatDebugVector(_stationPlayerPoseTargetPosition)} " +
                            $"residual={Vector3.Distance(player.transform.position, _stationPlayerPoseTargetPosition):F4}m.");
                    }
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Station player pose lock failed while focused: {ex.Message}");
                RestoreStationPlayerPoseTracking("lock-failed");
            }
        }

        private static void RestoreStationPlayerPoseTracking(string reason)
        {
            PlayerControllerB player = _stationPlayerPosePlayer;
            if (_stationPlayerPoseLockActive && player != null)
            {
                try
                {
                    if (_stationPlayerPoseHadController && player.thisController != null)
                    {
                        player.thisController.detectCollisions = _stationPlayerPoseSavedControllerDetectCollisions;
                        player.thisController.enabled = _stationPlayerPoseSavedControllerEnabled;
                    }

                    bool enemyGrab = player.inAnimationWithEnemy != null;
                    bool skipPositionRestore = player.isPlayerDead
                        || enemyGrab
                        || player.teleportedLastFrame
                        || player.isInsideFactory
                        || !player.isInHangarShipRoom;

                    if (!UseVanillaStationCamera && !skipPositionRestore)
                    {
                        player.transform.SetPositionAndRotation(
                            _stationPlayerPoseSavedPosition,
                            _stationPlayerPoseHandbackRotation);
                    }
                    if (!skipPositionRestore)
                        player.serverPlayerPosition = _stationPlayerPoseSavedServerPosition;
                    else
                        player.serverPlayerPosition = player.transform.localPosition;
                    player.snapToServerPosition = _stationPlayerPoseSavedSnapToServerPosition;
                    player.disableSyncInAnimation = _stationPlayerPoseSavedDisableSyncInAnimation;
                    player.freeRotationInInteractAnimation = _stationPlayerPoseSavedFreeRotationInInteractAnimation;
                    if (!enemyGrab)
                    {
                        player.inSpecialInteractAnimation = _stationPlayerPoseSavedInSpecialInteractAnimation;
                        player.enteringSpecialAnimation = _stationPlayerPoseSavedEnteringSpecialAnimation;
                        if (player.isCrouching != _stationPlayerPoseSavedWasCrouching)
                            player.Crouch(_stationPlayerPoseSavedWasCrouching);
                        if (!_stationPlayerPoseSavedInSpecialInteractAnimation)
                            player.UpdateSpecialAnimationValue(false, 0);
                    }
                    player.ResetFallGravity();
                    Transform cameraContainer = ResolveCameraContainerTransform(player);
                    if (_stationPlayerCameraBaselineCaptured && cameraContainer != null && !skipPositionRestore)
                    {
                        Vector3 targetWorld = player.transform.TransformPoint(_stationPlayerCameraPlayerLocalPosition);
                        cameraContainer.position += CctvCameraStabilizerMath.ComputeContainerWorldDelta(
                            cameraContainer.position,
                            targetWorld);
                    }
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV] Station player pose restored ({reason}) " +
                        $"world={FormatDebugVector(player.transform.position)} " +
                        $"bodyYaw={player.transform.eulerAngles.y:F1}.");
                }
                catch (Exception ex)
                {
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Station player pose restore failed ({reason}): {ex.Message}");
                }
            }

            CCTVLocalCameraPositionStabilizer cameraStabilizer =
                _stationPlayerCameraPositionStabilizer;
            if (cameraStabilizer != null)
            {
                try
                {
                    cameraStabilizer.ApplyNow();
                    if (Y4NGZPlayerAnimationBridge.IsLocalInteractionsApiSessionActive)
                    {
                        cameraStabilizer.HoldWhileSessionActive();
                        SurveillanceBootstrap.Log?.LogInfo(
                            "[LethalCCTV] Station camera baseline guard holding camera container until Interactions API restore completes.");
                    }
                    else
                    {
                        StopStationCameraPositionStabilizer();
                    }
                }
                catch (Exception ex)
                {
                    StopStationCameraPositionStabilizer();
                    SurveillanceBootstrap.Log?.LogWarning(
                        $"[LethalCCTV] Station camera baseline guard release failed ({reason}): {ex.Message}");
                }
            }

            // Release the camera clamp ownership on every exit/abort. The body and
            // pitch hand-back above must not be replaced by the old entry pose.
            if (_stationViewpointChannelOverrideActive && player != null)
            {
                player.minVerticalClamp = _stationViewpointSavedMinVerticalClamp;
                player.maxVerticalClamp = _stationViewpointSavedMaxVerticalClamp;
            }
            _stationViewpointChannelOverrideActive = false;
            _stationPlayerPoseLockActive = false;
            _stationPlayerPosePlayer = null;
            _stationPlayerPoseTargetPosition = Vector3.zero;
            _stationPlayerPoseTargetRotation = Quaternion.identity;
            _stationPlayerPoseTargetAnchorKind = null;
            _stationPlayerPoseUsesApiFloorRoot = false;
            _stationPlayerPoseFloorDeltaWorldY = 0f;
            _stationPlayerPoseNextRootTelemetryAt = 0f;
            _stationPlayerPoseSavedPosition = Vector3.zero;
            _stationPlayerPoseSavedRotation = Quaternion.identity;
            _stationPlayerPoseHandbackRotation = Quaternion.identity;
            _stationPlayerPoseHandbackCameraPitch = 0f;
            _stationPlayerPoseSavedServerPosition = Vector3.zero;
            _stationPlayerPoseSavedSnapToServerPosition = false;
            _stationPlayerPoseSavedDisableSyncInAnimation = false;
            _stationPlayerPoseSavedFreeRotationInInteractAnimation = false;
            _stationPlayerPoseSavedInSpecialInteractAnimation = false;
            _stationPlayerPoseSavedEnteringSpecialAnimation = false;
            _stationPlayerPoseHadController = false;
            _stationPlayerPoseSavedControllerDetectCollisions = false;
            _stationPlayerPoseSavedControllerEnabled = false;
            _stationPlayerPoseSavedWasCrouching = false;
            _stationPlayerCameraBaselineCaptured = false;
            _stationPlayerCameraPlayerLocalPosition = Vector3.zero;
            _stationPoseTrackingLogged = false;
        }

        private static void BeginPhysicalFocusView(PlayerControllerB player)
        {
            if (player == null || player.gameplayCamera == null)
            {
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Physical focus view: gameplay camera unavailable; staying in normal player camera pose.");
                return;
            }

            Camera camera = player.gameplayCamera;
            _physicalFocusCamera = camera;
            _physicalFocusCameraTransform = camera.transform;
            bool usePreSnapEntryLook = _stationPoseSettleTransferToFocus &&
                _stationPoseSettleEntryCameraPoseCaptured &&
                ReferenceEquals(_stationPoseSettlePlayer, player);
            Vector3 currentFocusWorldPosition = _physicalFocusCameraTransform.position;
            Vector3 enterStartPosition = usePreSnapEntryLook
                ? _stationPoseSettleEntryCameraWorldPosition
                : currentFocusWorldPosition;
            Quaternion enterStartRotation = usePreSnapEntryLook
                ? _stationPoseSettleEntryCameraWorldRotation
                : _physicalFocusCameraTransform.rotation;
            _priorFocusCameraLocalPosition = _physicalFocusCameraTransform.localPosition;
            _priorFocusCameraLocalRotation = _physicalFocusCameraTransform.localRotation;
            // Exit/handback continues to use the established post-snap player eye.
            // Only the enter path and its first physical render start at the
            // interaction-begin pose captured before the root snap.
            _priorFocusCameraWorldPosition = currentFocusWorldPosition;
            _priorFocusCameraWorldRotation = enterStartRotation;
            _priorFocusCameraFov = camera.fieldOfView;
            _physicalFocusViewActive = true;
            _sessionFocusPoseValid = false;
            // A reassert scheduled by the previous session's API restore must
            // not fire into this session's intro camera: the tick runs whether
            // or not focus is active, and it would re-zero the camera's local
            // yaw and rotate the root mid-flourish.
            _exitCameraInvariantPlayer = null;
            _exitCameraInvariantScheduledFrame = -1;

            if (UseVanillaStationCamera)
            {
                // Keep helmet visor and first-person arms completely vanilla; suppress head cosmetics
                // and LethalPhones immediately so FirstPersonView stands down on frame 0 with zero flash.
                SuppressLocalPlayerObstructors(player, "focus-view-begin");
                StartFocusViewAnimation(
                    enterStartPosition,
                    enterStartRotation,
                    camera.fieldOfView,
                    enterStartPosition,
                    enterStartRotation,
                    camera.fieldOfView,
                    STATION_FOCUS_ENTER_TOTAL_SECONDS,
                    exiting: false,
                    delaySeconds: 0f);
                return;
            }

            CaptureFirstPersonArmsCameraPose(player);
            EntryPerfMark("BPFV.capture-arms-pose");
            if (!HasActiveLocalPlayerObstructors())
            {
                _localObstructorCallLogs.Clear();
                // Non-settle entry (settle already reset it on its own path).
                _visorSnapProbeLogsRemaining = VISOR_SNAP_PROBE_LOG_BUDGET;
            }
            SuppressLocalPlayerObstructors(player, "focus-view-begin");
            EntryPerfMark("BPFV.suppress-obstructors");
            ArmLocalFirstPersonArmsPresentation(player);
            EntryPerfMark("BPFV.arm-first-person-arms");

            Transform anchor = CCTVOperatorStation.FocusViewAnchor;
            if (anchor != null)
            {
                ResolveStationFocusCameraPose(
                    anchor,
                    out Vector3 stationFocusPosition,
                    out Quaternion stationFocusRotation);
                EntryPerfMark("BPFV.resolve-station-pose");
                // The authored focus placement is the camera authority.
                // Lever reach is solved by the hidden first-person shoulder
                // anchor, never by moving the player's approved viewpoint.
                StartFocusViewAnimation(
                    enterStartPosition,
                    enterStartRotation,
                    camera.fieldOfView,
                    stationFocusPosition,
                    stationFocusRotation,
                    GetPreservedFocusFov(),
                    STATION_FOCUS_ENTER_TOTAL_SECONDS,
                    exiting: false,
                    delaySeconds: STATION_FOCUS_ENTER_BUTTON_PRESS_DELAY);
                EntryPerfMark("BPFV.start-focus-view-animation");
                BuildStationEnterCameraPath(
                    player,
                    enterStartPosition,
                    enterStartRotation,
                    stationFocusPosition,
                    stationFocusRotation);
                EntryPerfMark("BPFV.build-enter-camera-path");
                _introCameraRenderedFramesLogged = 0;
                _introCameraLastRenderedFrame = -1;
                LogIntroCameraPose(
                    "enter-start-knot",
                    _focusViewAnimationStartPosition,
                    _focusViewAnimationStartRotation);
                ApplyPhysicalFocusView();
                EntryPerfMark("BPFV.apply-physical-focus-view");
                return;
            }
            SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Physical focus view: CCTVFocusViewAnchor missing from terminal prefab; falling back to FOV-only focus.");

            ApplyPhysicalFocusView();
        }

        /// <summary>Travel from the captured eye to the operating eye with one ease.</summary>
        private static void BuildStationEnterCameraPath(
            PlayerControllerB player, Vector3 startPosition, Quaternion startRotation,
            Vector3 focusPosition, Quaternion focusRotation)
        {
            // One continuous eye trajectory. Hand reach belongs to the arm solve,
            // never to an abrupt camera push toward the control surface.
            _focusViewEnterPath = new[]
            {
                new FocusPathKnot { T = 0f, Position = startPosition, Rotation = startRotation },
                new FocusPathKnot { T = 1f, Position = focusPosition, Rotation = focusRotation }
            };
        }

        private static void EvaluateStationEnterCameraPath(float rawT, out Vector3 position, out Quaternion rotation)
        {
            FocusPathKnot from = _focusViewEnterPath[0];
            FocusPathKnot to = _focusViewEnterPath[_focusViewEnterPath.Length - 1];
            // Quintic easing has zero velocity AND acceleration at both seams.
            float eased = CctvIntroTiming.Ease(rawT);
            position = Vector3.Lerp(from.Position, to.Position, eased);
            rotation = BlendLevelStationView(from.Rotation, to.Rotation, eased);
        }

        // Interpolate heading and pitch separately. Slerping banked authoring
        // poses rolled the horizon during entry, then vanilla discarded the roll.
        private static Quaternion BlendLevelStationView(Quaternion from, Quaternion to, float t)
            => Quaternion.Euler(
                Mathf.Lerp(GetSignedCameraPitchDegrees(from), GetSignedCameraPitchDegrees(to), t),
                Mathf.LerpAngle(GetPlanarYaw(from * Vector3.forward), GetPlanarYaw(to * Vector3.forward), t),
                0f);

        private static float GetPreservedFocusFov()
        {
            if (_priorFocusCameraFov > 1f)
                return _priorFocusCameraFov;
            return _physicalFocusCamera != null
                ? Mathf.Clamp(_physicalFocusCamera.fieldOfView, 30f, 90f)
                : 60f;
        }

        private static void ApplyStationFocusRenderBudget(Camera camera)
        {
            if (camera == null || _focusRenderBudgetActive)
                return;

            _focusRenderBudgetCamera = camera;
            _focusRenderBudgetSavedFarClip = camera.farClipPlane;
            camera.farClipPlane = Mathf.Min(camera.farClipPlane, STATION_FOCUS_GAMEPLAY_FAR_CLIP_M);

            _focusRenderBudgetActive = true;
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] Station focus render budget applied: farClip {_focusRenderBudgetSavedFarClip:F1}m -> {camera.farClipPlane:F1}m, scalarOnly=True.");
        }

        private static void RestoreStationFocusRenderBudget()
        {
            if (!_focusRenderBudgetActive)
                return;

            if (_focusRenderBudgetCamera != null)
                _focusRenderBudgetCamera.farClipPlane = _focusRenderBudgetSavedFarClip;

            _focusRenderBudgetActive = false;
            _focusRenderBudgetCamera = null;
            _focusRenderBudgetSavedFarClip = 0f;
        }

        private static void ApplyPhysicalFocusView()
        {
            ApplyPhysicalFocusViewCore();
            // The overlay aligns the visor after animation.
            if (!UseVanillaStationCamera)
                SnapLocalVisorToCameraTarget("focus-view");
        }

        // Vanilla Update and the station tick can level the child in one long frame
        // before the Animator samples the new overlay weight. Use the evaluated
        // container and the bounded focus clock to hand pitch to the clip.
        internal static void ApplyOverlayEntryPitch(PlayerControllerB player, Transform container)
        {
            Transform camera = _physicalFocusCameraTransform;
            if (!_physicalFocusViewActive || !_focusViewAnimating || IsFocusExitInProgress ||
                _focusViewAnimationElapsedSeconds >= CctvIntroTiming.PressContact ||
                player != _stationPlayerPosePlayer || camera == null || camera.parent != container)
                return;

            float start = GetSignedCameraPitchDegrees(_priorFocusCameraWorldRotation);
            float parent = GetSignedCameraPitchDegrees(container.rotation);
            Vector3 local = camera.localEulerAngles;
            float pitch = StationPose.EntryLocalPitch(start, parent, _focusViewAnimationElapsedSeconds);
            if (SurveillanceBootstrap.PerformanceTimingEnabled && Time.frameCount - _enterPerfFrame < 5)
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][EntryPitch] frame={Time.frameCount} dt={Time.deltaTime:F3} " +
                    $"clock={_focusViewAnimationElapsedSeconds:F3} start={start:F2} parent={parent:F2} " +
                    $"cameraUp={player.cameraUp:F2} local={Mathf.DeltaAngle(0f, local.x):F2} target={pitch:F2}");
            player.cameraUp = pitch;
            camera.localEulerAngles = new Vector3(pitch, local.y, local.z);
            SnapLocalVisorToCameraTarget(player, "station-entry");
        }

        private static void ApplyPhysicalFocusViewCore()
        {
            if (!_physicalFocusViewActive) return;
            if (_physicalFocusCamera == null || _physicalFocusCameraTransform == null)
                return;

            if (UseVanillaStationCamera)
            {
                // The post-animation pitch handoff uses this clock. The overlay
                // owns translation, lean and the radar glance.
                if (_focusViewAnimating)
                {
                    float duration = Mathf.Max(0.0001f, _focusViewAnimationDuration);
                    if (Time.frameCount != _focusViewAnimationLastAdvanceFrame)
                    {
                        _focusViewAnimationLastAdvanceFrame = Time.frameCount;
                        _focusViewAnimationElapsedSeconds += Mathf.Min(
                            Mathf.Max(0f, Time.unscaledDeltaTime),
                            FOCUS_ANIMATION_MAX_FRAME_STEP_SECONDS);
                    }
                    float rawT = Mathf.Clamp01(_focusViewAnimationElapsedSeconds / duration);
                    if (rawT >= 1f)
                    {
                        _focusViewAnimating = false;
                        if (_focusViewExitPending)
                            CompleteExitFocusCleanup();
                    }
                    return;
                }

                bool forceFocusAnchor = Time.unscaledTime < _stationFocusAnchorForcedUntil;
                bool radarLookAllowed = !forceFocusAnchor && Time.unscaledTime >= _stationRadarLookSuppressedUntil;
                bool wantRadarLook = radarLookAllowed && !forceFocusAnchor && IsStationRadarLookHeld();
                if (wantRadarLook != _radarLookEventState)
                {
                    _radarLookEventState = wantRadarLook;
                    CCTVStationEvents.RaiseRadarViewChanged(wantRadarLook);
                }
                return;
            }

            if (_focusViewAnimating)
            {
                if (Time.unscaledTime < _focusViewAnimationDelayUntil)
                {
                    _physicalFocusCameraTransform.SetPositionAndRotation(
                        _focusViewAnimationStartPosition,
                        _focusViewAnimationStartRotation);
                    _physicalFocusCamera.fieldOfView = _focusViewAnimationStartFov;
                    ApplyStationViewpointThroughVanillaChannels(_physicalFocusCameraTransform.rotation);
                    LogIntroCameraRenderedFrame(0f, "delay");
                    return;
                }

                float duration = Mathf.Max(0.0001f, _focusViewAnimationDuration);
                if (Time.frameCount != _focusViewAnimationLastAdvanceFrame)
                {
                    _focusViewAnimationLastAdvanceFrame = Time.frameCount;
                    _focusViewAnimationElapsedSeconds += Mathf.Min(
                        Mathf.Max(0f, Time.unscaledDeltaTime),
                        FOCUS_ANIMATION_MAX_FRAME_STEP_SECONDS);
                }
                float rawT = Mathf.Clamp01(_focusViewAnimationElapsedSeconds / duration);
                // Animator.Update also writes camera ancestors. Evaluate it before
                // the final world camera pose, never in the post-camera IK pass.
                if (!_focusViewExitPending && _focusViewEnterPath != null)
                    Y4NGZPlayerAnimationBridge.EvaluateLocalEnterAnimationBeforeCamera(
                        _focusViewAnimationElapsedSeconds, rawT >= 1f);
                float t = SmoothFocusTransition(rawT);
                if (_focusViewEnterPath != null && _focusViewEnterPath.Length >= 2)
                {
                    EvaluateStationEnterCameraPath(rawT, out Vector3 pathPosition, out Quaternion pathRotation);
                    _physicalFocusCameraTransform.SetPositionAndRotation(pathPosition, pathRotation);
                }
                else
                {
                    Quaternion animationRotation = BlendLevelStationView(
                        _focusViewAnimationStartRotation,
                        _focusViewAnimationTargetRotation,
                        t);

                    _physicalFocusCameraTransform.SetPositionAndRotation(
                        Vector3.Lerp(_focusViewAnimationStartPosition, _focusViewAnimationTargetPosition, t),
                        animationRotation);
                }
                _physicalFocusCamera.fieldOfView = Mathf.Clamp(
                    Mathf.Lerp(_focusViewAnimationStartFov, _focusViewAnimationTargetFov, t),
                    1f,
                    179f);
                ApplyStationViewpointThroughVanillaChannels(_physicalFocusCameraTransform.rotation);
                LogIntroCameraRenderedFrame(rawT, "path");

                if (rawT >= 1f)
                {
                    _focusViewAnimating = false;
                    if (_focusViewExitPending)
                    {
                        _exitHandbackAnimationCompletePoseCaptured = true;
                        _exitHandbackAnimationCompletePosition = _physicalFocusCameraTransform.position;
                        _exitHandbackAnimationCompleteRotation = _physicalFocusCameraTransform.rotation;
                        if (_exitSeamDiagnosticArmed && SurveillanceBootstrap.PerformanceTimingEnabled)
                        {
                            SurveillanceBootstrap.Log?.LogInfo(
                                $"[LethalCCTV][ExitSeam] exit anim complete: cam={FormatDebugVector(_physicalFocusCameraTransform.position)} " +
                                $"yaw={GetPlanarYaw(_physicalFocusCameraTransform.forward):F1} " +
                                $"pitch={GetSignedCameraPitchDegrees(_physicalFocusCameraTransform.rotation):F1} " +
                                $"rotationDelta={Quaternion.Angle(_exitSeamReferenceRotation, _physicalFocusCameraTransform.rotation):F3}deg; " +
                                "running cleanup.");
                        }
                        CompleteExitFocusCleanup();
                    }
                    else
                    {
                        _arrivalViewFramingLogPending = true;
                    }
                }
                return;
            }


            ApplyStationPhysicalFocusView();
        }

        private static void ApplyStationPhysicalFocusView()
        {
            // The operator-station anchor owns the standing lean-in pose. Steady-state
            // holds that anchor, with SPACE temporarily glancing toward the radar
            // monitor without turning off automatic camera control.
            CCTVOperatorStation.EnsureFocusAnchorAimed();
            Transform anchor = CCTVOperatorStation.FocusViewAnchor != null
                ? CCTVOperatorStation.FocusViewAnchor
                : QuadMonitor.FocusViewAnchor;
            if (anchor == null)
            {
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Station focus view: CCTVFocusViewAnchor missing from operator station.");
                return;
            }

            ResolveStationFocusCameraPose(
                anchor,
                out Vector3 focusPosition,
                out Quaternion focusRotation);
            float dt = Mathf.Max(Time.unscaledDeltaTime, 1f / 240f);
            CCTVOperatorStation.EnsureRadarAnchorAimed();
            Transform radarAnchor = CCTVOperatorStation.RadarViewAnchor;

            bool forceFocusAnchor = Time.unscaledTime < _stationFocusAnchorForcedUntil;
            bool radarLookAllowed = !forceFocusAnchor && Time.unscaledTime >= _stationRadarLookSuppressedUntil;
            bool spaceHeld = !forceFocusAnchor && IsStationRadarLookHeld();
            bool wantRadarLook = radarLookAllowed && spaceHeld;
            if (_radarLookEventState != wantRadarLook)
            {
                _radarLookEventState = wantRadarLook;
                CCTVStationEvents.RaiseRadarViewChanged(wantRadarLook);
            }

            _stationRadarLookBlend = Mathf.MoveTowards(
                _stationRadarLookBlend,
                wantRadarLook ? 1f : 0f,
                dt / STATION_RADAR_GLANCE_SECONDS);
            float eased = SmoothFocusTransition(_stationRadarLookBlend);

            Quaternion radarTargetRotation = focusRotation * Quaternion.Euler(
                STATION_RADAR_LOOK_PITCH_DEG,
                STATION_RADAR_LOOK_YAW_DEG,
                STATION_RADAR_LOOK_ROLL_DEG);
            if (radarAnchor != null)
            {
                ResolveStationFocusCameraPose(radarAnchor, out _, out radarTargetRotation);
            }
            else
            {
                radarTargetRotation = ClampPresentationCameraPitch(radarTargetRotation);
            }

            // Entry, normal control and radar glance share one pose authority, so blend
            // zero holds the arrival angle instead of releasing to the body yaw/cameraUp.
            Quaternion steadyRotation = BlendLevelStationView(focusRotation, radarTargetRotation, eased);
            _physicalFocusCameraTransform.SetPositionAndRotation(focusPosition, steadyRotation);
            _physicalFocusCamera.fieldOfView = GetPreservedFocusFov();
            ApplyStationViewpointThroughVanillaChannels(steadyRotation);
        }

        // Save/restore for the station viewpoint override of the player's vertical clamps.
        private static bool _stationViewpointChannelOverrideActive;
        private static float _stationViewpointSavedMinVerticalClamp;
        private static float _stationViewpointSavedMaxVerticalClamp;

        /// <summary>
        /// Pushes an authored station viewpoint through the only two rotation
        /// channels the station camera model actually honours: <b>yaw on the player
        /// body root</b> and <b>pitch on the publicized <c>cameraUp</c></b>.
        ///
        /// Writing <c>gameplayCamera.transform.rotation</c> does not work here.
        /// <see cref="ApplyStationPlayerPoseLock"/> holds
        /// <c>inSpecialInteractAnimation = true</c>, which keeps vanilla's
        /// special-animation LateUpdate branch live; that branch rewrites the
        /// camera's local Euler from <c>cameraUp</c> every frame, and it runs after
        /// this plugin's LateUpdate, so a direct write is overwritten every frame.
        /// The position half of the SetPositionAndRotation call does survive — the mod
        /// owns camera position (that is what CCTVLocalCameraPositionStabilizer exists for).
        ///
        /// Roll has no channel in this model — vanilla zeroes the camera's local Z
        /// unconditionally — so an authored roll cannot be presented.
        /// </summary>
        private static void ApplyStationViewpointThroughVanillaChannels(Quaternion worldRotation)
        {
            PlayerControllerB player = _stationPlayerPosePlayer;
            if (!_stationPlayerPoseLockActive || player == null)
                return;

            if (!_stationViewpointChannelOverrideActive)
            {
                _stationViewpointChannelOverrideActive = true;
                _stationViewpointSavedMinVerticalClamp = player.minVerticalClamp;
                _stationViewpointSavedMaxVerticalClamp = player.maxVerticalClamp;
            }

            float yaw = GetPlanarYaw(worldRotation * Vector3.forward);
            float pitch = GetSignedCameraPitchDegrees(worldRotation);
            Vector3 eye = _physicalFocusCameraTransform.position;

            // Body yaw is consumed by ApplyStationPlayerPoseLock, which runs earlier
            // in TickFrame (Tick.cs step order: pose lock, then ApplyPhysicalFocusView),
            // so the target alone would land the turn on the NEXT frame while the
            // cameraUp pitch below lands on THIS one, splitting the glance across two
            // frames. Apply the rotation directly as well so both halves render
            // together; position is untouched, so this cannot fight the pose lock's
            // placement.
            _stationPlayerPoseTargetRotation = Quaternion.Euler(0f, yaw, 0f);
            player.transform.rotation = _stationPlayerPoseTargetRotation;

            // Entry settle pins both clamps to the arrival pitch (clampLooking is on),
            // so cameraUp is dragged straight back unless the window moves with it.
            // Same pin-to-target idiom the settle path uses.
            player.minVerticalClamp = pitch;
            player.maxVerticalClamp = pitch;
            player.cameraUp = pitch;
            // Rotating the parent also moves/rotates the camera child. Reapply the
            // resolved world pose after both channels have changed in this frame.
            _physicalFocusCameraTransform.SetPositionAndRotation(eye, Quaternion.Euler(pitch, yaw, 0f));
        }

        private static bool _sessionFocusPoseValid;
        private static Vector3 _sessionFocusLocalPosition;
        private static Quaternion _sessionFocusLocalRotation;

        private static void ResolveStationFocusCameraPose(Transform anchor, out Vector3 position, out Quaternion rotation)
        {
            position = anchor != null ? anchor.position : Vector3.zero;
            rotation = anchor != null ? anchor.rotation : Quaternion.identity;
            bool sessionPose = _physicalFocusViewActive && anchor == CCTVOperatorStation.FocusViewAnchor && anchor != null;
            if (sessionPose && _sessionFocusPoseValid)
            {
                position = anchor.parent.TransformPoint(_sessionFocusLocalPosition);
                rotation = anchor.parent.rotation * _sessionFocusLocalRotation;
                return;
            }
            // Station viewpoints are authored camera poses and skip the general
            // presentation clamp. Non-station fallback anchors retain the safety clamp.
            bool exactStationView = anchor != null &&
                CCTVOperatorStation.ShouldUseExactStationFocusPose(anchor);
            if (!exactStationView)
                rotation = ClampPresentationCameraPitch(rotation);
            rotation = BlendLevelStationView(rotation, rotation, 1f);
            if (sessionPose)
            {
                FitSessionMonitor(ref position, rotation);
                _sessionFocusLocalPosition = anchor.parent.InverseTransformPoint(position);
                _sessionFocusLocalRotation = Quaternion.Inverse(anchor.parent.rotation) * rotation;
                _sessionFocusPoseValid = true;
            }
        }

        // Evaluate once at entry using the actual screen face, preserving player FOV.
        // The inset leaves room for the visor; live visor/suit clearance is a playtest gate.
        private static void FitSessionMonitor(ref Vector3 eye, Quaternion rotation)
        {
            Camera camera = _physicalFocusCamera;
            if (camera == null || !CCTVOperatorStation.TryResolveMainMonitorScreenFrame(
                out Vector3 center, out _, out Vector3 right, out Vector3 up,
                out float halfWidth, out float halfHeight)) return;
            float centerDistance = Vector3.Distance(center, eye);
            if (!CctvMonitorFitPolicy.IsPlausibleScreenFrame(centerDistance, halfWidth, halfHeight))
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][MonitorFit] rejected screen frame center={FormatDebugVector(center)} " +
                    $"distance={centerDistance:0.000} halfWidth={halfWidth:0.000} halfHeight={halfHeight:0.000} (#1418)");
                return;
            }

            float fov = GetPreservedFocusFov();
            float aspect = camera.aspect;
            Vector3 before = eye;
            eye = CctvControlGeometry.FitMonitorEye(eye, rotation, center, right, up,
                halfWidth, halfHeight, fov, aspect);
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][MonitorFit] center={FormatDebugVector(center)} distance={centerDistance:0.000} " +
                $"halfWidth={halfWidth:0.000} halfHeight={halfHeight:0.000} fov={fov:0.0} aspect={aspect:0.000} " +
                $"pullback={Vector3.Distance(before, eye):0.000}");
        }

        /// <summary>
        /// The fitted session eye used by entry, operation and radar return.
        /// </summary>
        internal static bool TryGetStationFocusPresentationEye(out Vector3 position, out Quaternion rotation)
        {
            position = Vector3.zero;
            rotation = Quaternion.identity;

            Transform anchor = CCTVOperatorStation.FocusViewAnchor;
            if (anchor == null)
                return false;

            ResolveStationFocusCameraPose(anchor, out position, out rotation);
            return true;
        }

        private static void StartFocusViewAnimation(
            Vector3 startPosition,
            Quaternion startRotation,
            float startFov,
            Vector3 targetPosition,
            Quaternion targetRotation,
            float targetFov,
            float duration,
            bool exiting,
            float delaySeconds = 0f)
        {
            _focusViewAnimationStartPosition = startPosition;
            _focusViewAnimationStartRotation = startRotation;
            _focusViewAnimationStartFov = startFov;
            _focusViewAnimationTargetPosition = targetPosition;
            _focusViewAnimationTargetRotation = targetRotation;
            _focusViewAnimationTargetFov = targetFov;
            _focusViewAnimationStartedAt = Time.unscaledTime;
            _focusViewAnimationDelayUntil = delaySeconds > 0f
                ? _focusViewAnimationStartedAt + delaySeconds
                : 0f;
            _focusViewAnimationDuration = Mathf.Max(0.0001f, duration);
            _focusViewAnimationElapsedSeconds = 0f;
            // Same-frame first application must evaluate at rawT=0.
            _focusViewAnimationLastAdvanceFrame = Time.frameCount;
            _focusViewEnterPath = null;
            _focusViewAnimating = true;
            _focusViewExitPending = exiting;
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] Focus view animation started: phase={(exiting ? "exit" : "enter")}, " +
                $"delay={Mathf.Max(0f, delaySeconds):0.00}s, duration={_focusViewAnimationDuration:0.00}s.");
        }

        private static float SmoothFocusTransition(float value)
        {
            value = Mathf.Clamp01(value);
            return value * value * value * (value * (value * 6f - 15f) + 10f);
        }

        private static bool BeginPhysicalFocusExitAnimation()
        {
            if (!_physicalFocusViewActive)
                return false;
            if (_physicalFocusCamera == null || _physicalFocusCameraTransform == null)
                return false;

            Vector3 startPosition = _physicalFocusCameraTransform.position;
            Quaternion startRotation = _physicalFocusCameraTransform.rotation;
            // Return to the saved entry eye and look so the glide and player
            // handback agree. The pre-settle player snapshot stays intact.
            Quaternion handbackRotation = _priorFocusCameraWorldRotation;
            if (!_stationPlayerPoseLockActive)
            {
                // Pose tracking already restored and cleared its saved fields,
                // so a saved-pose target would degenerate to world origin.
                // The restore parked the camera at the standing eye, so keep
                // the current position and ease to a yaw-level look.
                handbackRotation = Quaternion.Euler(0f, startRotation.eulerAngles.y, 0f);
                _priorFocusCameraWorldRotation = handbackRotation;
            }
            Quaternion handbackBodyRotation = FlattenToYaw(handbackRotation);
            _stationPlayerPoseHandbackRotation = handbackBodyRotation;
            _stationPlayerPoseHandbackCameraPitch =
                GetSignedCameraPitchDegrees(handbackRotation);
            Vector3 stationTargetPosition = _stationPlayerPoseSavedPosition +
                handbackBodyRotation * _stationPlayerCameraPlayerLocalPosition;
            if (!_stationPlayerPoseLockActive)
            {
                stationTargetPosition = startPosition;
                SurveillanceBootstrap.Log?.LogWarning(
                    "[LethalCCTV][ExitSeam] exit anim begin after pose lock restore; " +
                    "holding camera position for the glide instead of the cleared saved pose.");
            }
            _exitHandbackAnimationCompletePoseCaptured = false;
            _exitHandbackAnimationCompletePosition = Vector3.zero;
            _exitHandbackAnimationCompleteRotation = Quaternion.identity;
            // The exit-seam pose sampling is a Performance Timing Logging diagnostic;
            // with it off it is not armed, so TickExitSeamSampling never samples.
            bool exitSeamTiming = SurveillanceBootstrap.PerformanceTimingEnabled;
            _exitSeamDiagnosticArmed = exitSeamTiming;
            if (exitSeamTiming)
            {
                _exitSeamReferenceRotation = startRotation;
                _exitSeamStartedAt = Time.unscaledTime;
                _exitSeamLogUntil = Time.unscaledTime +
                    STATION_FOCUS_EXIT_HAND_RELEASE_DELAY +
                    STATION_FOCUS_EXIT_SECONDS +
                    1.6f;
                _exitSeamNextLogAt = 0f;
            }

            StartFocusViewAnimation(
                startPosition,
                startRotation,
                _physicalFocusCamera.fieldOfView,
                stationTargetPosition,
                handbackRotation,
                _priorFocusCameraFov,
                STATION_FOCUS_EXIT_SECONDS,
                exiting: true,
                delaySeconds: STATION_FOCUS_EXIT_HAND_RELEASE_DELAY);
            if (exitSeamTiming)
            {
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][ExitSeam] exit anim begin: start={FormatDebugVector(startPosition)} " +
                    $"rotStart={FormatDebugVector(startRotation.eulerAngles)} " +
                    $"rotTarget={FormatDebugVector(handbackRotation.eulerAngles)} " +
                    $"-> handbackTarget={FormatDebugVector(stationTargetPosition)} " +
                    $"rotationDelta={Quaternion.Angle(startRotation, handbackRotation):F3}deg " +
                    $"(savedWorld={FormatDebugVector(_stationPlayerPoseSavedPosition)}, " +
                    $"savedBodyYaw={_stationPlayerPoseSavedRotation.eulerAngles.y:F1}, " +
                    $"handbackBodyYaw={handbackBodyRotation.eulerAngles.y:F1}, " +
                    $"cameraUp={_stationPlayerPoseHandbackCameraPitch:F1}, " +
                    $"cameraPlayerLocal={FormatDebugVector(_stationPlayerCameraPlayerLocalPosition)}).");
            }
            return true;
        }

        private static void EndPhysicalFocusView()
        {
            if (!_physicalFocusViewActive)
            {
                EndStationPlayerPoseTracking();
                ResetFirstPersonArmsCameraPose();
                return;
            }

            // Restore the root before applying the camera handback so the final
            // camera pose is evaluated under the restored standing transform.
            PlayerControllerB handbackPlayer = _stationPlayerPosePlayer ?? _focusedPlayer;
            float handbackCameraPitch = _stationPlayerPoseHandbackCameraPitch;
            Quaternion handbackWorldRotation = _priorFocusCameraWorldRotation;
            Transform cameraContainer = ResolveCameraContainerTransform(handbackPlayer);
            // Only apply _focusViewAnimationTargetPosition when an exit glide actually ran;
            // on ForceExit it still holds the enter anchor while EndStationPlayerPoseTracking
            // has already restored the player's container baseline.
            bool hasExitGlideTarget = _focusViewExitPending || _exitHandbackAnimationCompletePoseCaptured;
            EndStationPlayerPoseTracking();

            if (UseVanillaStationCamera)
            {
                // Pass B: CameraContainer blended back to vanilla idle natively via CCTV_Station_Exit;
                // never snap cameraContainer.position, gameplayCamera.rotation, or cameraUp on exit,
                // but ALWAYS restore the gameplay camera farClip budget and any suppressed head cosmetics!
                RestoreStationFocusRenderBudget();
                if (Y4NGZPlayerAnimationBridge.IsLocalInteractionsApiSessionActive)
                {
                    _holdLocalObstructorsForInteractionsApiRestore = true;
                    ReassertLocalPlayerObstructors();
                    LogLocalObstructorCallOnce("hold", "interactions-api-restore");
                }
                else
                {
                    RestoreLocalPlayerObstructors("focus-view-end");
                }
                LethalPhonesCompat.RestoreLocalPhone("focus-view-end");
                _physicalFocusViewActive = false;
                _focusViewAnimating = false;
                _focusViewExitPending = false;
                _focusViewEnterPath = null;
                _physicalFocusCamera = null;
                _physicalFocusCameraTransform = null;
                return;
            }

            if (_physicalFocusCamera != null && _physicalFocusCameraTransform != null)
            {
                // Keep gameplayCamera.localPosition pristine at container rest and position
                // cameraContainerTransform at the glide target when exiting via the glide so
                // crouched entry never bakes a vertical offset into gameplayCamera.localPosition.
                if (cameraContainer != null && _physicalFocusCameraTransform.parent == cameraContainer)
                {
                    _physicalFocusCameraTransform.localPosition = Vector3.zero;
                    if (hasExitGlideTarget)
                    {
                        cameraContainer.position += CctvCameraStabilizerMath.ComputeContainerWorldDelta(
                            cameraContainer.position,
                            _focusViewAnimationTargetPosition);
                    }
                    _physicalFocusCameraTransform.rotation = handbackWorldRotation;
                }
                else if (hasExitGlideTarget)
                {
                    _physicalFocusCameraTransform.SetPositionAndRotation(
                        _focusViewAnimationTargetPosition,
                        handbackWorldRotation);
                }
                else
                {
                    _physicalFocusCameraTransform.rotation = handbackWorldRotation;
                }
                if (handbackPlayer != null)
                    handbackPlayer.cameraUp = handbackCameraPitch;
                // Establish the invariant once at the initial pose restore;
                // the Interactions session teardown reasserts it, then once
                // more next frame.
                EnforceExitCameraLocalYawInvariant(
                    handbackPlayer,
                    "focus-view-restored");
                _physicalFocusCamera.fieldOfView = _priorFocusCameraFov;
                // The post-restore seam deltas and line are Performance Timing Logging
                // diagnostics; with it off nothing is measured, formatted or armed.
                if (_exitSeamDiagnosticArmed && SurveillanceBootstrap.PerformanceTimingEnabled)
                {
                    string handbackDelta = "<anim-complete-not-captured>";
                    string positionDeltaTrace = "<anim-complete-not-captured>";
                    string rotationDeltaTrace = "<anim-complete-not-captured>";
                    if (_exitHandbackAnimationCompletePoseCaptured)
                    {
                        float positionDelta = Vector3.Distance(
                            _exitHandbackAnimationCompletePosition,
                            _physicalFocusCameraTransform.position);
                        float rotationDelta = Quaternion.Angle(
                            _exitHandbackAnimationCompleteRotation,
                            _physicalFocusCameraTransform.rotation);
                        handbackDelta = $"{positionDelta:F4}m/{rotationDelta:F3}deg";
                        positionDeltaTrace = $"{positionDelta:F4}m";
                        rotationDeltaTrace = $"{rotationDelta:F3}deg";
                    }
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV][ExitSeam] post-restore: cam={FormatDebugVector(_physicalFocusCameraTransform.position)} " +
                        $"yaw={GetPlanarYaw(_physicalFocusCameraTransform.forward):F1} " +
                        $"pitch={GetSignedCameraPitchDegrees(_physicalFocusCameraTransform.rotation):F1} " +
                        $"localRoll={_physicalFocusCameraTransform.localEulerAngles.z:F2} " +
                        $"positionDelta={positionDeltaTrace} rotationDelta={rotationDeltaTrace} " +
                        $"handbackDelta={handbackDelta} " +
                        "(handback pose restored under restored root).");
                    if (_exitSeamStartedAt <= 0f)
                        _exitSeamStartedAt = Time.unscaledTime;
                    _exitSeamLogUntil = Mathf.Max(
                        _exitSeamLogUntil,
                        Time.unscaledTime + 1.6f);
                    _exitSeamNextLogAt = 0f;
                }
            }
            RestoreStationFocusRenderBudget();

            if (Y4NGZPlayerAnimationBridge.IsLocalInteractionsApiSessionActive)
            {
                // The camera has handed back, but the API controller is still
                // restoring for its authored exit. Keep the mask hidden and
                // actively reassert it until CompleteInteractionsApiSession.
                _holdLocalObstructorsForInteractionsApiRestore = true;
                ReassertLocalPlayerObstructors();
                LogLocalObstructorCallOnce("hold", "interactions-api-restore");
            }
            else
            {
                RestoreLocalPlayerObstructors("focus-view-end");
            }
            ResetFirstPersonArmsCameraPose();

            _physicalFocusCamera = null;
            _physicalFocusCameraTransform = null;
            _priorFocusCameraLocalPosition = Vector3.zero;
            _priorFocusCameraLocalRotation = Quaternion.identity;
            _priorFocusCameraWorldPosition = Vector3.zero;
            _priorFocusCameraWorldRotation = Quaternion.identity;
            _priorFocusCameraFov = 0f;
            _focusViewAnimating = false;
            _focusViewExitPending = false;
            _focusViewAnimationDelayUntil = 0f;
            _physicalFocusViewActive = false;
            _exitHandbackAnimationCompletePoseCaptured = false;
            _exitHandbackAnimationCompletePosition = Vector3.zero;
            _exitHandbackAnimationCompleteRotation = Quaternion.identity;
        }

        private static void LogIntroCameraPose(
            string point,
            Vector3 worldPosition,
            Quaternion worldRotation)
        {
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][IntroCam] point={point} " +
                $"cameraWorldPos={FormatDebugVector(worldPosition)} " +
                $"cameraWorldEuler={FormatDebugVector(worldRotation.eulerAngles)}.");
        }

        private static void LogIntroCameraRenderedFrame(float rawT, string phase)
        {
            if (_focusViewExitPending ||
                _introCameraRenderedFramesLogged >= INTRO_CAMERA_FOCUS_RENDER_TELEMETRY_BUDGET ||
                Time.frameCount == _introCameraLastRenderedFrame)
            {
                return;
            }

            _introCameraLastRenderedFrame = Time.frameCount;
            _introCameraRenderedFramesLogged++;
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][IntroCam] point=focus-render " +
                $"frame={_introCameraRenderedFramesLogged}/{INTRO_CAMERA_FOCUS_RENDER_TELEMETRY_BUDGET} unityFrame={Time.frameCount} " +
                $"cameraWorldPos={FormatDebugVector(_physicalFocusCameraTransform.position)} " +
                $"cameraWorldEuler={FormatDebugVector(_physicalFocusCameraTransform.eulerAngles)} " +
                $"rawT={rawT:F4} phase={phase}.");
        }

    }
}
