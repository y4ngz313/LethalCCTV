using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Facility.Stash
{
    internal static partial class CompanyStashShelfSlots
    {
        // Layer 11 is in the vanilla drop mask, outside the grab and scan masks.
        private const int SupportLayer = 11;
        private const string SupportNamePrefix = "StashShelfSupport";
        private const int ItemDropMask = 268437760;
        private const int ObstacleMask = ItemDropMask | 1 | (1 << 6) | (1 << 9) | (1 << 12);

        internal static void EnsureSupports(Transform cabinet)
        {
            for (int level = 0; level < Levels; level++)
            {
                string name = SupportNamePrefix + level;
                if (cabinet.Find(name) != null)
                    continue;

                var support = new GameObject(name) { layer = SupportLayer };
                support.transform.SetParent(cabinet, false);
                BoxCollider box = support.AddComponent<BoxCollider>();
                float top = SupportTop(level);
                float bottom = level == 0 ? 0f : SurfaceY[level] - ShelfThickness;
                box.center = new Vector3(0f, (top + bottom) * 0.5f, (ShelfMinZ + ShelfMaxZ) * 0.5f);
                box.size = new Vector3(2f * HalfWidth, top - bottom, ShelfMaxZ - ShelfMinZ);
            }
        }

        internal static Vector3 Place(Transform stash, GameObject spawned, Item item, bool canRotate,
            int[] occupied, List<Bounds> floor)
        {
            Transform cabinet = stash.Find("Cabinet");
            Bounds relative = Measure(spawned, stash);
            if (canRotate && relative.size.z > relative.size.x)
            {
                spawned.transform.rotation = Quaternion.Euler(0f, 90f, 0f) * spawned.transform.rotation;
                relative = Measure(spawned, stash);
            }
            if (cabinet != null)
            {
                // Cabinet and root axes coincide, but the cabinet is stretched vertically.
                Vector3 Local(Vector3 v) => cabinet.InverseTransformVector(stash.TransformVector(v));
                var bounds = new Bounds(Local(relative.center), Local(relative.size));
                float offset = cabinet.InverseTransformVector(Vector3.up * item.verticalOffset).y;
                if (TryReserve(occupied, bounds, offset, out Vector3 point))
                    return SpawnStart(cabinet.TransformPoint(point), item.verticalOffset, item.itemSpawnsOnGround);
            }

            Vector3 surface = FindFloor(stash, relative, item.verticalOffset, floor);
            floor.Add(new Bounds(stash.InverseTransformPoint(surface) + relative.center, relative.size));
            return SpawnStart(surface, item.verticalOffset, item.itemSpawnsOnGround);
        }

        // Project each mesh directly into locker axes. A world AABB would expand a second time on diagonal walls.
        private static Bounds Measure(GameObject spawned, Transform stash)
        {
            Bounds result = default;
            bool found = false;
            Vector3 origin = stash.InverseTransformPoint(spawned.transform.position);
            foreach (Renderer renderer in spawned.GetComponentsInChildren<Renderer>())
            {
                // Scan volumes can have enabled cube renderers larger than the entire item.
                if (!renderer.enabled || renderer.gameObject.layer == 22
                    || !(renderer is MeshRenderer || renderer is SkinnedMeshRenderer))
                    continue;
                Matrix4x4 matrix = stash.worldToLocalMatrix * renderer.localToWorldMatrix;
                Bounds local = renderer.localBounds;
                for (int i = 0; i < 8; i++)
                {
                    Vector3 corner = new Vector3((i & 1) == 0 ? local.min.x : local.max.x,
                        (i & 2) == 0 ? local.min.y : local.max.y, (i & 4) == 0 ? local.min.z : local.max.z);
                    Vector3 p = matrix.MultiplyPoint3x4(corner) - origin;
                    if (!found)
                        result = new Bounds(p, Vector3.zero);
                    else
                        result.Encapsulate(p);
                    found = true;
                }
            }
            return result;
        }

        private static Vector3 FindFloor(Transform stash, Bounds relative, float offset, List<Bounds> floor)
        {
            Vector3 approach = stash.TransformPoint(0f, 0.25f, 0.55f + CenterShift);
            Vector3? supported = null, shared = null, clearPivot = null;
            foreach (Vector3 pivot in FloorPivots(relative))
            {
                Vector3 position = stash.TransformPoint(pivot);
                if (!FloorAt(position, out RaycastHit hit)
                    || Physics.Linecast(approach, position + Vector3.up * 0.25f, ObstacleMask, QueryTriggerInteraction.Ignore))
                    continue;

                clearPivot ??= hit.point;
                bool free = FitsFloor(pivot, relative, floor);
                if (!free && shared.HasValue)
                    continue;
                Vector3 center = pivot + relative.center;
                center.y = stash.InverseTransformPoint(hit.point).y;
                Vector3 half = relative.extents;
                half.y = Mathf.Max(0.05f, (relative.max.y + offset) * 0.5f);
                if (Physics.CheckBox(stash.TransformPoint(center) + Vector3.up * (half.y + 0.025f),
                        half, stash.rotation, ObstacleMask, QueryTriggerInteraction.Ignore))
                    continue;

                if (free)
                    supported ??= hit.point;
                bool flat = true;
                for (int x = -1; x <= 1 && flat; x += 2)
                for (int z = -1; z <= 1 && flat; z += 2)
                    flat = FloorAt(stash.TransformPoint(center.x + x * half.x, center.y, center.z + z * half.z),
                        out RaycastHit corner) && Mathf.Abs(corner.point.y - hit.point.y) <= 0.025f;
                if (!flat)
                    continue;
                if (free)
                    return hit.point;
                shared = hit.point;
            }

            // Preserve the roll even if a custom pool exhausts the entire landing.
            CctvModuleConfig.Log?.LogWarning("[MoonContracts] Locker overflow has no clear full footprint on the landing.");
            return supported ?? shared ?? clearPivot ?? stash.TransformPoint(-relative.center.x, 0f,
                FloorStart - Mathf.Min(0f, relative.min.z));
        }

        private static bool FloorAt(Vector3 position, out RaycastHit hit) =>
            Physics.Raycast(position + Vector3.up * 0.2f, Vector3.down, out hit, 0.3f, ItemDropMask,
                QueryTriggerInteraction.Ignore) && hit.normal.y > 0.98f && Mathf.Abs(hit.point.y - position.y) <= 0.08f;
    }
}
