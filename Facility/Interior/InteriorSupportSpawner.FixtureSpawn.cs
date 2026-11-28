using System;
using System.Linq;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Mainframe;
namespace Y4NGZCompany.Facility.Interior
{
    internal static partial class InteriorSupportSpawner
    {
        private static void CleanupRuntimeInstances(string reason)
        {
            if (RuntimeInstances.Count == 0)
                return;

            int cleaned = 0;
            for (int i = RuntimeInstances.Count - 1; i >= 0; i--)
            {
                GameObject go = RuntimeInstances[i];
                if (go == null)
                    continue;

                bool destroyed = false;
                try
                {
                    NetworkObject netObject = go.GetComponent<NetworkObject>();
                    if (netObject != null && netObject.IsSpawned && RoundManager.Instance != null && RoundManager.Instance.IsServer)
                    {
                        netObject.Despawn(true);
                        destroyed = true;
                    }
                }
                catch (Exception ex)
                {
                    CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Failed despawning runtime support object during {reason}: {ex.Message}");
                }

                if (!destroyed)
                {
                    try
                    {
                        UnityEngine.Object.Destroy(go);
                    }
                    catch (Exception ex)
                    {
                        CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Failed destroying runtime support object during {reason}: {ex.Message}");
                    }
                }

                cleaned++;
            }

            RuntimeInstances.Clear();
            if (cleaned > 0)
                CctvModuleConfig.Log?.LogInfo($"[MoonContracts] Cleaned {cleaned} runtime support object(s) during {reason}.");
        }

        private static bool SpawnFixture(GameObject prefab, Vector3 position, Quaternion rotation, string label, string roomLabel)
        {
            if (prefab == null)
                return false;

            GameObject go;
            try
            {
                go = UnityEngine.Object.Instantiate(prefab, position, rotation);
            }
            catch (Exception ex)
            {
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Failed to instantiate interior support '{label}': {ex.Message}");
                return false;
            }

            if (go == null)
            {
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Failed to instantiate interior support '{label}': clone was null.");
                return false;
            }

            go.transform.SetPositionAndRotation(position, rotation);
            // Do not parent runtime NetworkObjects before spawning. NGO throws
            // SpawnStateException and the support spawn path can abort the round.
            // Activate cloned prefabs before spawning so Netcode sees child behaviours
            // and inactive bundled prefabs become visible at runtime.
            go.transform.SetPositionAndRotation(position, rotation);
            ActivateInteriorSupportInstanceForNetworkSpawn(go, label);

            var netObject = go.GetComponent<NetworkObject>();
            if (netObject == null) netObject = go.AddComponent<NetworkObject>();
            netObject.SynchronizeTransform = true;
            if (netObject != null && !netObject.IsSpawned)
            {
                try
                {
                    netObject.Spawn();
                }
                catch (System.Exception ex)
                {
                    CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Failed to spawn interior support '{label}': {ex.Message}");
                    UnityEngine.Object.Destroy(go);
                    return false;
                }
            }

            if (!netObject.IsSpawned)
            {
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Failed to spawn interior support '{label}': NetworkObject did not enter the spawned state.");
                UnityEngine.Object.Destroy(go);
                return false;
            }

            RuntimeInstances.Add(go);
            LogSpawn(label, roomLabel, position, rotation);
            if (string.Equals(label, "Mainframe", StringComparison.OrdinalIgnoreCase))
            {
                LogPrefabDiagnostics("Spawned Mainframe", go, "runtime instance");
                MainframeSpawnDiagnostics.ScheduleLiveInstanceDump(go, $"spawned-mainframe room='{roomLabel}'");
            }
            return true;
        }

        private static void ActivateInteriorSupportInstanceForNetworkSpawn(GameObject go, string label)
        {
            if (go == null || go.activeSelf)
                return;

            go.SetActive(true);
            CctvModuleConfig.Log?.LogDebug($"[MoonContracts] Activated {label ?? "interior support"} runtime clone before network spawn.");
        }

        private static void LogSpawn(string label, string roomLabel, Vector3 position, Quaternion rotation)
        {
            CctvModuleConfig.Log?.LogInfo($"[MoonContracts] Spawned {label} in '{roomLabel}' at {position.x:0.00},{position.y:0.00},{position.z:0.00} facing {rotation.eulerAngles.y:0.0}deg.");
        }

        private static void LogPrefabDiagnostics(string label, GameObject root, string source)
        {
            if (root == null)
            {
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] {label} prefab diagnostics unavailable: root is null source={source}.");
                return;
            }

            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(includeInactive: true);
            Collider[] colliders = root.GetComponentsInChildren<Collider>(includeInactive: true);
            Bounds? bounds = null;
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null) continue;
                Bounds local = ConvertWorldBoundsToLocal(root.transform, renderer.bounds);
                bounds = bounds.HasValue ? Encapsulate(bounds.Value, local) : local;
            }

            string boundsText = bounds.HasValue
                ? $"bounds=({bounds.Value.size.x:0.00},{bounds.Value.size.y:0.00},{bounds.Value.size.z:0.00})"
                : "bounds=none";
            string rendererNames = renderers.Length > 0
                ? string.Join(",", renderers.Take(6).Select(r => r != null ? r.gameObject.name : "null"))
                : "none";

            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts] {label} prefab source={source} root='{root.name}' renderers={renderers.Length} " +
                $"colliders={colliders.Length} {boundsText} rendererNames={rendererNames}.");
        }
    }
}
