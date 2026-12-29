using System;
using System.Reflection;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Temporarily isolates vanilla outdoor sunlight (sunDirect, sunIndirect, indirect light dimmer)
    /// and StartOfRound.blackSkyVolume around each CCTV camera's HDRP cull and render pass so
    /// underground interior feeds never receive blazing outdoor daylight while the operator is on the
    /// ship, and exterior feeds viewed from the inside Mainframe receive outdoor daylight.
    /// </summary>
    internal static class CctvFeedLightingIsolator
    {
        private static int _depth;
        private static Camera _owner;
        private static int _ownerFrame;

        private static Light _savedSunDirect;
        private static bool _savedSunDirectEnabled;
        private static Light _savedSunIndirect;
        private static bool _savedSunIndirectEnabled;
        private static HDAdditionalLightData _cachedIndirectData;
        private static Light _cachedIndirectLight;
        private static HDAdditionalLightData _savedIndirectData;
        private static float _savedIndirectDimmer;
        private static Volume _savedBlackSky;
        private static float _savedBlackSkyWeight;

        internal static bool TryResolveFeedHolder(Camera cam, out CCTVCamera holder)
        {
            holder = null;
            if (cam == null)
                return false;
            if (!NightVisionBaker.IsRegisteredCamera(cam) && !MainframeCameraFeedViewer.IsViewedCamera(cam))
                return false;

            holder = cam.GetComponent<CCTVCamera>();
            return holder != null;
        }

        internal static void BeginCameraScope(Camera cam)
        {
            if (cam == null)
                return;

            // Self-heal if a previous render aborted before its matching End/Finalizer.
            int frame = Time.frameCount;
            if (_depth > 0 && _ownerFrame != frame)
                ForceRestore();

            if (_depth > 0)
            {
                if (ReferenceEquals(_owner, cam))
                    _depth++;
                return;
            }

            if (!TryResolveFeedHolder(cam, out CCTVCamera holder))
                return;

            StartOfRound round = StartOfRound.Instance;
            TimeOfDay tod = TimeOfDay.Instance;
            if (round == null || tod == null)
                return;

            PlayerControllerB localPlayer = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : round.localPlayerController;
            bool localInside = localPlayer != null && localPlayer.isInsideFactory;

            CctvFeedLightingTarget target = CctvFeedLightingPolicy.Evaluate(
                isCctvFeed: true,
                isInteriorFeed: holder.IsInteriorFeed,
                inShipPhase: round.inShipPhase,
                localPlayerInside: localInside);
            if (!target.ShouldOverride)
                return;

            _owner = cam;
            _ownerFrame = frame;
            _depth = 1;

            _savedSunDirect = tod.sunDirect;
            if (_savedSunDirect != null)
            {
                _savedSunDirectEnabled = _savedSunDirect.enabled;
                _savedSunDirect.enabled = target.TargetSunlightEnabled;
            }

            _savedSunIndirect = tod.sunIndirect;
            if (_savedSunIndirect != null)
            {
                _savedSunIndirectEnabled = _savedSunIndirect.enabled;
                _savedSunIndirect.enabled = target.TargetSunlightEnabled;

                HDAdditionalLightData indirectData = ResolveIndirectLightData(_savedSunIndirect);
                _savedIndirectData = indirectData;
                if (indirectData != null)
                {
                    _savedIndirectDimmer = indirectData.lightDimmer;
                    indirectData.lightDimmer = target.TargetIndirectLightDimmer;
                }
            }
            else
            {
                _savedIndirectData = null;
            }

            _savedBlackSky = round.blackSkyVolume;
            if (_savedBlackSky != null)
            {
                _savedBlackSkyWeight = _savedBlackSky.weight;
                _savedBlackSky.weight = target.TargetBlackSkyWeight;
            }
        }

        internal static void EndCameraScope(Camera cam)
        {
            if (_depth <= 0)
                return;
            if (cam != null && !ReferenceEquals(_owner, cam))
                return;

            _depth--;
            if (_depth <= 0)
                RestoreSavedState();
        }

        internal static void ForceRestore()
        {
            if (_depth <= 0 && _owner == null)
                return;
            RestoreSavedState();
        }

        private static void RestoreSavedState()
        {
            _depth = 0;
            _owner = null;
            _ownerFrame = 0;

            if (_savedSunDirect != null)
                _savedSunDirect.enabled = _savedSunDirectEnabled;
            if (_savedSunIndirect != null)
                _savedSunIndirect.enabled = _savedSunIndirectEnabled;
            if (_savedIndirectData != null)
                _savedIndirectData.lightDimmer = _savedIndirectDimmer;
            if (_savedBlackSky != null)
                _savedBlackSky.weight = _savedBlackSkyWeight;

            _savedSunDirect = null;
            _savedSunIndirect = null;
            _savedIndirectData = null;
            _savedBlackSky = null;
        }

        private static HDAdditionalLightData ResolveIndirectLightData(Light sunIndirect)
        {
            if (!ReferenceEquals(_cachedIndirectLight, sunIndirect) || _cachedIndirectData == null)
            {
                _cachedIndirectLight = sunIndirect;
                _cachedIndirectData = sunIndirect != null ? sunIndirect.GetComponent<HDAdditionalLightData>() : null;
            }
            return _cachedIndirectData;
        }
    }

    /// <summary>
    /// Isolates outdoor sunlight and sky volume during HDRP's PrepareAndCullCamera pass so
    /// sunDirect/sunIndirect are excluded from cullingResults.visibleLights and blackSkyVolume
    /// is evaluated for interior CCTV cameras before rendering begins.
    /// </summary>
    [HarmonyPatch]
    internal static class CctvFeedLightingCullPatch
    {
        private static bool Prepare() => TargetMethod() != null;

        private static MethodBase TargetMethod()
        {
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
            MethodInfo[] methods = typeof(HDRenderPipeline).GetMethods(flags);
            for (int i = 0; i < methods.Length; i++)
            {
                MethodInfo m = methods[i];
                if (!string.Equals(m.Name, "PrepareAndCullCamera", StringComparison.Ordinal))
                    continue;
                ParameterInfo[] ps = m.GetParameters();
                if (ps.Length > 0 && ps[0].ParameterType == typeof(Camera))
                    return m;
            }
            return null;
        }

        [HarmonyPrefix]
        private static void Prefix(Camera camera)
        {
            CctvFeedLightingIsolator.BeginCameraScope(camera);
        }

        [HarmonyFinalizer]
        private static Exception Finalizer(Camera camera, Exception __exception)
        {
            CctvFeedLightingIsolator.EndCameraScope(camera);
            return __exception;
        }
    }
}
