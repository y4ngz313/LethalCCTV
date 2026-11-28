using System;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
namespace Y4NGZCompany.Facility.Interior
{
    internal static partial class InteriorSupportSpawner
    {
        // The EXT camera anchor outside the main entrance; spawned once per landing on its own
        // flag so the support pass's pre-spawn cleanup never takes it down.
        private const string ExteriorEntranceCameraPrefabName = "LethalCCTV_ExteriorEntranceCameraAnchorPrefab";
        private static GameObject _exteriorEntranceCameraPrefab;
        private static bool _exteriorCameraAttemptedThisRound;
        private static GameObject _exteriorEntranceCameraPrefabContainer;

        // No visual and no collider on the prefab. Every peer builds the post and the camera
        // in ExteriorEntranceCameraAnchor.OnNetworkSpawn from the synced pose. Registered at plugin
        // warm-up, like the other fixture prefabs, so it exists before the network starts.
        private static void EnsureExteriorEntranceCameraPrefabRegistered()
        {
            if (_exteriorEntranceCameraPrefab != null)
                return;

            try
            {
                if (_exteriorEntranceCameraPrefabContainer == null)
                {
                    _exteriorEntranceCameraPrefabContainer = new GameObject("LethalCCTV_ExteriorEntranceCameraPrefabContainer");
                    _exteriorEntranceCameraPrefabContainer.hideFlags = HideFlags.HideAndDontSave;
                    _exteriorEntranceCameraPrefabContainer.SetActive(false);
                }

                // Unlike the fixture factory, keep activeSelf true so unparented NGO clones run OnNetworkSpawn.
                GameObject prefab = new GameObject(ExteriorEntranceCameraPrefabName);
                prefab.transform.SetParent(_exteriorEntranceCameraPrefabContainer.transform, false);
                prefab.hideFlags = HideFlags.HideAndDontSave;
                prefab.AddComponent<Y4NGZCompany.Facility.Cameras.ExteriorEntranceCameraAnchor>();
                NetworkObject netObject = prefab.AddComponent<NetworkObject>();
                netObject.SynchronizeTransform = true;
                CctvFixtureAssets.AssignStableNetworkHash(netObject, "InteriorSupport", ExteriorEntranceCameraPrefabName);
                RegisterRuntimePrefab(prefab);
                _exteriorEntranceCameraPrefab = prefab;
            }
            catch (Exception ex)
            {
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Exterior entrance camera prefab registration failed: {ex.Message}");
            }
        }

        // Host, once per landing, on the support pass's readiness gate but independent of its
        // mainframe/stash flags and its coroutine.
        private static void TrySpawnExteriorEntranceCameraOnce()
        {
            if (_exteriorCameraAttemptedThisRound)
                return;
            if (!IsSupportSpawnReady(StartOfRound.Instance, RoundManager.Instance))
                return;

            _exteriorCameraAttemptedThisRound = true;
            EnsureExteriorEntranceCameraPrefabRegistered();
            Y4NGZCompany.Facility.Cameras.ExteriorEntranceCamera.SpawnForRound(_exteriorEntranceCameraPrefab);
        }
    }
}
