using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Interior;
using Y4NGZCompany.Facility.Lockdown;
using Y4NGZCompany.Facility.Shared;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// LethalCCTV's lockdown gate assets for Core's <see cref="LockdownGates"/>: the gate prefab from
    /// its fixture bundle and its own slam clip. Contracted's assets (priority 1) win when both are
    /// installed.
    /// </summary>
    internal static class CctvLockdownAssets
    {
        private const string SlamClipFileName = "freesound_community-metallic-door-shut-98740.mp3";
        private const string GatePrefabName = "ContainmentLockdownDoors";

        private static AudioClip _slamClip;
        private static bool _slamLoadRequested;
        private static GameObject _gatePrefab;
        private static bool _gatePrefabMissing;

        /// <summary>
        /// Hands the assets to Core and starts loading the slam only when Core uses them, so no clip
        /// is loaded while Contracted's assets win.
        /// </summary>
        internal static void Register()
        {
            if (LockdownGates.UseAssets(Create()))
                RequestSlamClip();
        }

        private static LockdownGateAssets Create()
        {
            return new LockdownGateAssets(
                priority: 0,
                logTag: "LethalCCTV",
                bundleName: CctvFixtureAssets.CctvFixtureBundleFileName,
                log: () => SurveillanceBootstrap.Log,
                prefab: GatePrefab,
                fallbackDoorMaterial: () => null,
                slamClip: () =>
                {
                    RequestSlamClip();
                    return _slamClip;
                });
        }

        // Core asks for the prefab every frame until the gates are built, so a found prefab is kept
        // and a miss in a loaded bundle (already reported once) is not looked up again.
        private static GameObject GatePrefab()
        {
            if (_gatePrefab != null)
                return _gatePrefab;
            if (_gatePrefabMissing)
                return null;

            _gatePrefab = CctvFixtureAssets.GetBundledAsset<GameObject>(GatePrefabName);
            if (_gatePrefab == null && CctvFixtureAssets.Bundle != null)
                _gatePrefabMissing = true;
            return _gatePrefab;
        }

        // Core asks for the slam at every Prepare and play, so a request skipped before the
        // bootstrap instance exists is made on the next ask.
        private static void RequestSlamClip()
        {
            if (_slamClip != null || _slamLoadRequested || SurveillanceBootstrap.Instance == null)
                return;

            _slamLoadRequested = true;
            FacilityAudioClipLoader.Request(
                SurveillanceBootstrap.Instance,
                SlamClipFileName,
                clip => _slamClip = clip);
        }
    }
}
