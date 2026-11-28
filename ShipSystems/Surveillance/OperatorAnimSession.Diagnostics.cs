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
        private string BuildManualIkTrace()
        {
            return
                $"[ManualIK] config:{Y4NGZPlayerAnimationBridge.UseManualFirstPersonArmIk}/" +
                $"L:{DescribeManualIkChainTrace(_manualLeftArmIk)}/" +
                $"R:{DescribeManualIkChainTrace(_manualRightArmIk)}";
        }

        private static string DescribeManualIkChainTrace(ManualArmIkChain chain)
        {
            if (chain == null)
                return "<missing>";
            string distance = chain.LastTipTargetDistance >= 0f
                ? chain.LastTipTargetDistance.ToString("0.0000") + "m"
                : "<not-solved>";
            string rootTargetDistance = chain.LastRootTargetDistance >= 0f
                ? chain.LastRootTargetDistance.ToString("0.000") + "m"
                : "<not-solved>";
            string reach = chain.LastReach >= 0f
                ? chain.LastReach.ToString("0.000") + "m"
                : "<not-solved>";
            return
                $"tip-target:{distance}@frame:{chain.LastSolvedFrame}" +
                $"/root:{FormatTraceVector(chain.LastRootPosition)}" +
                $"/rootTarget:{rootTargetDistance}" +
                $"/reach:{reach}" +
                $"/fresh:{chain.LastSolvedFrame == Time.frameCount}" +
                $"/pole:{chain.LastPoleHint}";
        }

        private static string FormatTraceVector(Vector3 value)
        {
            return $"({value.x:0.000},{value.y:0.000},{value.z:0.000})";
        }

        private Transform ResolveFirstPersonRightHandTarget()
        {
            if (_firstPersonRightHandTarget != null)
                return _firstPersonRightHandTarget;

            Transform root = _animator != null ? _animator.transform : null;
            _firstPersonRightHandTarget = FindChildRecursive(root, "ArmsRightArm_target");
            if (_firstPersonRightHandTarget == null && !_firstPersonRightHandTargetMissingLogged)
            {
                _firstPersonRightHandTargetMissingLogged = true;
                SurveillanceBootstrap.Log?.LogWarning(
                    "[LethalCCTV] First-person right-hand tuning target not found: ArmsRightArm_target.");
            }
            else if (_firstPersonRightHandTarget != null)
            {
                SurveillanceBootstrap.Log?.LogInfo(
                    "[LethalCCTV] First-person right-hand tuning target resolved: " +
                    GetTransformPath(_firstPersonRightHandTarget));
            }

            return _firstPersonRightHandTarget;
        }

        private Transform ResolveFirstPersonLeftHandTarget()
        {
            if (_firstPersonLeftHandTarget != null)
                return _firstPersonLeftHandTarget;

            Transform root = _animator != null ? _animator.transform : null;
            _firstPersonLeftHandTarget = FindChildRecursive(root, "ArmsLeftArm_target");
            if (_firstPersonLeftHandTarget == null && !_firstPersonLeftHandTargetMissingLogged)
            {
                _firstPersonLeftHandTargetMissingLogged = true;
                SurveillanceBootstrap.Log?.LogWarning(
                    "[LethalCCTV] First-person left-hand tuning target not found: ArmsLeftArm_target.");
            }
            else if (_firstPersonLeftHandTarget != null)
            {
                SurveillanceBootstrap.Log?.LogInfo(
                    "[LethalCCTV] First-person left-hand tuning target resolved: " +
                    GetTransformPath(_firstPersonLeftHandTarget));
            }

            return _firstPersonLeftHandTarget;
        }

    }
}
