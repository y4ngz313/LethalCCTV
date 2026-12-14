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
        private void CaptureInteractionsApiPoseChain()
        {
            _apiPoseChainSnapshots = Array.Empty<ApiPoseTransformSnapshot>();
            if (!_isLocal || !_interactionsApiMode || Player == null)
                return;

            Transform localArms = Player.localArmsTransform;
            if (localArms == null)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    "[LethalCCTV][ApiPose] capture-chain unavailable: localArmsTransform is missing.");
                return;
            }

            Transform leftTarget = FindChildRecursive(localArms, "ArmsLeftArm_target");
            Transform rightTarget = FindChildRecursive(localArms, "ArmsRightArm_target");
            var snapshots = new List<ApiPoseTransformSnapshot>(3);
            CaptureApiPoseTransform(snapshots, "localArmsTransform", localArms);
            CaptureApiPoseTransform(snapshots, "ArmsLeftArm_target", leftTarget);
            CaptureApiPoseTransform(snapshots, "ArmsRightArm_target", rightTarget);
            _apiPoseChainSnapshots = snapshots.ToArray();
        }

        private static void CaptureApiPoseTransform(
            List<ApiPoseTransformSnapshot> snapshots,
            string label,
            Transform transform)
        {
            if (transform == null)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][ApiPose] capture-chain transform missing: {label}.");
                return;
            }

            var snapshot = new ApiPoseTransformSnapshot
            {
                Label = label,
                Transform = transform,
                LocalPosition = transform.localPosition,
                LocalRotation = transform.localRotation,
            };
            snapshots.Add(snapshot);
            if (SurveillanceBootstrap.PerformanceTimingEnabled)
            {
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][ApiPose] capture-chain transform={label} " +
                    $"path={GetTransformPath(transform)} " +
                    $"localPosition={FormatTraceVector(snapshot.LocalPosition)} " +
                    $"localEuler={FormatTraceVector(snapshot.LocalRotation.eulerAngles)}.");
            }
        }

        private void RestoreInteractionsApiPoseChain(string reason)
        {
            ApiPoseTransformSnapshot[] snapshots = _apiPoseChainSnapshots;
            _apiPoseChainSnapshots = Array.Empty<ApiPoseTransformSnapshot>();
            for (int i = 0; i < snapshots.Length; i++)
            {
                ApiPoseTransformSnapshot snapshot = snapshots[i];
                if (snapshot == null || snapshot.Transform == null)
                {
                    SurveillanceBootstrap.Log?.LogWarning(
                        "[LethalCCTV][ApiPose] restore-chain skipped a destroyed transform " +
                        $"reason='{reason}' label={snapshot?.Label ?? "<unknown>"}.");
                    continue;
                }

                snapshot.Transform.localPosition = snapshot.LocalPosition;
                snapshot.Transform.localRotation = snapshot.LocalRotation;
                if (SurveillanceBootstrap.PerformanceTimingEnabled)
                {
                    float positionResidual = Vector3.Distance(
                        snapshot.Transform.localPosition,
                        snapshot.LocalPosition);
                    float rotationResidual = Quaternion.Angle(
                        snapshot.Transform.localRotation,
                        snapshot.LocalRotation);
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV][ApiPose] restore-chain reason='{reason}' " +
                        $"transform={snapshot.Label} path={GetTransformPath(snapshot.Transform)} " +
                        $"postRestoreResidual={positionResidual:F3}m/{rotationResidual:F3}deg.");
                }
            }
        }

        private void ApplyInteractionsApiArmsRootStationPin() => ApplyOperatorPose();

        internal void EvaluateApiEnterAnimatorFromCameraClock(float presentationSeconds, bool complete)
        {
            if (_stationOverlayMode)
                return;
            if (!_interactionsApiMode || !_isLocal || !_apiEnterSpeedOwned || _animator == null || _windingDown) return;
            float seconds = Mathf.Min(CCTVOperatorInteractionsBridge.EnterClipLengthSeconds,
                CctvIntroTiming.ClipSeconds(presentationSeconds, CCTVOperatorInteractionsBridge.EnterClipLengthSeconds));
            float delta = Mathf.Max(0f, seconds - _apiEnterEvaluatedClipSeconds);
            try
            {
                _animator.speed = 1f;
                _animator.Update(delta);
                _apiEnterEvaluatedClipSeconds = seconds;
            }
            catch (Exception ex)
            {
                RestoreApiEnterAnimatorSpeed();
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Entry animator clock failed; restored automatic playback: {ex.Message}");
            }
            finally
            {
                if (_apiEnterSpeedOwned) _animator.speed = 0f;
            }
            if (complete) RestoreApiEnterAnimatorSpeed();
        }

        private bool TryResolveLeverWristTarget(
            Quaternion targetRotation,
            out Vector3 wristTarget,
            out Vector3 liveGrip,
            out Vector3 localPalmOffset)
        {
            wristTarget = Vector3.zero;
            liveGrip = Vector3.zero;
            localPalmOffset = ResolveApiLeverPalmLocalOffset();

            Vector3? resolvedGrip = Y4NGZPlayerAnimationBridge.ResolveLeverGripPoint();
            if (!resolvedGrip.HasValue)
                return false;

            liveGrip = resolvedGrip.Value;
            Quaternion solvedHandRotation = targetRotation;
            if (_manualLeftArmIk != null)
                solvedHandRotation *= _manualLeftArmIk.TargetToTipRotation;

            Vector3 desiredPalm =
                liveGrip + CCTVOperatorStation.LeverGripUp * ApiLeverGripPalmOffsetMeters;
            wristTarget = desiredPalm - solvedHandRotation * localPalmOffset;
            if (!_apiLeverContactLogged)
            {
                _apiLeverContactLogged = true;
                SurveillanceBootstrap.Log?.LogMessage(
                    $"[LethalCCTV][LeverContact] source={_apiLeverPalmOffsetSource} " +
                    $"localPalm={FormatTraceVector(localPalmOffset)} " +
                    $"liveGrip={FormatTraceVector(liveGrip)} " +
                    $"desiredPalm={FormatTraceVector(desiredPalm)} " +
                    $"wristTarget={FormatTraceVector(wristTarget)}.");
            }
            return true;
        }

        private Vector3 ResolveApiLeverPalmLocalOffset()
        {
            if (_apiLeverPalmOffsetResolved)
                return _apiLeverPalmLocalOffset;

            _apiLeverPalmOffsetResolved = true;
            _apiLeverPalmLocalOffset = MeasureLeftPalm(_manualLeftArmIk?.Tip, out _apiLeverPalmOffsetSource);
            return _apiLeverPalmLocalOffset;
        }

        internal static Vector3 MeasureLeftPalm(Transform hand, out string source)
        {
            source = "fallback";
            if (hand == null) return ApiLeverFallbackLocalPalmOffset;

            Vector3 knuckleCenter = Vector3.zero;
            int knuckleCount = 0;
            for (int i = 0; i < ApiLeverPalmKnuckleBoneNames.Length; i++)
            {
                Transform knuckle = FindChildRecursive(
                    hand,
                    ApiLeverPalmKnuckleBoneNames[i]);
                if (knuckle == null)
                    continue;
                knuckleCenter += knuckle.position;
                knuckleCount++;
            }

            if (knuckleCount < 2)
                return ApiLeverFallbackLocalPalmOffset;

            knuckleCenter /= knuckleCount;
            Vector3 palmCenter = Vector3.Lerp(
                hand.position,
                knuckleCenter,
                ApiLeverPalmKnuckleFraction);
            Vector3 candidate =
                Quaternion.Inverse(hand.rotation) * (palmCenter - hand.position);
            float span = candidate.magnitude;
            if (span < 0.035f || span > 0.14f)
                return ApiLeverFallbackLocalPalmOffset;

            source = $"finger-roots:{knuckleCount}";
            return candidate;
        }

        private void ArmApiLeverContactPostSolveSample(
            Vector3 liveGrip,
            Vector3 wristTarget,
            Vector3 localPalmOffset)
        {
            if (_apiLeverContactPostSolveLogged)
                return;

            _apiLeverContactSamplePending = true;
            _apiLeverContactSampleLiveGrip = liveGrip;
            _apiLeverContactSampleDesiredPalm =
                liveGrip + CCTVOperatorStation.LeverGripUp * ApiLeverGripPalmOffsetMeters;
            _apiLeverContactSampleWristTarget = wristTarget;
            _apiLeverContactSampleLocalPalmOffset = localPalmOffset;
        }

        private void LogApiLeverContactPostSolveSample()
        {
            if (!_apiLeverContactSamplePending || _apiLeverContactPostSolveLogged)
                return;

            ManualArmIkChain chain = _manualLeftArmIk;
            Transform hand = chain != null ? chain.Tip : null;
            if (hand == null || chain.LastSolvedFrame != Time.frameCount)
                return;

            _apiLeverContactSamplePending = false;
            _apiLeverContactPostSolveLogged = true;
            Vector3 solvedPalm = hand.position +
                hand.rotation * _apiLeverContactSampleLocalPalmOffset;
            SurveillanceBootstrap.Log?.LogMessage(
                $"[LethalCCTV][LeverContact] control(post-solve) " +
                $"liveGrip={FormatTraceVector(_apiLeverContactSampleLiveGrip)} " +
                $"desiredPalm={FormatTraceVector(_apiLeverContactSampleDesiredPalm)} " +
                $"solvedPalm={FormatTraceVector(solvedPalm)} " +
                $"wristTarget={FormatTraceVector(_apiLeverContactSampleWristTarget)} " +
                $"solvedWrist={FormatTraceVector(hand.position)} " +
                $"palmToDesired={Vector3.Distance(solvedPalm, _apiLeverContactSampleDesiredPalm):F3}m " +
                $"palmToGrip={Vector3.Distance(solvedPalm, _apiLeverContactSampleLiveGrip):F3}m " +
                $"wristToTarget={chain.LastTipTargetDistance:F3}m " +
                $"rootToTarget={chain.LastRootTargetDistance:F3}m " +
                $"reach={chain.LastReach:F3}m.");
        }
    }
}
