using System;
using System.Reflection;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Facility.Security.Drone;
using Y4NGZCompany.ShipSystems.Surveillance;
namespace Y4NGZCompany.Facility.Interior
{
    internal static partial class InteriorSupportSpawner
    {
        private static void EnsureRuntimePrefabsRegistered()
        {
            if (_mainframePrefab == null)
            {
                GameObject bundledMainframe = LoadBundledFixturePrefab<MainframeSupport>(MainframeAssetName);
                if (bundledMainframe != null)
                {
                    _mainframePrefab = bundledMainframe;
                    LogPrefabDiagnostics("Mainframe", _mainframePrefab, "bundled CCTVMainframeSupport");
                }
            }
            // The alarm is part of the mainframe prefab; there is no separate alarm prefab.
        }

        private static GameObject LoadBundledFixturePrefab<TComponent>(string assetName)
            where TComponent : Component
        {
            GameObject prefab = CctvFixtureAssets.GetPreparedInteriorSupportPrefab(assetName);
            if (prefab == null)
                return null;

            if (prefab.GetComponent<TComponent>() == null)
                prefab.AddComponent<TComponent>();
            if (typeof(TComponent) == typeof(MainframeSupport))
            {
                if (prefab.GetComponent<MainframeLightFlicker>() == null)
                    prefab.AddComponent<MainframeLightFlicker>();
                TryAddOptionalMainframeScreenController(prefab);
                TryAddOptionalMainframeInteractionController(prefab);
                MainframeInteractionController.EnsureInteractTriggerChild(prefab);
            }
            // The bay bundle prefab already carries its UCX_Bay collider; a padded root box would
            // make the wall plate collide wider than it looks.
            if (typeof(TComponent) != typeof(SecurityDroneBay))
                AddRootRaycastCollider(prefab);
            CctvFixtureAssets.PrepareRuntimeInteriorSupportPrefab(prefab, assetName);
            if (typeof(TComponent) == typeof(MainframeSupport))
                MainframeSpawnDiagnostics.LogPreparedPrefab(assetName, prefab);
            CctvModuleConfig.Log?.LogInfo($"[MoonContracts] Using bundled interior support prefab '{assetName}' with authored materials preserved.");
            return prefab;
        }
        private static void TryAddOptionalMainframeScreenController(GameObject prefab)
        {
            if (prefab == null)
                return;

            Type controllerType = FindLoadedType(MainframeScreenControllerTypeName);
            if (controllerType == null)
            {
                CctvModuleConfig.Log?.LogDebug("[MoonContracts] MainframeScreenController type not loaded; physical mainframe screen host skipped for this build.");
                return;
            }

            if (!typeof(Component).IsAssignableFrom(controllerType))
            {
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] MainframeScreenController type '{controllerType.FullName}' is not a Unity Component.");
                return;
            }

            if (prefab.GetComponent(controllerType) == null)
                prefab.AddComponent(controllerType);
        }

        private static void TryAddOptionalMainframeInteractionController(GameObject prefab)
        {
            if (prefab == null)
                return;

            Type controllerType = FindLoadedType(MainframeInteractionControllerTypeName);
            if (controllerType == null)
            {
                CctvModuleConfig.Log?.LogDebug("[MoonContracts] MainframeInteractionController type not loaded; physical mainframe interaction prompt skipped for this build.");
                return;
            }

            if (!typeof(Component).IsAssignableFrom(controllerType))
            {
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] MainframeInteractionController type '{controllerType.FullName}' is not a Unity Component.");
                return;
            }

            if (prefab.GetComponent(controllerType) == null)
                prefab.AddComponent(controllerType);
        }

        private static Type FindLoadedType(string fullName)
        {
            if (string.IsNullOrWhiteSpace(fullName))
                return null;

            Type direct = Type.GetType(fullName, throwOnError: false);
            if (direct != null)
                return direct;

            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Type match = assemblies[i].GetType(fullName, throwOnError: false);
                if (match != null)
                    return match;
            }

            return null;
        }

        private static void RegisterRuntimePrefab(GameObject prefab)
        {
            if (prefab == null) return;
            DawnLibCompat.RegisterNetworkPrefab(prefab);
        }

        private static void AddRootRaycastCollider(GameObject root)
        {
            if (root == null) return;
            Bounds? combinedBounds = null;
            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(includeInactive: true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null) continue;
                Bounds rendererBounds = ConvertWorldBoundsToLocal(root.transform, renderer.bounds);
                combinedBounds = combinedBounds.HasValue ? Encapsulate(combinedBounds.Value, rendererBounds) : rendererBounds;
            }

            if (!combinedBounds.HasValue)
                return;

            BoxCollider collider = root.GetComponent<BoxCollider>();
            if (collider == null)
                collider = root.AddComponent<BoxCollider>();

            Bounds bounds = combinedBounds.Value;
            bounds.Expand(new Vector3(0.08f, 0.08f, 0.16f));
            collider.center = bounds.center;
            collider.size = new Vector3(
                Mathf.Max(0.4f, bounds.size.x),
                Mathf.Max(0.8f, bounds.size.y),
                Mathf.Max(0.24f, bounds.size.z));
        }

        private static Bounds ConvertWorldBoundsToLocal(Transform root, Bounds worldBounds)
        {
            Vector3 min = worldBounds.min;
            Vector3 max = worldBounds.max;
            Vector3[] corners = new Vector3[8]
            {
                new Vector3(min.x, min.y, min.z),
                new Vector3(max.x, min.y, min.z),
                new Vector3(min.x, max.y, min.z),
                new Vector3(max.x, max.y, min.z),
                new Vector3(min.x, min.y, max.z),
                new Vector3(max.x, min.y, max.z),
                new Vector3(min.x, max.y, max.z),
                new Vector3(max.x, max.y, max.z),
            };

            Vector3 localMin = root.InverseTransformPoint(corners[0]);
            Vector3 localMax = localMin;
            for (int i = 1; i < corners.Length; i++)
            {
                Vector3 local = root.InverseTransformPoint(corners[i]);
                localMin = Vector3.Min(localMin, local);
                localMax = Vector3.Max(localMax, local);
            }

            return new Bounds((localMin + localMax) * 0.5f, localMax - localMin);
        }

        private static Bounds Encapsulate(Bounds a, Bounds b)
        {
            a.Encapsulate(b.min);
            a.Encapsulate(b.max);
            return a;
        }

        private static float GetPrefabBackOffset(GameObject prefab, float fallback)
        {
            if (prefab == null) return fallback;
            Bounds? bounds = null;
            Renderer[] renderers = prefab.GetComponentsInChildren<Renderer>(includeInactive: true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null) continue;
                Bounds local = ConvertWorldBoundsToLocal(prefab.transform, renderer.bounds);
                bounds = bounds.HasValue ? Encapsulate(bounds.Value, local) : local;
            }

            if (!bounds.HasValue) return fallback;

            // The mainframe's declared front is local -Z (FixtureFootprint.Mainframe), so its
            // wall-facing back extent is max.z; other fixtures keep the min.z convention.
            bool positiveZBack = prefab.GetComponent<MainframeSupport>() != null;
            float zBack = positiveZBack ? bounds.Value.max.z : bounds.Value.min.z;
            return Mathf.Clamp(Mathf.Abs(zBack) + 0.035f, 0.12f, 1.25f);
        }
    }
}
