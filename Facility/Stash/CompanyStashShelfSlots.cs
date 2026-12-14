using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Facility.Stash
{
    // Measured in Cabinet space. The moving bolts behind the doors limit usable depth even on the base.
    internal static partial class CompanyStashShelfSlots
    {
        internal const int Levels = 3;
        internal const float CenterShift = 0.218f;
        internal const float BodyDepth = 1.014f;
        // Leave 7 mm between the padded collider and the structural backing.
        internal const float BlockerDepth = BodyDepth + 0.056f;
        internal const float WallOffset = BodyDepth * 0.5f + 0.035f;
        internal const float FrontClearance = 1.75f;
        internal const float FloorStart = 0.82f + CenterShift;
        private const float HalfWidth = 0.4991f;
        private const float ShelfMinZ = -0.6200f;
        private const float ShelfMaxZ = 0.0893f;
        private const float ShelfThickness = 0.0251f;
        private const float CeilingUndersideY = 1.9080f;
        private const float Margin = 0.006f;
        // The solid plinth can absorb 38 mm of native contact inset. Thin shelves are only 29 mm thick.
        private const float PlinthInset = 0.033f;
        private const float ShelfInset = 0.016f;
        private static readonly float[] SurfaceY = { 0.1432f, 0.8583f, 1.6318f };
        // Both peers use the same drop plane. The cup and kettle sink 34 and 27 mm on a vanilla floor.
        private static float SupportTop(int level) => SurfaceY[level] + (level == 2 ? 0.006f : 0.022f);
        private static readonly int[] LevelOrder = { 2, 1, 0 };

        // Vanilla ground drops use an absolute floor heading unless the prefab preserves spawn yaw.
        internal static float RestYaw(float spawnYaw, bool falls, int floorYRot, int floorYOffset) =>
            falls && floorYRot != -1 ? floorYRot + floorYOffset + 90f : spawnYaw;

        // Vanilla divides by the drop distance. Leave a small fall inside the overhead margin.
        internal static Vector3 SpawnStart(Vector3 surface, float offset, bool falls) =>
            surface + Vector3.up * (falls ? Mathf.Max(0f, offset) + 0.005f : offset);

        // Include the pivot in the footprint. Vanilla casts from it, even for a mesh with an off-centre origin.
        internal static bool TryReserve(int[] occupied, Bounds relative, float offset, out Vector3 point)
        {
            point = default;
            Vector3 size = relative.size;
            float left = Mathf.Min(0f, relative.min.x), right = Mathf.Max(0f, relative.max.x);
            float back = Mathf.Min(0f, relative.min.z), front = Mathf.Max(0f, relative.max.z);
            // Keep the grab targets in a single accessible row. Allow two cups or three small props abreast.
            float width = right - left + 2f * Margin;
            const float unit = HalfWidth / 3f;
            int span = width <= 2f * unit ? 2 : width <= HalfWidth ? 3 : width <= 4f * unit ? 4 : 6;
            if (!(size.x > 0f && size.y > 0f && size.z > 0f && width <= 2f * HalfWidth
                  && front - back + 2f * Margin <= ShelfMaxZ - ShelfMinZ && offset >= 0f))
                return false;

            foreach (int level in LevelOrder)
            {
                float ceiling = level == Levels - 1 ? CeilingUndersideY : SurfaceY[level + 1] - ShelfThickness;
                float top = SupportTop(level);
                float inset = level == 0 ? PlinthInset : ShelfInset;
                if (relative.min.y + offset + top - SurfaceY[level] < -inset
                    || Mathf.Max(0f, relative.max.y) + offset + Margin > ceiling - top)
                    continue;

                // Six equal strips give pairs half a bay each. Fill the two outer thirds
                // before using the centre behind the post for a third compact item.
                int choices = span == 2 ? 3 : span == 6 ? 1 : 2;
                for (int slot = 0; slot < choices; slot++)
                {
                    int start = slot == 0 ? 0 : slot == 1 ? 6 - span : 2;
                    int mask = ((1 << span) - 1) << start;
                    if ((occupied[level] & mask) != 0)
                        continue;

                    float center = (start + span * 0.5f - 3f) * unit;
                    point = new Vector3(center - (left + right) * 0.5f, top, ShelfMaxZ - Margin - front);
                    occupied[level] |= mask;
                    return true;
                }
            }
            return false;
        }

        // Root-local floor search beyond the open doors, nearest row first.
        internal static IEnumerable<Vector3> FloorPivots(Bounds relative)
        {
            for (int row = 0; row < 9; row++)
            for (int column = 0; column < 13; column++)
            {
                float x = ((column + 1) / 2) * (column % 2 == 0 ? 0.25f : -0.25f);
                yield return new Vector3(x - relative.center.x, 0f, FloorStart + row * 0.25f - Mathf.Min(0f, relative.min.z));
            }
        }

        internal static bool FitsFloor(Vector3 pivot, Bounds relative, List<Bounds> reserved)
        {
            Vector3 center = pivot + relative.center;
            foreach (Bounds other in reserved)
            {
                if (Mathf.Abs(center.x - other.center.x) < relative.extents.x + other.extents.x + 0.04f
                    && Mathf.Abs(center.z - other.center.z) < relative.extents.z + other.extents.z + 0.04f)
                    return false;
            }
            return true;
        }
    }
}
