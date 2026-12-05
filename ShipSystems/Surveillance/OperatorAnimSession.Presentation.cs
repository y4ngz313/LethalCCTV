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
        internal static void CaptureInteractionBeginPresentation(PlayerControllerB player)
        {
            // Pass B: Vanilla SpecialStation overlay tucks ScavengerModelArmsOnly naturally so
            // right arm hangs out of frustum; never collapse shoulder.R scale to 0.
            if (StationOverlayBridge.IsAvailable)
                return;
            AbortInteractionBeginPresentation(null, "interaction-begin-replaced");
            if (player == null)
                return;

            PlayerControllerB localPlayer = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (localPlayer != null && !ReferenceEquals(localPlayer, player))
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    "[LethalCCTV] Interaction-begin presentation capture rejected for a non-local player.");
                return;
            }

            var pending = new InteractionBeginPresentationState
            {
                Player = player,
            };

            CaptureInteractionBeginRightArmPresentation(pending);
            _interactionBeginPresentation =
                pending.RightShoulderCaptured
                    ? pending
                    : null;
        }

        internal static void AbortInteractionBeginPresentation(
            PlayerControllerB player,
            string reason)
        {
            InteractionBeginPresentationState pending = _interactionBeginPresentation;
            if (pending == null ||
                (player != null && !ReferenceEquals(player, pending.Player)))
            {
                return;
            }

            RestorePendingRightArmPresentation(pending, reason);
            _interactionBeginPresentation = null;
        }

        private static void CaptureInteractionBeginRightArmPresentation(
            InteractionBeginPresentationState pending)
        {
            Transform shoulder = ResolveLocalFirstPersonRightShoulder(pending.Player);
            if (shoulder == null)
                return;

            pending.RightShoulder = shoulder;
            pending.RightShoulderScale = shoulder.localScale;
            pending.RightShoulderCaptured = true;
            SurveillanceBootstrap.Log?.LogInfo(
                "[LethalCCTV][RightArmHide] cached local arms-only shoulder scale: " +
                $"shoulder={GetTransformPath(shoulder)} " +
                "verifiedUnderScavengerModelArmsOnly=True " +
                $"cachedLocalScale={FormatTraceVector(pending.RightShoulderScale)}.");

            if (!Y4NGZPlayerAnimationBridge.HideRightFirstPersonArmDuringEnterAndExit)
                return;

            shoulder.localScale = Vector3.one * PresentationHiddenScale;
            pending.RightShoulderHidden = true;
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][RightArmHide] frame={Time.frameCount} reason=interaction-begin " +
                $"cachedLocalScale={FormatTraceVector(pending.RightShoulderScale)} " +
                $"appliedLocalScale={FormatTraceVector(shoulder.localScale)}.");
        }

        private static Transform ResolveLocalFirstPersonRightShoulder(
            PlayerControllerB player)
        {
            Transform armsRoot = player != null ? player.localArmsTransform : null;
            if (armsRoot == null && player?.playerBodyAnimator != null)
                armsRoot = player.playerBodyAnimator.transform.Find("ScavengerModelArmsOnly");

            Transform shoulder = armsRoot != null
                ? armsRoot.Find("metarig/spine.003/shoulder.R") ??
                  FindChildRecursive(armsRoot, "shoulder.R")
                : null;
            bool verifiedUnderArmsOnly = shoulder != null &&
                HasAncestorOrSelfNamed(shoulder, "ScavengerModelArmsOnly");
            bool verifiedName = shoulder != null &&
                string.Equals(shoulder.name, "shoulder.R", StringComparison.Ordinal);
            if (verifiedUnderArmsOnly && verifiedName)
                return shoulder;

            SurveillanceBootstrap.Log?.LogWarning(
                "[LethalCCTV][RightArmHide] shoulder.R interaction-begin cache rejected: " +
                $"shoulder={GetTransformPath(shoulder)} " +
                $"armsOnlyRoot={GetTransformPath(armsRoot)} " +
                $"verifiedUnderScavengerModelArmsOnly={verifiedUnderArmsOnly} " +
                $"verifiedName={verifiedName}.");
            return null;
        }

        private static bool HasAncestorOrSelfNamed(Transform transform, string name)
        {
            for (Transform current = transform; current != null; current = current.parent)
            {
                if (string.Equals(current.name, name, StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static void RestorePendingRightArmPresentation(
            InteractionBeginPresentationState pending,
            string reason)
        {
            if (!pending.RightShoulderCaptured || pending.RightShoulder == null)
                return;

            pending.RightShoulder.localScale = pending.RightShoulderScale;
            if (pending.RightShoulderHidden)
            {
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][RightArmHide] frame={Time.frameCount} reason={reason} " +
                    $"cachedLocalScale={FormatTraceVector(pending.RightShoulderScale)} " +
                    $"appliedLocalScale={FormatTraceVector(pending.RightShoulder.localScale)}.");
            }
        }

        private bool TryAdoptInteractionBeginRightArmPresentation()
        {
            InteractionBeginPresentationState pending = _interactionBeginPresentation;
            if (!_isLocal || pending == null || !ReferenceEquals(pending.Player, Player) ||
                !pending.RightShoulderCaptured || pending.RightShoulder == null)
            {
                return false;
            }

            _rightArmPresentationShoulder = pending.RightShoulder;
            _rightArmPresentationCachedLocalScale = pending.RightShoulderScale;
            _rightArmPresentationScaleCaptured = true;
            _rightArmPresentationHidden = pending.RightShoulderHidden;
            pending.RightShoulder = null;
            pending.RightShoulderScale = Vector3.one;
            pending.RightShoulderCaptured = false;
            pending.RightShoulderHidden = false;
            ClearConsumedInteractionBeginPresentation(pending);
            return true;
        }

        /// <summary>
        /// Lifts the right-arm presentation hide across a Y4NGZInteractions API
        /// boundary and returns the transform that was lifted (null when nothing
        /// was collapsed). The API calls RigBuilder.Build() inside both
        /// TryStart and TryStop, and Build() permanently bakes world-space IK
        /// chain link lengths / target offsets from the CURRENT pose. It also
        /// takes a scoped first-person snapshot (local position/rotation/SCALE of
        /// the whole playerModelArmsMetarig subtree) inside TryStart and replays
        /// it inside TryStop. Running either while shoulder.R is collapsed to
        /// ~0.0001 bakes a degenerate right-arm ChainIK and re-applies scale≈0 on
        /// restore, leaving the right arm riding high in vanilla sprint after
        /// exit. The lift and its re-hide happen in the same frame, so the hide
        /// stays visually continuous.
        ///
        /// The collapse can live either on the session fields or - at the START
        /// boundary, which precedes <see cref="CaptureRightArmPresentationScale"/>
        /// adopting it - on the static interaction-begin pending state, so both
        /// sources are checked.
        /// </summary>
        private Transform LiftRightArmPresentationHideForApiBoundary(string reason)
        {
            Transform shoulder = null;
            Vector3 cachedLocalScale = Vector3.one;
            if (_rightArmPresentationHidden && _rightArmPresentationShoulder != null)
            {
                shoulder = _rightArmPresentationShoulder;
                cachedLocalScale = _rightArmPresentationCachedLocalScale;
            }
            else
            {
                InteractionBeginPresentationState pending = _interactionBeginPresentation;
                if (pending != null && pending.RightShoulderHidden &&
                    pending.RightShoulder != null &&
                    (Player == null || ReferenceEquals(pending.Player, Player)))
                {
                    shoulder = pending.RightShoulder;
                    cachedLocalScale = pending.RightShoulderScale;
                }
            }

            if (shoulder == null)
                return null;

            try
            {
                shoulder.localScale = cachedLocalScale;
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][RightArmHide] frame={Time.frameCount} reason={reason} " +
                    $"cachedLocalScale={FormatTraceVector(cachedLocalScale)} " +
                    $"appliedLocalScale={FormatTraceVector(shoulder.localScale)}.");
                return shoulder;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][RightArmHide] api boundary lift failed reason={reason}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Re-applies the right-arm presentation hide that
        /// <see cref="LiftRightArmPresentationHideForApiBoundary"/> lifted.
        /// </summary>
        private void ReapplyRightArmPresentationHideForApiBoundary(
            Transform shoulder,
            string reason)
        {
            if (shoulder == null)
                return;

            shoulder.localScale = Vector3.one * PresentationHiddenScale;
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][RightArmHide] frame={Time.frameCount} reason={reason} " +
                $"appliedLocalScale={FormatTraceVector(shoulder.localScale)}.");
        }

        private static void ClearConsumedInteractionBeginPresentation(
            InteractionBeginPresentationState pending)
        {
            if (ReferenceEquals(_interactionBeginPresentation, pending) &&
                !pending.RightShoulderCaptured)
            {
                _interactionBeginPresentation = null;
            }
        }

    }
}
