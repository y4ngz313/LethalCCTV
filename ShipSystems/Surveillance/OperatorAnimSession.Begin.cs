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

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal sealed partial class OperatorAnimSession
    {
        internal bool Begin()
        {
            if (Player == null)
                return false;

            // Use the same station anchor for the operator and every remote copy.
            if (CCTVOperatorStation.PlayerRootAnchor == null)
                CCTVOperatorStation.Ensure();
            Transform stationAnchor = CCTVOperatorStation.PlayerRootAnchor;
            if (StationOverlayBridge.TryStartCctvStation(
                    Player,
                    stationAnchor,
                    out object overlayHandle,
                    out string overlayReason))
            {
                return BeginStationOverlaySession(overlayHandle);
            }

            bool useViewmodel = _isLocal &&
                !Y4NGZPlayerAnimationBridge.UseLiveArmsForLocalOperator;
            // The API's TryStart takes its scoped first-person
            // snapshot (local pos/rot/SCALE of the playerModelArmsMetarig
            // subtree) and runs RigBuilder.Build(), which permanently bakes
            // IK chain link lengths from the current pose. The right-arm
            // presentation hide has already collapsed shoulder.R to ~0 by
            // this point (MonitorFocus.EntryPoseSettle ->
            // CaptureInteractionBeginPresentation), so lift it across the
            // call and re-hide immediately; the round trip is same-frame and
            // therefore visually invisible.
            long apiBoundaryT = CctvChairEventTimer.Start();
            Transform apiStartLiftedShoulder =
                LiftRightArmPresentationHideForApiBoundary("api-start-window-lift");
            bool apiStarted;
            object interactionsHandle;
            string startFailureReason;
            try
            {
                apiStarted = CCTVOperatorInteractionsBridge.TryStart(
                    Player,
                    useViewmodel,
                    out interactionsHandle,
                    out startFailureReason);
            }
            finally
            {
                ReapplyRightArmPresentationHideForApiBoundary(
                    apiStartLiftedShoulder,
                    "api-start-window-rehide");
            }
            CctvChairEventTimer.Stop("Session.Begin.api-boundary", apiBoundaryT);

            if (apiStarted)
            {
                long apiPostStartT = CctvChairEventTimer.Start();
                bool apiBegan = BeginInteractionsApiSession(
                    interactionsHandle,
                    useDedicatedLocalViewmodel: useViewmodel);
                CctvChairEventTimer.Stop("Session.Begin.api-post-start", apiPostStartT);
                return apiBegan;
            }

            CCTVOperatorInteractionsBridge.LogStartFailure(
                _isLocal ? "local" : "remote",
                FormatPlayerForLog(Player),
                startFailureReason);
            return false;
        }

        private bool BeginStationOverlaySession(object handle)
        {
            _interactionsApiMode = true;
            _stationOverlayMode = true;
            _interactionsApiUsesDedicatedViewmodel = false;
            _interactionsApiHandle = handle;
            _interactionsApiStartedAt = Time.unscaledTime;
            _interactionsApiExitStartedAt = 0f;
            _interactionsApiFeedFlipFired = false;
            _active = true;
            _windingDown = false;
            _cameraControlActive = false;
            _radarLookRequested = false;
            _radarLookWeight = 0f;
            _stationButtonTapUntil = 0f;
            _joystickSmoothed = Vector2.zero;
            _joystickSteering.Reset();
            _animator = Player != null ? Player.playerBodyAnimator : null;
            _apiEnterSpeedOwned = false;
            CCTVOperatorStation.BeginJoystickSession(Player);
            StationOverlayBridge.BindHands(handle, Player, CCTVOperatorStation.PlayerRootAnchor, _isLocal, false,
                () => new StationPose(false, Time.unscaledTime - _interactionsApiStartedAt,
                    _windingDown ? Time.unscaledTime - _interactionsApiExitStartedAt : 0f,
                    _stationButtonTapUntil - Time.unscaledTime));
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][StationOverlay] session_started scope={(_isLocal ? "local" : "remote")} " +
                $"player={FormatPlayerForLog(Player)} handle={CCTVOperatorInteractionsBridge.FormatHandle(handle)} " +
                $"enter={StationOverlayBridge.CctvEnterDurationSeconds:0.00}s exit={StationOverlayBridge.CctvExitDurationSeconds:0.00}s.");
            return true;
        }

        private bool BeginInteractionsApiSession(
            object handle,
            bool useDedicatedLocalViewmodel)
        {
            _interactionsApiMode = true;
            _interactionsApiUsesDedicatedViewmodel = useDedicatedLocalViewmodel;
            _interactionsApiHandle = handle;
            _interactionsApiStartedAt = Time.unscaledTime;
            _interactionsApiExitStartedAt = 0f;
            _interactionsApiFeedFlipFired = false;
            _active = true;
            _windingDown = false;
            _cameraControlActive = false;
            _joystickSmoothed = Vector2.zero;
            _joystickSteering.Reset();
            _animator = useDedicatedLocalViewmodel || Player == null
                ? null
                : Player.playerBodyAnimator;
            _apiRightLastValid = false;
            _apiLastPressWindow = -1f;
            _apiEnterEvaluatedClipSeconds = 0f;
            _apiEnterSpeedOwned = _animator != null;
            if (_apiEnterSpeedOwned)
            {
                _apiSavedAnimatorSpeed = _animator.speed;
                // Local entry is evaluated before the camera from its exact clock.
                // A fixed speed alone lets finger/body animation run ahead on hitches.
                _animator.speed = _isLocal ? 0f : _apiSavedAnimatorSpeed *
                    CCTVOperatorInteractionsBridge.EnterClipLengthSeconds / MonitorFocus.OperatorEnterDurationSeconds;
            }
            // The presenter has already swapped the CCTV controller onto
            // playerBodyAnimator (TryStart precedes this call), so caching here
            // picks up the controller's JoystickX/Y floats for SetFloat.
            CacheParameters(_animator);
            CacheCctvLayerIndices();
            _buttonPressLayerUntil = 0f;
            SetLayerWeight(_buttonPressLayer, 0f);
            _apiLeverContactLogged = false;
            _apiLeverPalmOffsetResolved = false;
            _apiLeverPalmOffsetSource = null;
            _apiLeverContactSamplePending = false;
            _apiLeverContactPostSolveLogged = false;
            _firstPersonLeftHandTarget = null;
            _firstPersonRightHandTarget = null;
            _firstPersonLeftHandTargetMissingLogged = false;
            _firstPersonRightHandTargetMissingLogged = false;
            _apiManualArmIkChainsUnavailableLogged = false;
            _apiManualArmIkFirstSolvedLogged = false;
            _apiManualArmIkNextCaptureAttemptAt = 0f;
            if (!useDedicatedLocalViewmodel)
            {
                long apiStepT = CctvChairEventTimer.Start();
                CaptureFirstPersonArmsRootPose();
                CaptureManualArmIkChainsBeforeControllerSwap();
                CaptureRightArmPresentationScale();
                CctvChairEventTimer.Stop("Session.Begin.api-post-start.arms-capture", apiStepT);
                // Chain capture MUST precede the presentation hides: the
                // right-arm hide collapses shoulder.R localScale to ~0, and a
                // recapture after it rejects the right chain, which kills the
                // anchor pin + manual IK for the whole enter.
                apiStepT = CctvChairEventTimer.Start();
                if (Y4NGZPlayerAnimationBridge.UseManualFirstPersonArmIk)
                    EnsureInteractionsApiManualArmIkChains("session-begin");
                CctvChairEventTimer.Stop("Session.Begin.api-post-start.manual-ik", apiStepT);
                apiStepT = CctvChairEventTimer.Start();
                ApplyRightArmPresentationHideImmediately("session-begin");
                CctvChairEventTimer.Stop("Session.Begin.api-post-start.presentation-hide", apiStepT);
                apiStepT = CctvChairEventTimer.Start();
                CaptureInteractionsApiPoseChain();
                SyncApiShoulderCapPlugs();
                CctvChairEventTimer.Stop("Session.Begin.api-post-start.pose-chain", apiStepT);
            }

            long initPoseT = CctvChairEventTimer.Start();
            InitializeOperatorPose();
            CctvChairEventTimer.Stop("Session.Begin.api-post-start.init-pose", initPoseT);
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][ApiPort] session_started scope={(_isLocal ? "local" : "remote")} " +
                $"presentation={(useDedicatedLocalViewmodel ? "dedicated-viewmodel" : "world-body")} " +
                $"player={FormatPlayerForLog(Player)} " +
                $"handle={CCTVOperatorInteractionsBridge.FormatHandle(handle)} " +
                $"clipLength={CCTVOperatorInteractionsBridge.EnterClipLengthSeconds:0.000}s.");
            return true;
        }

        private void CaptureFirstPersonArmsRootPose()
        {
            _firstPersonArmsRoot = null;
            _firstPersonArmsRenderer = Player != null ? Player.thisPlayerModelArms : null;
            _savedFirstPersonArmsRootLocalPosition = Vector3.zero;
            _savedFirstPersonArmsRootLocalRotation = Quaternion.identity;
            if (!_isLocal || _animator == null)
                return;

            try
            {
                Transform root = _animator.transform.Find("ScavengerModelArmsOnly");
                if (root == null)
                {
                    Transform current = _firstPersonArmsRenderer != null
                        ? _firstPersonArmsRenderer.transform
                        : null;
                    while (current != null)
                    {
                        if (string.Equals(current.name, "ScavengerModelArmsOnly", StringComparison.OrdinalIgnoreCase))
                        {
                            root = current;
                            break;
                        }
                        current = current.parent;
                    }
                }

                if (root == null)
                    throw new InvalidOperationException("ScavengerModelArmsOnly is missing");

                _firstPersonArmsRoot = root;
                if (!MonitorFocus.TryGetFirstPersonArmsFocusStartRootPose(
                        root,
                        out _savedFirstPersonArmsRootLocalPosition,
                        out _savedFirstPersonArmsRootLocalRotation))
                {
                    _savedFirstPersonArmsRootLocalPosition = root.localPosition;
                    _savedFirstPersonArmsRootLocalRotation = root.localRotation;
                }
                SurveillanceBootstrap.Log?.LogInfo(
                    "[LethalCCTV][ExitVisualRestore] Captured pre-focus arms-root pose: " +
                    $"localPosition={FormatTraceVector(_savedFirstPersonArmsRootLocalPosition)} " +
                    $"localEulerAngles={FormatTraceVector(_savedFirstPersonArmsRootLocalRotation.eulerAngles)}.");
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][ExitVisualRestore] Arms-root pose capture failed: {ex.Message}");
            }
        }

    }
}
