using System;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Makes the CCTV radar's copy of the game's map screen UI without another mod's route page on it.
    /// DawnLib puts its "Routing to" page (<c>RouteProgressUI</c>) on that canvas and finds it through a
    /// singleton that the page's Awake sets. A copy that wakes while the page shows becomes the singleton:
    /// DawnLib then updates and hides the copy, and the real page stays on the ship's map, over the radar
    /// too, for the rest of the lobby.
    /// </summary>
    internal static class RadarMapUiCopy
    {
        private const string RoutePageToken = "RouteProgress";

        internal static GameObject Create(GameObject template, Transform parent)
        {
            // Under a switched-off parent no component of the copy wakes before the page is gone.
            var holder = new GameObject("LethalCCTV_RadarMapUiHolder");
            holder.SetActive(false);
            holder.transform.SetParent(parent, worldPositionStays: false);

            GameObject copy = UnityEngine.Object.Instantiate(template, holder.transform, worldPositionStays: false);
            RemoveRoutePages(copy);
            copy.transform.SetParent(parent, worldPositionStays: false);
            UnityEngine.Object.Destroy(holder);
            return copy;
        }

        private static void RemoveRoutePages(GameObject copy)
        {
            MonoBehaviour[] behaviours = copy.GetComponentsInChildren<MonoBehaviour>(includeInactive: true);
            for (int i = 0; i < behaviours.Length; i++)
            {
                MonoBehaviour behaviour = behaviours[i];
                // Null for a missing script, and for a part of a page removed on an earlier step.
                if (behaviour == null)
                    continue;

                string typeName = behaviour.GetType().Name;
                if (typeName.IndexOf(RoutePageToken, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                bool showing = behaviour.gameObject.activeSelf;
                // Destroy would leave the page in place until the frame ends, and the copy wakes before that.
                UnityEngine.Object.DestroyImmediate(behaviour.gameObject);
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] Left the route page {typeName} out of the CCTV radar's copy of the ship map (page showing={showing}).");
            }
        }
    }
}
