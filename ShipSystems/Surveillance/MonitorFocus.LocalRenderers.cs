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
        private static void LogLocalObstructorCallOnce(string operation, string reason)
        {
            string safeReason = string.IsNullOrWhiteSpace(reason) ? "unspecified" : reason;
            string key = operation + ":" + safeReason;
            if (!_localObstructorCallLogs.Add(key))
                return;

            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][ObstructorMask] call={operation} reason={safeReason} frame={Time.frameCount} " +
                $"hidden={_focusHiddenLocalRenderers.Count} forced={_focusForcedLocalRenderers.Count} " +
                $"visor=False apiHold={_holdLocalObstructorsForInteractionsApiRestore}.");
        }

        private static bool HasActiveLocalPlayerObstructors()
        {
            return _focusHiddenLocalRenderers.Count > 0 ||
                _focusForcedLocalRenderers.Count > 0;
        }

        /// <summary>
        /// True while the obstructor mask holds <paramref name="player"/>'s body renderer hidden.
        /// <paramref name="armsVisible"/> is true once the vanilla first-person arms were promoted
        /// to forced-visible (focus-view-begin) and false through the begin-window hold.
        /// <paramref name="enteredCrouching"/> is the pre-seat crouch posture captured before the
        /// station stood the player up. Read every frame by <see cref="FirstPersonViewCompat"/>.
        /// </summary>
        internal static bool TryGetLocalObstructorMaskArms(
            PlayerControllerB player,
            out bool armsVisible,
            out bool enteredCrouching)
        {
            armsVisible = false;
            enteredCrouching = false;
            if (player == null)
                return false;
            if (UseVanillaStationCamera && _focusedPlayer == player && (IsFocused || _focusViewExitPending))
            {
                armsVisible = true;
                enteredCrouching = _stationPlayerPoseSavedWasCrouching;
                return true;
            }
            if (_focusHiddenLocalRenderers.Count == 0)
                return false;
            if (FindRendererState(_focusHiddenLocalRenderers, player.thisPlayerModel) == null)
                return false;

            armsVisible = FindRendererState(_focusForcedLocalRenderers, player.thisPlayerModelArms) != null;
            enteredCrouching = _obstructorMaskEntryCrouching;
            return true;
        }

        private static void SuppressLocalPlayerObstructors(PlayerControllerB player, string reason)
        {
            if (UseVanillaStationCamera)
            {
                // Vanilla station animations keep localVisor and vanilla FP arms completely untouched,
                // while still suppressing non-arm head/body cosmetics attached under playerBodyAnimator
                // (e.g. MoreCompany hats/goggles) so turning CameraContainer during Radar Glance never
                // clips into a player-worn cosmetic on a camera-visible layer.
                SuppressVanillaStationHeadCosmetics(player, reason);
                LethalPhonesCompat.SuppressLocalPhone(player, reason);
                return;
            }
            if (string.Equals(reason, "focus-view-begin", StringComparison.Ordinal) &&
                HasActiveLocalPlayerObstructors())
            {
                ReassertLocalPlayerObstructors();
                // LethalPhones parents the owner's phone under the
                // arms-only rig, so every one of its renderers reads as a
                // "real first-person arm renderer" and is deliberately kept
                // visible by the sweep below. It is suppressed through the
                // mod's own local-visual setter instead.
                LethalPhonesCompat.SuppressLocalPhone(player, reason);
                LogLocalObstructorCallOnce("suppress", reason);
                return;
            }

            RestoreLocalPlayerObstructors("suppress-preclear:" + reason, stopCameraStabilizer: false);
            if (player == null)
            {
                LogLocalObstructorCallOnce("suppress", reason);
                return;
            }

            _obstructorMaskEntryCrouching =
                (_stationPoseSettleActive && _stationPoseSettleSnapshot.Valid && ReferenceEquals(_stationPoseSettleSnapshot.Player, player))
                    ? _stationPoseSettleSnapshot.WasCrouching
                    : (_stationPlayerPoseLockActive && ReferenceEquals(_stationPlayerPosePlayer, player)
                        ? _stationPlayerPoseSavedWasCrouching
                        : player.isCrouching);

            // Visibility suppression is deliberately independent from arming the
            // camera-relative first-person presentation. Pose settle starts before
            // the focus camera/root state exists, so it may hide obstructors and
            // the visor but must not create a half-armed renderer state.
            bool showRealFirstPersonArms = ShouldShowRealLocalFirstPersonArms(player, out string armsDetails);
            // Ghost arm: during pose settle the render-pin
            // holds the rendered camera at the walk-up pose while the body
            // already stands at the station, so an enabled arms-only model is
            // seen from ~1m outside itself as a detached floating arm. Until
            // the enter camera path owns the frame, keep the real FP arms in
            // the hidden set too; ArmLocalFirstPersonArmsPresentation promotes
            // them to forced-visible at focus-view-begin (same frame the API
            // session pin and left-hand ramp-in take the bones).
            bool holdRealArmsHiddenForBeginWindow =
                showRealFirstPersonArms && !_physicalFocusViewActive;
            AddLocalObstructorRenderer(player, player.thisPlayerModel);
            AddLocalObstructorRenderer(player, player.thisPlayerModelLOD1);
            AddLocalObstructorRenderer(player, player.thisPlayerModelLOD2);
            if (!showRealFirstPersonArms || holdRealArmsHiddenForBeginWindow)
                AddLocalObstructorRenderer(player, player.thisPlayerModelArms);

            if (player.playerBodyAnimator != null)
            {
                Renderer[] renderers = player.playerBodyAnimator.GetComponentsInChildren<Renderer>(includeInactive: true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    if (!showRealFirstPersonArms ||
                        holdRealArmsHiddenForBeginWindow ||
                        !IsRealLocalFirstPersonArmRenderer(player, renderers[i]))
                    {
                        AddLocalObstructorRenderer(player, renderers[i]);
                    }
                }
            }

            LogLocalFirstPersonArmsState(
                showRealFirstPersonArms,
                holdRealArmsHiddenForBeginWindow
                    ? armsDetails + " [held hidden until the enter path owns the frame]"
                    : armsDetails);

            // Soft-dep obstructor: third-party viewmodels attached to the
            // arms-only rig are invisible to the sweep above by design. They are
            // registered here so the same suppress/reassert/restore lifecycle
            // owns them and every exit path restores them.
            LethalPhonesCompat.SuppressLocalPhone(player, reason);

            LogLocalObstructorCallOnce("suppress", reason);
        }

        private static void SuppressVanillaStationHeadCosmetics(PlayerControllerB player, string reason)
        {
            if (player == null || player.playerBodyAnimator == null)
                return;

            if (HasActiveLocalPlayerObstructors())
            {
                ReassertLocalPlayerObstructors();
                return;
            }

            // Keep the vanilla player body (thisPlayerModel / LOD1 / LOD2 and any layer-23
            // renderers already excluded from gameplayCamera.cullingMask) completely intact so
            // third-person, director, and spectator views still render the full seated body.
            // Only suppress non-arm head cosmetics on camera-visible layers (e.g. MoreCompany
            // hats/goggles) so turning CameraContainer during Radar Glance cannot clip into them.
            int cameraMask = player.gameplayCamera != null ? player.gameplayCamera.cullingMask : 0;
            Renderer[] renderers = player.playerBodyAnimator.GetComponentsInChildren<Renderer>(includeInactive: true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r == null || IsRealLocalFirstPersonArmRenderer(player, r))
                    continue;
                if (r == player.thisPlayerModel ||
                    r == player.thisPlayerModelLOD1 ||
                    r == player.thisPlayerModelLOD2)
                    continue;
                if (cameraMask != 0 && (cameraMask & (1 << r.gameObject.layer)) == 0)
                    continue;
                AddLocalObstructorRenderer(player, r);
            }

            LogLocalObstructorCallOnce("suppress-cosmetics", reason);
        }

        private static void ArmLocalFirstPersonArmsPresentation(PlayerControllerB player)
        {
            // Pass B PlayableOverlay clips animate ScavengerModelArmsOnly directly; registering it
            // in _focusForcedLocalRenderers pins ScavengerModelArmsOnly.localPosition to (0,0,0)
            // every frame via ReassertLocalPlayerObstructors -> ApplyFirstPersonArmsOffset and
            // forces thisPlayerModelArms visible even in third-person/director cameras.
            if (UseVanillaStationCamera)
                return;
            if (!ShouldShowRealLocalFirstPersonArms(player, out _))
                return;

            // This runs after CaptureFirstPersonArmsCameraPose and is not folded
            // into the idempotent visibility branch above. It therefore builds
            // (or repairs) the LocalRendererState even when settle already hid
            // the body/visor before focus-view-begin.
            ForceLocalRendererVisible(player, player.thisPlayerModelArms);
            if (player.playerBodyAnimator == null)
                return;

            Renderer[] renderers = player.playerBodyAnimator.GetComponentsInChildren<Renderer>(includeInactive: true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (IsRealLocalFirstPersonArmRenderer(player, renderers[i]))
                    ForceLocalRendererVisible(player, renderers[i]);
            }
        }

        internal static void RefreshLocalOperatorFirstPersonVisibility()
        {
            if (!IsFocused || _focusedPlayer == null)
                return;

            SuppressLocalPlayerObstructors(_focusedPlayer, "visibility-refresh");
            if (!UseVanillaStationCamera)
                ArmLocalFirstPersonArmsPresentation(_focusedPlayer);
        }

        private static bool ShouldShowRealLocalFirstPersonArms(PlayerControllerB player, out string details)
        {
            details = "disabled";
            if (!Y4NGZPlayerAnimationBridge.ShouldShowAuthoredFirstPersonArms)
                return false;
            if (player == null)
            {
                details = "player-null";
                return false;
            }

            Renderer arms = player.thisPlayerModelArms;
            if (!IsUsableLocalFirstPersonArmsRenderer(arms, out string reason))
            {
                details = reason;
                return false;
            }

            details =
                $"renderer='{arms.name}', path='{GetTransformPath(arms.transform)}', " +
                $"mesh='{GetRendererMeshName(arms)}', materials={GetRendererMaterialCount(arms)}";
            return true;
        }

        private static bool IsUsableLocalFirstPersonArmsRenderer(Renderer renderer, out string reason)
        {
            if (renderer == null)
            {
                reason = "thisPlayerModelArms-null";
                return false;
            }
            if (renderer.gameObject == null)
            {
                reason = "thisPlayerModelArms-gameObject-null";
                return false;
            }
            if (renderer.sharedMaterials == null || renderer.sharedMaterials.Length == 0)
            {
                reason = "thisPlayerModelArms-has-no-materials";
                return false;
            }

            reason = "ok";
            return true;
        }

        private static bool IsRealLocalFirstPersonArmRenderer(PlayerControllerB player, Renderer renderer)
        {
            if (player == null || renderer == null)
                return false;
            if (renderer == player.thisPlayerModelArms)
                return true;

            string path = GetTransformPath(renderer.transform);
            return path.IndexOf("ScavengerModelArmsOnly", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void LogLocalFirstPersonArmsState(bool active, string details)
        {
            if (!active || _localFirstPersonArmsActiveLogged)
                return;

            _localFirstPersonArmsActiveLogged = true;
            SurveillanceBootstrap.Log?.LogInfo(
                "[LethalCCTV] Local first-person CCTV arms active with real vanilla renderer only: " +
                details + ".");
        }

        private static void ApplyFirstPersonArmsOffsetToForcedRenderers()
        {
            if (!Y4NGZPlayerAnimationBridge.ShouldUseLegacyFirstPersonArmsPresentation)
                return;

            for (int i = 0; i < _focusForcedLocalRenderers.Count; i++)
                ApplyFirstPersonArmsOffset(_focusForcedLocalRenderers[i]);
        }

        private static void CaptureFirstPersonArmsCameraPose(PlayerControllerB player)
        {
            ResetFirstPersonArmsCameraPose();
            if (player == null || _physicalFocusCameraTransform == null)
                return;

            // Presentation is derived per frame from the live animator root
            // pose and the camera's offset from the vanilla head pose, so no
            // relative pose is frozen here; a raw camera-relative capture at
            // entry would bake the entry look pitch and a mid-setup camera pose
            // into every subsequent frame.
            _firstPersonArmsCameraPoseRoot =
                ResolveFirstPersonArmsOffsetRoot(player, player.thisPlayerModelArms);
            _firstPersonArmsCameraPoseCaptured = true;
            SurveillanceBootstrap.Log?.LogInfo(
                "[LethalCCTV] First-person arms head-frame presentation armed: " +
                $"root='{(_firstPersonArmsCameraPoseRoot != null ? GetTransformPath(_firstPersonArmsCameraPoseRoot) : "<deferred to forced renderer>")}', " +
                $"headWorldPos={FormatDebugVector(_priorFocusCameraWorldPosition)}, " +
                $"headWorldEuler={FormatDebugVector(_priorFocusCameraWorldRotation.eulerAngles)}.");
        }

        private static void ResetFirstPersonArmsCameraPose()
        {
            _firstPersonArmsCameraPoseCaptured = false;
            _firstPersonArmsCameraPoseRoot = null;
            _firstPersonArmsCameraFollowLogged = false;
            _firstPersonArmsPresentationFrame = -1;
            _firstPersonArmsPresentationRoot = null;
            _firstPersonArmsPresentationAnimPosition = Vector3.zero;
            _firstPersonArmsPresentationAnimRotation = Quaternion.identity;
        }

        // Vanilla head pose for this focus session: the seated body is
        // pose-locked at the station for the whole session, so the camera
        // world pose frozen at focus start (before the focus animation moves
        // the camera) stays the head truth. The camera's parent cannot be
        // used to re-derive it live — the parent itself moves during focus,
        // so parent-relative reconstruction drifts metres off the head.
        private static bool TryGetVanillaFocusHeadPose(out Vector3 position, out Quaternion rotation)
        {
            position = _priorFocusCameraWorldPosition;
            rotation = _priorFocusCameraWorldRotation;
            return _physicalFocusViewActive;
        }

        private static Quaternion FlattenToYaw(Quaternion rotation)
        {
            Vector3 forward = rotation * Vector3.forward;
            forward.y = 0f;
            if (forward.sqrMagnitude < 0.0001f)
            {
                forward = rotation * Vector3.up;
                forward.y = 0f;
            }
            if (forward.sqrMagnitude < 0.0001f)
                return Quaternion.identity;
            return Quaternion.LookRotation(forward.normalized, Vector3.up);
        }

        private static void ApplyFirstPersonArmsOffset(LocalRendererState state)
        {
            if (state == null || !state.ApplyFirstPersonArmsOffset || state.OffsetTransform == null)
                return;

            if (_firstPersonArmsCameraPoseCaptured &&
                _physicalFocusCameraTransform != null &&
                (_firstPersonArmsCameraPoseRoot == null ||
                 state.OffsetTransform == _firstPersonArmsCameraPoseRoot) &&
                TryGetVanillaFocusHeadPose(out Vector3 headPosition, out Quaternion headRotation))
            {
                Transform camera = _physicalFocusCameraTransform;
                Transform root = state.OffsetTransform;

                // The animator rewrites this root every frame before
                // LateUpdate, so the current pose is the body-anchored
                // truth — unless the glue already ran this frame, in
                // which case reuse the stashed animator pose instead of
                // re-reading our own write.
                Vector3 animPosition;
                Quaternion animRotation;
                if (_firstPersonArmsPresentationFrame == Time.frameCount &&
                    _firstPersonArmsPresentationRoot == root)
                {
                    animPosition = _firstPersonArmsPresentationAnimPosition;
                    animRotation = _firstPersonArmsPresentationAnimRotation;
                }
                else
                {
                    animPosition = root.position;
                    animRotation = root.rotation;
                }

                // Yaw-only glue: the arms translate with the camera and
                // turn with its yaw, but stay level like the vanilla
                // body-anchored arms when the view pitches. When the
                // camera sits at the vanilla head pose this is exactly
                // the animator pose.
                Quaternion cameraYaw = FlattenToYaw(camera.rotation);
                Quaternion yawDelta = cameraYaw * Quaternion.Inverse(FlattenToYaw(headRotation));
                Vector3 finalPosition = camera.position +
                    yawDelta * (animPosition - headPosition);
                Quaternion finalRotation = yawDelta * animRotation;

                root.SetPositionAndRotation(finalPosition, finalRotation);
                _firstPersonArmsPresentationFrame = Time.frameCount;
                _firstPersonArmsPresentationRoot = root;
                _firstPersonArmsPresentationAnimPosition = animPosition;
                _firstPersonArmsPresentationAnimRotation = animRotation;

                if (!_firstPersonArmsCameraFollowLogged)
                {
                    _firstPersonArmsCameraFollowLogged = true;
                    SurveillanceBootstrap.Log?.LogInfo(
                        "[LethalCCTV] Camera-relative first-person arms follow active " +
                        $"(head-frame yaw glue) anim={FormatDebugVector(animPosition)} final={FormatDebugVector(finalPosition)}.");
                }
                return;
            }

            state.OffsetTransform.localPosition = state.OffsetLocalPosition;
        }

        private static string GetRendererMeshName(Renderer renderer)
        {
            if (renderer is SkinnedMeshRenderer skinned)
                return skinned.sharedMesh != null ? skinned.sharedMesh.name : "<none>";

            MeshFilter filter = renderer != null ? renderer.GetComponent<MeshFilter>() : null;
            return filter != null && filter.sharedMesh != null ? filter.sharedMesh.name : "<none>";
        }

        private static int GetRendererMaterialCount(Renderer renderer)
        {
            Material[] materials = renderer != null ? renderer.sharedMaterials : null;
            return materials != null ? materials.Length : 0;
        }

        private static void AddLocalObstructorRenderer(PlayerControllerB player, Renderer renderer)
        {
            if (renderer == null) return;
            // First Person View parents player.localVisor under the gameplay camera, which is
            // below playerBodyAnimator, so the body sweep picks the visor glass up. The visor is
            // never an obstructor: hiding it was captured with FPV's glass copies.
            if (IsLocalVisorRenderer(player, renderer)) return;
            // Dedicated interaction viewmodels are parented below the gameplay camera, which is
            // itself below playerBodyAnimator. The broad player-body renderer sweep above therefore
            // sees them as player obstructors unless they are explicitly excluded. The generic
            // presenter owns their visibility for the lifetime of the interaction.
            if (IsDedicatedLocalViewmodelRenderer(renderer)) return;
            if (IsRendererTracked(_focusForcedLocalRenderers, renderer)) return;

            if (IsRendererTracked(_focusHiddenLocalRenderers, renderer)) return;

            _focusHiddenLocalRenderers.Add(CaptureRendererState(renderer));

            renderer.enabled = false;
            renderer.forceRenderingOff = true;
        }

        private static bool IsLocalVisorRenderer(PlayerControllerB player, Renderer renderer)
        {
            Transform visor = player != null ? player.localVisor : null;
            return visor != null && renderer.transform.IsChildOf(visor);
        }

        private static bool IsDedicatedLocalViewmodelRenderer(Renderer renderer)
        {
            Transform current = renderer != null ? renderer.transform : null;
            while (current != null)
            {
                if (current.name.StartsWith("Y4NGZ_Viewmodel_", StringComparison.Ordinal))
                    return true;
                current = current.parent;
            }
            return false;
        }

        private static void ForceLocalRendererVisible(PlayerControllerB player, Renderer renderer)
        {
            if (renderer == null) return;

            LocalRendererState state = FindRendererState(_focusForcedLocalRenderers, renderer);
            LocalRendererState hiddenState = FindRendererState(_focusHiddenLocalRenderers, renderer);
            if (hiddenState != null)
            {
                // Begin-window arms hide: the settle put the
                // real FP arms in the hidden set; arming moves the ORIGINAL
                // captured state into the forced list so the eventual restore
                // still replays the true pre-focus renderer state. Re-capturing
                // here would record enabled=false as the restore state and leave the
                // arms invisible for the whole session.
                _focusHiddenLocalRenderers.Remove(hiddenState);
                if (state == null)
                {
                    state = hiddenState;
                    _focusForcedLocalRenderers.Add(state);
                }
            }
            if (state == null)
            {
                state = CaptureRendererState(renderer);
                _focusForcedLocalRenderers.Add(state);
            }

            Transform offsetRoot = ResolveFirstPersonArmsOffsetRoot(player, renderer);
            if (offsetRoot != null &&
                (!state.ApplyFirstPersonArmsOffset || state.OffsetTransform != offsetRoot) &&
                !IsFirstPersonArmsOffsetRootTracked(offsetRoot))
            {
                state.ApplyFirstPersonArmsOffset = true;
                state.OffsetTransform = offsetRoot;
                state.OffsetLocalPosition = offsetRoot.localPosition;
                state.OffsetLocalRotation = offsetRoot.localRotation;
                SurveillanceBootstrap.Log?.LogInfo(
                    "[LethalCCTV] First-person CCTV arms offset target: " +
                    $"root='{GetTransformPath(offsetRoot)}', renderer='{GetTransformPath(renderer.transform)}'.");
            }

            renderer.enabled = true;
            ApplyFirstPersonArmsOffset(state);
        }

        private static LocalRendererState FindRendererState(
            List<LocalRendererState> states,
            Renderer renderer)
        {
            if (states == null || renderer == null)
                return null;
            for (int i = 0; i < states.Count; i++)
            {
                if (states[i]?.Renderer == renderer)
                    return states[i];
            }
            return null;
        }

        private static LocalRendererState CaptureRendererState(Renderer renderer)
        {
            var state = new LocalRendererState
            {
                Renderer = renderer,
                WasEnabled = renderer != null && renderer.enabled,
                ShadowCastingMode = renderer != null ? renderer.shadowCastingMode : ShadowCastingMode.Off,
                Transform = renderer != null ? renderer.transform : null,
            };

            if (renderer != null)
            {
                state.ReceiveShadows = renderer.receiveShadows;
                state.ForceRenderingOff = renderer.forceRenderingOff;
                state.AllowOcclusionWhenDynamic = renderer.allowOcclusionWhenDynamic;
                state.LocalPosition = renderer.transform.localPosition;
            }

            SkinnedMeshRenderer skinned = renderer as SkinnedMeshRenderer;
            if (skinned != null)
            {
                state.HasUpdateWhenOffscreen = true;
                state.UpdateWhenOffscreen = skinned.updateWhenOffscreen;
            }

            return state;
        }

        private static void RestoreRendererState(LocalRendererState state)
        {
            if (state?.Renderer == null) return;

            Renderer renderer = state.Renderer;
            if (state.ApplyFirstPersonArmsOffset && state.OffsetTransform != null)
            {
                state.OffsetTransform.localPosition = state.OffsetLocalPosition;
                state.OffsetTransform.localRotation = state.OffsetLocalRotation;
            }
            renderer.enabled = state.WasEnabled;
            renderer.shadowCastingMode = state.ShadowCastingMode;
            renderer.receiveShadows = state.ReceiveShadows;
            renderer.forceRenderingOff = state.ForceRenderingOff;
            renderer.allowOcclusionWhenDynamic = state.AllowOcclusionWhenDynamic;
            // Materials are never captured or written back: First Person View
            // parents the visor under the gameplay camera and destroys its glass
            // copies on restore, so a replayed material array held destroyed
            // materials and drew the whole view magenta.

            if (state.HasUpdateWhenOffscreen && renderer is SkinnedMeshRenderer skinned)
            {
                skinned.updateWhenOffscreen = state.UpdateWhenOffscreen;
            }
        }

        private static bool IsRendererTracked(List<LocalRendererState> states, Renderer renderer)
        {
            if (states == null || renderer == null) return false;
            for (int i = 0; i < states.Count; i++)
            {
                if (states[i].Renderer == renderer)
                    return true;
            }
            return false;
        }

        private static Transform ResolveFirstPersonArmsOffsetRoot(PlayerControllerB player, Renderer renderer)
        {
            if (!IsRealLocalFirstPersonArmRenderer(player, renderer))
                return null;

            Transform current = renderer != null ? renderer.transform : null;
            while (current != null)
            {
                if (string.Equals(current.name, "ScavengerModelArmsOnly", StringComparison.OrdinalIgnoreCase))
                    return current;
                current = current.parent;
            }

            Renderer armsRenderer = player != null ? player.thisPlayerModelArms : null;
            current = armsRenderer != null ? armsRenderer.transform : null;
            while (current != null)
            {
                if (string.Equals(current.name, "ScavengerModelArmsOnly", StringComparison.OrdinalIgnoreCase))
                    return current;
                current = current.parent;
            }

            return renderer != null ? renderer.transform : null;
        }

        private static bool IsFirstPersonArmsOffsetRootTracked(Transform root)
        {
            if (root == null)
                return true;

            for (int i = 0; i < _focusForcedLocalRenderers.Count; i++)
            {
                LocalRendererState state = _focusForcedLocalRenderers[i];
                if (state != null && state.ApplyFirstPersonArmsOffset && state.OffsetTransform == root)
                    return true;
            }

            return false;
        }

        private static string GetTransformPath(Transform transform)
        {
            if (transform == null) return string.Empty;
            string path = transform.name ?? string.Empty;
            Transform current = transform.parent;
            int depth = 0;
            while (current != null && depth++ < 24)
            {
                path = (current.name ?? string.Empty) + "/" + path;
                current = current.parent;
            }
            return path;
        }

        private static string FormatDebugVector(Vector3 value)
        {
            return $"({value.x:F2},{value.y:F2},{value.z:F2})";
        }

        internal static void RestoreLocalPlayerVisualStateAtControllerRestore()
        {
            int activeHidden = _focusHiddenLocalRenderers.Count;
            int activeForced = _focusForcedLocalRenderers.Count;
            RestoreLocalPlayerObstructors("controller-restore");

            SurveillanceBootstrap.Log?.LogInfo(
                "[LethalCCTV][ExitVisualRestore] Controller-restore visual state applied: " +
                $"activeObstructors={activeHidden}, activeForced={activeForced}, retainedVisor=False.");
        }

        internal static bool TryGetFirstPersonArmsFocusStartRootPose(
            Transform root,
            out Vector3 localPosition,
            out Quaternion localRotation)
        {
            localPosition = Vector3.zero;
            localRotation = Quaternion.identity;
            if (root == null)
                return false;

            for (int i = 0; i < _focusForcedLocalRenderers.Count; i++)
            {
                LocalRendererState state = _focusForcedLocalRenderers[i];
                if (state == null || !state.ApplyFirstPersonArmsOffset || state.OffsetTransform != root)
                    continue;
                localPosition = state.OffsetLocalPosition;
                localRotation = state.OffsetLocalRotation;
                return true;
            }

            return false;
        }

        // Bodycam mods, animation bridges, and vanilla paths re-enable player
        // renderers mid-focus, which shows up as the mask/body flickering into the
        // focus view. Re-asserting the saved states is a handful of bool compares
        // per frame — cheap insurance against every third-party writer.
        private static void ReassertLocalPlayerObstructors()
        {
            for (int i = 0; i < _focusHiddenLocalRenderers.Count; i++)
            {
                LocalRendererState state = _focusHiddenLocalRenderers[i];
                if (state?.Renderer == null) continue;
                if (state.Renderer.enabled) state.Renderer.enabled = false;
                if (!state.Renderer.forceRenderingOff) state.Renderer.forceRenderingOff = true;
            }

            for (int i = 0; i < _focusForcedLocalRenderers.Count; i++)
            {
                LocalRendererState state = _focusForcedLocalRenderers[i];
                if (state?.Renderer == null) continue;
                if (!state.Renderer.enabled) state.Renderer.enabled = true;
                ApplyFirstPersonArmsOffset(state);
            }

            // LethalPhones re-shows the phone from its own per-frame input
            // handling whenever the owner toggles it, so the hidden state has to
            // be re-asserted alongside the vanilla obstructors.
            LethalPhonesCompat.ReassertLocalPhoneSuppression();
        }

        private static void RestoreLocalPlayerObstructors(string reason, bool stopCameraStabilizer = true)
        {
            // Stop the camera-container stabilizer before clearing the obstructor mask so
            // First Person View resumes with no competing LateUpdate position writes.
            if (stopCameraStabilizer)
                StopStationCameraPositionStabilizer();
            LogLocalObstructorCallOnce("restore", reason);
            LethalPhonesCompat.RestoreLocalPhone(reason);

            for (int i = 0; i < _focusHiddenLocalRenderers.Count; i++)
            {
                LocalRendererState state = _focusHiddenLocalRenderers[i];
                RestoreRendererState(state);
            }
            _focusHiddenLocalRenderers.Clear();

            for (int i = 0; i < _focusForcedLocalRenderers.Count; i++)
            {
                LocalRendererState state = _focusForcedLocalRenderers[i];
                RestoreRendererState(state);
            }
            _focusForcedLocalRenderers.Clear();

            _holdLocalObstructorsForInteractionsApiRestore = false;
            _obstructorMaskEntryCrouching = false;
        }

        internal static void ReleaseLocalPlayerObstructorsAfterInteractionsApiRestore(
            PlayerControllerB player,
            string reason)
        {
            StopStationCameraPositionStabilizer();
            bool hadSuppression = _holdLocalObstructorsForInteractionsApiRestore ||
                HasActiveLocalPlayerObstructors();
            RestoreLocalPlayerObstructors("interactions-api-restored:" + reason);
            if (hadSuppression)
            {
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] obstructor suppression released reason={reason}.");
            }
        }

        // Only reached while the Interactions API restore hold is armed
        // (MonitorFocus.StationCamera); nothing else arms this tick.
        private static void TickPendingLocalObstructorRestore()
        {
            if (_holdLocalObstructorsForInteractionsApiRestore)
                ReassertLocalPlayerObstructors();
        }
    }
}
