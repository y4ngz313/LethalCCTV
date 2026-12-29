using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Interop;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Reflection-only bridge to <c>Y4NGZInteractions</c>'s non-swapping <c>PlayableOverlay</c> +
    /// <c>SpecialStationOptions</c> API, backed by the lightweight clip-only bundle
    /// <c>y4ngz-station-animations.animationbundle</c>.
    ///
    /// Used by both CCTV Operator Station and Mainframe Terminal so both stations play unified
    /// vanilla-format clips (CameraContainer + ScavengerModelArmsOnly + full TP skeleton) with
    /// zero controller swaps, zero RigBuilder rebuilds, zero detached gameplayCamera splines, and
    /// full compatibility with emote mods, Better Armory weapons, and First-Person View.
    /// </summary>
    internal static class StationOverlayBridge
    {
        internal const string BundleFileName = "y4ngz-station-animations.animationbundle";

        // CCTV layer indices matching the Clips[] array passed to TryStartCctvStation
        internal const int CctvLayerEnter = 0;
        internal const int CctvLayerIdle = 1;
        internal const int CctvLayerJoyXPos = 2;
        internal const int CctvLayerJoyXNeg = 3;
        internal const int CctvLayerJoyYPos = 4;
        internal const int CctvLayerJoyYNeg = 5;
        internal const int CctvLayerButtonTap = 6;
        internal const int CctvLayerRadarGlance = 7;

        internal const float CctvEnterDurationSeconds = 1.00f;
        internal const float CctvPressContactSeconds = 0.37f;
        internal const float CctvButtonTapDurationSeconds = StationPose.TapDuration;
        internal const float CctvExitDurationSeconds = 0.45f;

        // Mainframe layer indices matching the Clips[] array passed to TryStartMainframeStation
        internal const int MainframeLayerEnter = 0;
        internal const int MainframeLayerIdle = 1;
        internal const int MainframeLayerTyping = 2;

        internal const float MainframeEnterDurationSeconds = 1.15f;
        internal const float MainframeExitDurationSeconds = 0.40f;

        private const string ApiNamespace = "Y4NGZInteractions.InteractionAnimationApi.";

        private static bool _apiChecked;
        private static bool _apiReady;
        private static Type _apiType;
        private static Type _playClipOptionsType;
        private static Type _specialStationOptionsType;
        private static Type _bodyMaskType;
        private static Type _priorityType;
        private static Type _conflictPolicyType;
        private static Type _handleType;
        private static Type _stopReasonType;
        private static MethodInfo _tryPlayClip;
        private static MethodInfo _tryBeginExit;
        private static MethodInfo _tryStop;
        private static MethodInfo _isActive;
        private static MethodInfo _trySetLayerWeight;
        // Weights each running session already has: most stay at 0 or 1 and are asked for every frame.
        private static readonly ConditionalWeakTable<object, Dictionary<int, float>> _sentWeights =
            new ConditionalWeakTable<object, Dictionary<int, float>>();
        private static MethodInfo _trySetLayerTime;
        private static MethodInfo _trySetPlaybackSpeed;
        private static MethodInfo _tryRestartLayer;

        private static bool _bundleLoadAttempted;
        private static AssetBundle _bundle;

        // CCTV clips
        private static AnimationClip _cctvEnter;
        private static AnimationClip _cctvIdle;
        private static AnimationClip _cctvJoyXPos;
        private static AnimationClip _cctvJoyXNeg;
        private static AnimationClip _cctvJoyYPos;
        private static AnimationClip _cctvJoyYNeg;
        private static AnimationClip _cctvButtonTap;
        private static AnimationClip _cctvRadarGlance;
        private static AnimationClip _cctvExit;

        // Mainframe clips
        private static AnimationClip _mfEnter;
        private static AnimationClip _mfIdle;
        private static AnimationClip _mfTyping;
        private static AnimationClip _mfExit;

        internal static bool IsAvailable => EnsureApi() && EnsureBundleLoaded() && _cctvEnter != null && _cctvIdle != null && _cctvExit != null;
        internal static bool IsMainframeAvailable => EnsureApi() && EnsureBundleLoaded() && _mfEnter != null && _mfIdle != null && _mfExit != null;
        internal static float CctvEnterClipLengthSeconds => _cctvEnter != null && _cctvEnter.length > 0.01f ? _cctvEnter.length : 1.25f;
        internal static float CctvExitClipLengthSeconds => _cctvExit != null && _cctvExit.length > 0.01f ? _cctvExit.length : 0.42f;

        internal static void Shutdown()
        {
            if (_bundle != null)
            {
                try { _bundle.Unload(false); } catch { }
                _bundle = null;
            }
            _bundleLoadAttempted = false;
            _cctvEnter = _cctvIdle = _cctvJoyXPos = _cctvJoyXNeg = _cctvJoyYPos = _cctvJoyYNeg = _cctvButtonTap = _cctvRadarGlance = _cctvExit = null;
            _mfEnter = _mfIdle = _mfTyping = _mfExit = null;
            _apiChecked = false;
            _apiReady = false;
        }

        internal static bool TryStartCctvStation(
            PlayerControllerB player,
            Transform anchorTransform,
            out object handle,
            out string reason)
        {
            handle = null;
            reason = string.Empty;
            if (player == null)
            {
                reason = "player_missing";
                return false;
            }
            if (!EnsureApi())
            {
                reason = "interactions_special_station_api_missing";
                return false;
            }
            if (!EnsureBundleLoaded() || _cctvEnter == null || _cctvIdle == null || _cctvExit == null)
            {
                reason = "station_animation_bundle_missing_cctv_clips";
                return false;
            }

            try
            {
                var clips = new[]
                {
                    _cctvEnter,
                    _cctvIdle,
                    _cctvJoyXPos ?? _cctvIdle,
                    _cctvJoyXNeg ?? _cctvIdle,
                    _cctvJoyYPos ?? _cctvIdle,
                    _cctvJoyYNeg ?? _cctvIdle,
                    _cctvButtonTap ?? _cctvIdle,
                    _cctvRadarGlance ?? _cctvIdle,
                };
                var initialWeights = new[] { 1f, 0f, 0f, 0f, 0f, 0f, 0f, 0f };

                object station = Activator.CreateInstance(_specialStationOptionsType);
                SetProp(station, "AnchorTransform", anchorTransform);
                SetProp(station, "AnchorLerpRate", 9f);
                SetProp(station, "LockAnchorPosition", anchorTransform != null);
                SetProp(station, "LockAnchorRotation", anchorTransform != null);
                SetProp(station, "LevelCameraPitch", true);
                SetProp(station, "CameraPitchLerpRate", 6f);
                SetProp(station, "TargetCameraPitch", 0f);
                SetProp(station, "DampenCameraLookRigs", true);
                SetProp(station, "CameraLookRigFadeRate", 25f);
                SetProp(station, "AlignArmsMetarigToBody", true);
                SetProp(station, "UncrouchPlayer", true);
                SetProp(station, "HideHeldItem", true);
                SetProp(station, "ExitClip", _cctvExit);
                SetProp(station, "ExitBlendInSeconds", 0.02f);
                SetProp(station, "ExitFadeOutSeconds", 0.18f);

                object options = Activator.CreateInstance(_playClipOptionsType);
                SetProp(options, "Clips", clips);
                SetProp(options, "InitialLayerWeights", initialWeights);
                SetProp(options, "Mask", Enum.Parse(_bodyMaskType, "None"));
                SetProp(options, "Loop", true);
                SetProp(options, "DurationSeconds", 0f);
                SetProp(options, "FadeInSeconds", 0.10f);
                SetProp(options, "FadeOutSeconds", 0.22f);
                SetProp(options, "PlaybackSpeed", 1f);
                SetProp(options, "DampenAnimationRigging", false);
                SetProp(options, "StopOnVanillaSpecialAnimation", false);
                SetProp(options, "Priority", Enum.Parse(_priorityType, "StationOrMovement"));
                SetProp(options, "ConflictPolicy", Enum.Parse(_conflictPolicyType, "PreemptByPriority"));
                SetProp(options, "SpecialStation", station);

                object[] args = { player, options, null, null };
                bool ok = (bool)_tryPlayClip.Invoke(null, args);
                handle = args[2];
                reason = args[3] as string ?? string.Empty;
                if (!ok || handle == null)
                {
                    handle = null;
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                reason = "start_exception:" + ex.GetType().Name;
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][StationOverlay] TryStartCctvStation failed: {ex}");
                handle = null;
                return false;
            }
        }

        internal static bool TryStartMainframeStation(
            PlayerControllerB player,
            Transform anchorTransform,
            out object handle,
            out string reason)
        {
            handle = null;
            reason = string.Empty;
            if (player == null)
            {
                reason = "player_missing";
                return false;
            }
            if (!EnsureApi())
            {
                reason = "interactions_special_station_api_missing";
                return false;
            }
            if (!EnsureBundleLoaded() || _mfEnter == null || _mfIdle == null || _mfExit == null)
            {
                reason = "station_animation_bundle_missing_mainframe_clips";
                return false;
            }

            try
            {
                var clips = new[]
                {
                    _mfEnter,
                    _mfIdle,
                    _mfTyping ?? _mfIdle,
                };
                var initialWeights = new[] { 1f, 0f, 0f };

                object station = Activator.CreateInstance(_specialStationOptionsType);
                SetProp(station, "AnchorTransform", anchorTransform);
                SetProp(station, "AnchorLerpRate", 9f);
                SetProp(station, "LockAnchorPosition", anchorTransform != null);
                SetProp(station, "LockAnchorRotation", anchorTransform != null);
                SetProp(station, "LevelCameraPitch", true);
                SetProp(station, "CameraPitchLerpRate", 6f);
                SetProp(station, "TargetCameraPitch", 0f);
                SetProp(station, "DampenCameraLookRigs", true);
                SetProp(station, "CameraLookRigFadeRate", 25f);
                SetProp(station, "AlignArmsMetarigToBody", true);
                SetProp(station, "UncrouchPlayer", true);
                SetProp(station, "HideHeldItem", true);
                SetProp(station, "ExitClip", _mfExit);
                SetProp(station, "ExitBlendInSeconds", 0.02f);
                SetProp(station, "ExitFadeOutSeconds", 0.18f);

                object options = Activator.CreateInstance(_playClipOptionsType);
                SetProp(options, "Clips", clips);
                SetProp(options, "InitialLayerWeights", initialWeights);
                SetProp(options, "Mask", Enum.Parse(_bodyMaskType, "None"));
                SetProp(options, "Loop", true);
                SetProp(options, "DurationSeconds", 0f);
                SetProp(options, "FadeInSeconds", 0.10f);
                SetProp(options, "FadeOutSeconds", 0.22f);
                SetProp(options, "PlaybackSpeed", 1f);
                SetProp(options, "DampenAnimationRigging", false);
                SetProp(options, "StopOnVanillaSpecialAnimation", false);
                SetProp(options, "Priority", Enum.Parse(_priorityType, "StationOrMovement"));
                SetProp(options, "ConflictPolicy", Enum.Parse(_conflictPolicyType, "PreemptByPriority"));
                SetProp(options, "SpecialStation", station);

                object[] args = { player, options, null, null };
                bool ok = (bool)_tryPlayClip.Invoke(null, args);
                handle = args[2];
                reason = args[3] as string ?? string.Empty;
                if (!ok || handle == null)
                {
                    handle = null;
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                reason = "start_exception:" + ex.GetType().Name;
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][StationOverlay] TryStartMainframeStation failed: {ex}");
                handle = null;
                return false;
            }
        }

        internal static void BindHands(object handle, PlayerControllerB player, Transform anchor,
            bool local, bool keyboard, Func<StationPose> sample,
            float entryCameraPitch = 0f, Transform screenCenter = null)
        {
            if (anchor == null || player.playerBodyAnimator == null) return;
            try
            {
                MethodInfo bind = _apiType.GetMethod("TrySetInteractionPostAnimationCallback",
                    BindingFlags.Public | BindingFlags.Static);
                if (bind == null) return;
                Type callback = bind.GetParameters()[1].ParameterType;
                MethodInfo apply = typeof(StationHands).GetMethod(nameof(StationHands.Apply))
                    .MakeGenericMethod(callback.GetGenericArguments()[0]);
                var hands = new StationHands(player, anchor, local, keyboard, sample, entryCameraPitch, screenCenter);
                if (!(bool)bind.Invoke(null, new[] { handle, Delegate.CreateDelegate(callback, hands, apply) }))
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV][StationOverlay] Hand callback declined.");
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][StationOverlay] Hand callback unavailable: {ex.Message}");
            }
        }

        internal static float BlendEntry(object handle, float elapsed, bool keyboard)
        {
            float duration = keyboard ? MainframeEnterDurationSeconds : CctvEnterDurationSeconds;
            float idle = StationPose.IdleWeight(elapsed, duration, keyboard ? 0.13f : 0.11f);
            // Override layers compose in order. Fading both exposes up to 25% of
            // the standing pose (including the camera) halfway through the blend.
            TrySetLayerWeight(handle, keyboard ? MainframeLayerIdle : CctvLayerIdle, idle);
            TrySetLayerWeight(handle, keyboard ? MainframeLayerEnter : CctvLayerEnter, idle < 1f ? 1f : 0f);
            return idle;
        }

        internal static bool IsActive(object handle)
        {
            if (handle == null || !EnsureApi() || _isActive == null)
                return false;
            try
            {
                return (bool)_isActive.Invoke(null, new[] { handle });
            }
            catch { return false; }
        }

        internal static bool TrySetLayerWeight(object handle, int layerIndex, float weight)
        {
            if (handle == null || !EnsureApi() || _trySetLayerWeight == null)
                return false;
            weight = Mathf.Clamp01(weight);
            Dictionary<int, float> sent = _sentWeights.GetOrCreateValue(handle);
            if (sent.TryGetValue(layerIndex, out float last) && last == weight)
                return true;
            try
            {
                bool accepted = (bool)_trySetLayerWeight.Invoke(null, new object[] { handle, layerIndex, weight });
                if (accepted) sent[layerIndex] = weight;
                else sent.Remove(layerIndex);
                return accepted;
            }
            catch { return false; }
        }

        internal static bool TrySetLayerTime(object handle, int layerIndex, float clipSeconds)
        {
            if (handle == null || !EnsureApi() || _trySetLayerTime == null)
                return false;
            try
            {
                return (bool)_trySetLayerTime.Invoke(null, new object[] { handle, Mathf.Max(0f, clipSeconds), layerIndex });
            }
            catch { return false; }
        }

        internal static bool TrySetPlaybackSpeed(object handle, float speed)
        {
            if (handle == null || !EnsureApi() || _trySetPlaybackSpeed == null)
                return false;
            try
            {
                return (bool)_trySetPlaybackSpeed.Invoke(null, new object[] { handle, Mathf.Max(0.05f, speed) });
            }
            catch { return false; }
        }

        internal static bool TryRestartLayer(object handle, int layerIndex)
        {
            if (handle == null || !EnsureApi() || _tryRestartLayer == null)
                return false;
            if (_sentWeights.TryGetValue(handle, out Dictionary<int, float> sent)) sent.Remove(layerIndex);
            try
            {
                return (bool)_tryRestartLayer.Invoke(null, new object[] { handle, layerIndex });
            }
            catch { return false; }
        }

        internal static bool TryBeginExit(object handle, out string reason)
        {
            reason = string.Empty;
            if (handle == null || !EnsureApi() || _tryBeginExit == null)
            {
                reason = "handle_or_api_missing";
                return false;
            }
            _sentWeights.Remove(handle);
            try
            {
                object[] args = { handle, null };
                bool ok = (bool)_tryBeginExit.Invoke(null, args);
                reason = args[1] as string ?? string.Empty;
                return ok;
            }
            catch (Exception ex)
            {
                reason = "exit_exception:" + ex.GetType().Name;
                return false;
            }
        }

        internal static void TryStop(object handle, string stopReasonName)
        {
            if (handle == null || !EnsureApi() || _tryStop == null)
                return;
            try
            {
                object reasonEnum = Enum.Parse(_stopReasonType, stopReasonName ?? "Requested");
                _tryStop.Invoke(null, new[] { handle, reasonEnum });
            }
            catch { }
        }

        private static bool EnsureApi()
        {
            if (_apiChecked)
                return _apiReady;

            _apiType = TypeLookup.Find(ApiNamespace + "LCInteractionAnimationAPI");
            _playClipOptionsType = TypeLookup.Find(ApiNamespace + "PlayClipOptions");
            _specialStationOptionsType = TypeLookup.Find(ApiNamespace + "SpecialStationOptions");
            _bodyMaskType = TypeLookup.Find(ApiNamespace + "InteractionBodyMask");
            _priorityType = TypeLookup.Find(ApiNamespace + "InteractionAnimationPriority");
            _conflictPolicyType = TypeLookup.Find(ApiNamespace + "InteractionAnimationConflictPolicy");
            _handleType = TypeLookup.Find(ApiNamespace + "InteractionAnimationHandle");
            _stopReasonType = TypeLookup.Find(ApiNamespace + "InteractionAnimationStopReason");

            if (_apiType == null)
                return false; // Interactions may not have loaded yet; retry lazily.

            _apiChecked = true;
            if (_playClipOptionsType == null || _specialStationOptionsType == null ||
                _bodyMaskType == null || _priorityType == null || _conflictPolicyType == null ||
                _handleType == null || _stopReasonType == null)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    "[LethalCCTV][StationOverlay] Y4NGZInteractions loaded without SpecialStationOptions; falling back to legacy path.");
                _apiReady = false;
                return false;
            }

            const BindingFlags flags = BindingFlags.Public | BindingFlags.Static;
            _tryPlayClip = _apiType.GetMethod(
                "TryPlayClip",
                flags,
                null,
                new[] { typeof(PlayerControllerB), _playClipOptionsType, _handleType.MakeByRefType(), typeof(string).MakeByRefType() },
                null);
            _tryBeginExit = _apiType.GetMethod(
                "TryBeginInteractionExit",
                flags,
                null,
                new[] { _handleType, typeof(string).MakeByRefType() },
                null);
            _tryStop = _apiType.GetMethod(
                "TryStopInteraction",
                flags,
                null,
                new[] { _handleType, _stopReasonType },
                null);
            _isActive = _apiType.GetMethod("IsInteractionActive", flags, null, new[] { _handleType }, null);
            _trySetLayerWeight = _apiType.GetMethod(
                "TrySetOverlayLayerWeight",
                flags,
                null,
                new[] { _handleType, typeof(int), typeof(float) },
                null);
            _trySetLayerTime = _apiType.GetMethod(
                "TrySetOverlayClipTime",
                flags,
                null,
                new[] { _handleType, typeof(float), typeof(int) },
                null);
            _trySetPlaybackSpeed = _apiType.GetMethod(
                "TrySetInteractionPlaybackSpeed",
                flags,
                null,
                new[] { _handleType, typeof(float) },
                null);
            _tryRestartLayer = _apiType.GetMethod(
                "TryRestartOverlayLayer",
                flags,
                null,
                new[] { _handleType, typeof(int) },
                null);

            _apiReady = _tryPlayClip != null && _tryBeginExit != null && _tryStop != null &&
                _isActive != null && _trySetLayerWeight != null;
            if (!_apiReady)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    "[LethalCCTV][StationOverlay] Y4NGZInteractions missing TryPlayClip/TrySetOverlayLayerWeight; falling back.");
            }
            return _apiReady;
        }

        /// <summary>Whether the first station entry would still read the animation bundle.</summary>
        internal static bool NeedsClips => _bundle == null && !_bundleLoadAttempted;

        /// <summary>Reads the station clips ahead of the first entry. Leaves the Interactions API alone.</summary>
        internal static void WarmClips()
        {
            EnsureBundleLoaded();
        }

        private static bool EnsureBundleLoaded()
        {
            if (_bundle != null)
                return true;
            if (_bundleLoadAttempted)
                return false;
            _bundleLoadAttempted = true;

            string asmDir = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location) ?? string.Empty;
            string path = Path.Combine(asmDir, BundleFileName);
            if (!File.Exists(path))
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][StationOverlay] Bundle not found at '{path}'.");
                return false;
            }

            try
            {
                _bundle = AssetBundle.LoadFromFile(path);
                if (_bundle == null)
                {
                    SurveillanceBootstrap.Log?.LogWarning(
                        $"[LethalCCTV][StationOverlay] AssetBundle.LoadFromFile returned null for '{path}'.");
                    return false;
                }

                AnimationClip[] clips = _bundle.LoadAllAssets<AnimationClip>();
                for (int i = 0; i < clips.Length; i++)
                {
                    AnimationClip c = clips[i];
                    if (c == null) continue;
                    switch (c.name)
                    {
                        case "CCTV_Station_Enter": _cctvEnter = c; break;
                        case "CCTV_Station_Idle": _cctvIdle = c; break;
                        case "CCTV_Station_JoyXPos": _cctvJoyXPos = c; break;
                        case "CCTV_Station_JoyXNeg": _cctvJoyXNeg = c; break;
                        case "CCTV_Station_JoyYPos": _cctvJoyYPos = c; break;
                        case "CCTV_Station_JoyYNeg": _cctvJoyYNeg = c; break;
                        case "CCTV_Station_ButtonTap": _cctvButtonTap = c; break;
                        case "CCTV_Station_RadarGlance": _cctvRadarGlance = c; break;
                        case "CCTV_Station_Exit": _cctvExit = c; break;
                        case "Mainframe_Station_Enter": _mfEnter = c; break;
                        case "Mainframe_Station_Idle": _mfIdle = c; break;
                        case "Mainframe_Station_Typing": _mfTyping = c; break;
                        case "Mainframe_Station_Exit": _mfExit = c; break;
                    }
                }

                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][StationOverlay] Loaded {clips.Length} clips from '{BundleFileName}' " +
                    $"(cctvReady={_cctvEnter != null && _cctvIdle != null && _cctvExit != null}, " +
                    $"mainframeReady={_mfEnter != null && _mfIdle != null && _mfExit != null}).");
                return true;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][StationOverlay] Failed to load '{path}': {ex.Message}");
                return false;
            }
        }

        private static void SetProp(object target, string name, object value)
        {
            PropertyInfo prop = target.GetType().GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
            prop?.SetValue(target, value, null);
        }
    }
}
