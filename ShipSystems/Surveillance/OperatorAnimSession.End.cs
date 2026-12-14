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
    internal sealed partial class OperatorAnimSession
    {
        /// <summary>
        /// Smooth exit: start the Interactions exit clip and wind the session
        /// down until the API reports it finished; a session that cannot
        /// begin the exit ends at once.
        /// </summary>
        internal void BeginGracefulEnd(string reason)
        {
            if (!_active || _windingDown)
            {
                if (!_windingDown)
                    EndImmediate(reason);
                return;
            }

            if (_stationOverlayMode)
            {
                _active = false;
                _windingDown = true;
                _cameraControlActive = false;
                _radarLookRequested = false;
                _joystickSteering.Release();
                _interactionsApiExitStartedAt = Time.unscaledTime;
                StationOverlayBridge.TrySetPlaybackSpeed(
                    _interactionsApiHandle,
                    StationOverlayBridge.CctvExitClipLengthSeconds / StationOverlayBridge.CctvExitDurationSeconds);
                if (StationOverlayBridge.TryBeginExit(_interactionsApiHandle, out string overlayExitReason))
                {
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV][StationOverlay] exit_begun handle={CCTVOperatorInteractionsBridge.FormatHandle(_interactionsApiHandle)} " +
                        $"exitSeconds={StationOverlayBridge.CctvExitDurationSeconds:0.00} reason='{reason}'.");
                    return;
                }
                CompleteStationOverlaySession(reason + "-overlay-exit-failed", requestStop: true, stopReasonName: "Interrupted");
                return;
            }

            if (_interactionsApiMode)
            {
                RestoreApiEnterAnimatorSpeed();
                _active = false;
                _windingDown = true;
                _cameraControlActive = false;
                _joystickSteering.Release();
                _interactionsApiExitStartedAt = Time.unscaledTime;
                CCTVOperatorInteractionsBridge.TrySetBool(
                    _interactionsApiHandle,
                    Y4NGZPlayerAnimationBridge.SeatedBool,
                    false);
                if (CCTVOperatorInteractionsBridge.TryBeginExit(
                        _interactionsApiHandle,
                        out string exitReason))
                {
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV][ApiPort] exit_begun " +
                        $"handle={CCTVOperatorInteractionsBridge.FormatHandle(_interactionsApiHandle)} " +
                        $"exitSeconds={CCTVOperatorInteractionsBridge.ExitClipLengthSeconds:0.00} " +
                        $"reason='{reason}'.");
                    return;
                }

                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][ApiPort] exit_begin_failed " +
                    $"handle={CCTVOperatorInteractionsBridge.FormatHandle(_interactionsApiHandle)} " +
                    $"reason='{exitReason}'; forcing immediate stop.");
                EndImmediate(reason + "-api-exit-failed");
                return;
            }

            EndImmediate(reason);
        }

        internal void EndImmediate(string reason)
        {
            CCTVOperatorStation.ReleaseJoystickSession(Player);
            if (_stationOverlayMode)
            {
                CompleteStationOverlaySession(
                    reason,
                    requestStop: true,
                    stopReasonName: string.Equals(reason, "shutdown", StringComparison.Ordinal)
                        ? "Shutdown"
                        : "Interrupted");
                return;
            }

            if (_interactionsApiMode)
            {
                CompleteInteractionsApiSession(
                    reason,
                    requestStop: true,
                    stopReasonName: string.Equals(reason, "shutdown", StringComparison.Ordinal)
                        ? "Shutdown"
                        : "Interrupted");
                return;
            }

            RestoreOperatorPoseTargets();
            RestoreRightArmPresentationScale("abort");
            if (!_isLocal)
                RestoreRemoteSpecialAnimationFlags(Player, reason);
        }

        private void RestoreApiEnterAnimatorSpeed()
        {
            if (_apiEnterSpeedOwned && _animator != null)
                _animator.speed = _apiSavedAnimatorSpeed;
            _apiEnterSpeedOwned = false;
        }

        private void CompleteStationOverlaySession(
            string reason,
            bool requestStop,
            string stopReasonName)
        {
            PlayerControllerB sessionPlayer = Player;
            CCTVOperatorStation.ReleaseJoystickSession(sessionPlayer);
            object handle = _interactionsApiHandle;
            if (requestStop && handle != null)
                StationOverlayBridge.TryStop(handle, stopReasonName);

            Player = null;
            _interactionsApiMode = false;
            _stationOverlayMode = false;
            _interactionsApiUsesDedicatedViewmodel = false;
            _interactionsApiHandle = null;
            _interactionsApiStartedAt = 0f;
            _interactionsApiExitStartedAt = 0f;
            _interactionsApiFeedFlipFired = false;
            _active = false;
            _windingDown = false;
            _cameraControlActive = false;
            _radarLookRequested = false;
            _radarLookWeight = 0f;
            _stationButtonTapUntil = 0f;
            _joystickSmoothed = Vector2.zero;
            _joystickSteering.Reset();
            if (!_isLocal)
                RestoreRemoteSpecialAnimationFlags(sessionPlayer, reason);
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][StationOverlay] restored handle={CCTVOperatorInteractionsBridge.FormatHandle(handle)} reason='{reason}'.");
        }

        private void CompleteInteractionsApiSession(
            string reason,
            bool requestStop,
            string stopReasonName)
        {
            CCTVOperatorStation.ReleaseJoystickSession(Player);
            RestoreApiEnterAnimatorSpeed();

            object handle = _interactionsApiHandle;
            PlayerControllerB sessionPlayer = Player;
            string rightArmRestoreReason = !requestStop && _windingDown
                ? "session-teardown"
                : "abort";
            // The API's restore phase runs inside TryStop and ends with a
            // RigBuilder.Build(), which permanently re-bakes the IK chain link
            // lengths from the pose it sees. Restore shoulder.R's real scale
            // BEFORE that call so the bake is non-degenerate; the post-TryStop
            // restore below stays as an idempotent re-assert, guarding the case
            // where an Interactions build captured its scoped snapshot under
            // the collapse and replays scale≈0 during its own restore.
            RestoreRightArmPresentationScale(rightArmRestoreReason);
            RestoreOperatorPoseTargets();
            bool stopSucceeded = !requestStop ||
                CCTVOperatorInteractionsBridge.TryStop(handle, stopReasonName);

            RestoreRightArmPresentationScale(rightArmRestoreReason);
            DestroyApiShoulderCapPlugs();
            RestoreInteractionsApiPoseChain(reason);
            ReleaseInteractionsApiManualArmIkChains();
            _rightArmPresentationShoulder = null;
            _rightArmPresentationCachedLocalScale = Vector3.one;
            _rightArmPresentationScaleCaptured = false;
            _rightArmPresentationHidden = false;
            _apiPoseChainSnapshots = Array.Empty<ApiPoseTransformSnapshot>();

            Player = null;
            _interactionsApiMode = false;
            _interactionsApiUsesDedicatedViewmodel = false;
            _interactionsApiHandle = null;
            _interactionsApiStartedAt = 0f;
            _interactionsApiExitStartedAt = 0f;
            _interactionsApiFeedFlipFired = false;
            _active = false;
            _windingDown = false;
            _cameraControlActive = false;
            _joystickSmoothed = Vector2.zero;
            _joystickSteering.Reset();

            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][ApiPort] restored " +
                $"handle={CCTVOperatorInteractionsBridge.FormatHandle(handle)} " +
                $"reason='{reason}' requestStop={requestStop} stopSucceeded={stopSucceeded}.");
            if (!_isLocal)
            {
                RestoreRemoteSpecialAnimationFlags(sessionPlayer, reason);
            }
            if (_isLocal)
            {
                MonitorFocus.ReleaseLocalPlayerObstructorsAfterInteractionsApiRestore(
                    sessionPlayer,
                    reason);
                // The API's controller restore re-applies the preserved view
                // rotation as gameplay-camera LOCAL yaw, landing after
                // MonitorFocus's own exit invariant already ran, so the walk
                // direction diverges from the view. Re-enforce here on a final
                // end reason only:
                // "replaced" runs INSIDE the next EnterFocus (folding yaw
                // mid-intro), "shutdown" has no tick left to drain the
                // reassert, and a dead player's camera belongs to the
                // death/spectate transition. A session that ends while the
                // focus view still drives the camera (an Interactions-side
                // stop, a failed exit begin, an exit clip that outruns the
                // glide) still has cameraUp at the focus view's pitch; the
                // handback writes cameraUp and enforces the invariant itself.
                if (IsFinalSessionEndReason(reason) &&
                    !string.Equals(reason, "shutdown", StringComparison.Ordinal) &&
                    !MonitorFocus.IsPhysicalFocusViewActive &&
                    sessionPlayer != null &&
                    !sessionPlayer.isPlayerDead &&
                    sessionPlayer.isPlayerControlled)
                {
                    MonitorFocus.EnforceExitCameraLocalYawInvariant(
                        sessionPlayer,
                        "interactions-api-restored-" + reason,
                        reassertNextFrame: true);
                }
            }
        }

        private void ReleaseInteractionsApiManualArmIkChains()
        {
            _manualLeftArmIk = null;
            _manualRightArmIk = null;
            _firstPersonLeftHandTarget = null;
            _firstPersonRightHandTarget = null;
            _animator = null;
            _apiManualArmIkChainsUnavailableLogged = false;
            _apiManualArmIkFirstSolvedLogged = false;
            _apiManualArmIkNextCaptureAttemptAt = 0f;
        }

        private static void RestoreRemoteSpecialAnimationFlags(PlayerControllerB player, string reason)
        {
            if (player == null || string.Equals(reason, "remote-reenter", StringComparison.Ordinal))
                return;

            try
            {
                player.inSpecialInteractAnimation = false;
                player.enteringSpecialAnimation = false;
                player.disableSyncInAnimation = false;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug(
                    $"[LethalCCTV] Remote operator special-animation flag restore skipped: {ex.Message}");
            }
        }

        private static bool IsFinalSessionEndReason(string reason)
        {
            return !string.Equals(reason, "replaced", StringComparison.Ordinal) &&
                   (string.IsNullOrEmpty(reason) ||
                   !reason.EndsWith("-restart", StringComparison.Ordinal));
        }

        private void CacheCctvLayerIndices()
        {
            _operatorFullBodyLayer = FindLayerIndex("CCTVOperatorFullBody");
            _firstPersonArmsLayer = FindLayerIndex("CCTVFirstPersonArms");
            // The layer name is kept for controller compatibility; the generated
            // clip on it contains the right-hand button press curves.
            _buttonPressLayer = FindLayerIndex("CCTVLeftHand");
            _glanceLayer = FindLayerIndex("CCTVGlance");
        }

        private void StartDirectOperatorIdlePose()
        {
            if (_animator == null || !_interactionsApiMode)
                return;

            PlayLayerState(_operatorFullBodyLayer, OperatorIdleStateHash, OperatorIdleShortStateHash);
            PlayLayerState(_firstPersonArmsLayer, RealArmsIdleStateHash, RealArmsIdleShortStateHash);
            try
            {
                _animator.Update(0f);
            }
            catch (Exception ex)
            {
                if (LogGate.Once("LethalCCTV.OperatorAnim.idlePoseEvaluate"))
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Operator idle pose evaluation failed; the operator hands may start in the wrong pose this round; check for another mod that replaces the player animator.");
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Operator idle pose evaluation failed: {ex}");
            }
        }

        private void PlayLayerState(int layerIndex, int stateHash, int fallbackStateHash)
        {
            if (_animator == null || layerIndex < 0 || layerIndex >= _animator.layerCount)
                return;

            int playableHash = _animator.HasState(layerIndex, stateHash)
                ? stateHash
                : (_animator.HasState(layerIndex, fallbackStateHash) ? fallbackStateHash : 0);
            if (playableHash == 0)
                return;
            _animator.Play(playableHash, layerIndex, 0f);
        }

        private int FindLayerIndex(string layerName)
        {
            if (_animator == null || string.IsNullOrEmpty(layerName))
                return -1;

            for (int i = 0; i < _animator.layerCount; i++)
            {
                if (string.Equals(_animator.GetLayerName(i), layerName, StringComparison.Ordinal))
                    return i;
            }

            return -1;
        }
    }
}
