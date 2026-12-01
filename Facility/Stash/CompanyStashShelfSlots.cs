using UnityEngine;

namespace Y4NGZCompany.Facility.Stash
{
    // Where Company Stash loot rests. The cabinet has no collider on the layers vanilla's item drop
    // raycast reads, so each solid level gets an invisible support and loot is placed above a slot.
    // Geometry is the Cabinet child's local space, measured from the CompanyStash/Cabinet/skeleton/cabinet mesh.
    internal static class CompanyStashShelfSlots
    {
        internal const int Levels = 5;
        internal const int Columns = 3;

        // Layer 11 (Colliders) is in vanilla's item drop masks but not in the player grab mask or the scan line-of-sight mask.
        private const int SupportLayer = 11;
        private const string SupportNamePrefix = "StashShelfSupport";

        private const float BaseHalfWidthX = 0.4991f;
        private const float BaseHalfDepthZ = 0.2475f;
        private const float BaseTopY = 0.1432f;
        private const float ShelfHalfWidthX = 0.5011f;
        private const float ShelfMinZ = -0.1870f;
        private const float ShelfMaxZ = 0.0900f;
        private const float ShelfThickness = 0.0251f;
        private const float CeilingUndersideY = 1.9080f;
        private const float ColumnWidth = 2f * BaseHalfWidthX / Columns;
        private const float SlotZ = (ShelfMinZ + ShelfMaxZ) * 0.5f;
        private const float StartLift = 0.05f;
        private const float DropRayLength = 80f;
        // Vanilla's item drop raycast mask: Room, Colliders and Railing.
        private const int ItemDropMask = 268437760;

        // Index 0 is the interior base, 1..4 the shelves from the bottom.
        private static readonly float[] SurfaceY = { BaseTopY, 0.4716f, 0.8583f, 1.2450f, 1.6318f };
        private static readonly int[] LevelOrder = { 2, 1, 3, 0, 4 };
        private static readonly int[] SingleColumnOrder = { 1, 0, 2 };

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
                float top = SurfaceY[level];
                if (level == 0)
                {
                    box.center = new Vector3(0f, top * 0.5f, 0f);
                    box.size = new Vector3(2f * BaseHalfWidthX, top, 2f * BaseHalfDepthZ);
                }
                else
                {
                    box.center = new Vector3(0f, top - ShelfThickness * 0.5f, SlotZ);
                    box.size = new Vector3(2f * ShelfHalfWidthX, ShelfThickness, ShelfMaxZ - ShelfMinZ);
                }
            }
        }

        // A wide item reserves ceil(width / column width) adjacent columns of one level. Levels are tried
        // middle shelf first, then below, above, the base and the top shelf; a level must also fit the item's
        // resting height. Otherwise this returns false and the item goes in front of the stash.
        internal static bool TryReserve(bool[] occupied, Vector3 cabinetLocalSize, out Vector3 cabinetLocalSurfacePoint)
        {
            int needed = Mathf.Clamp(Mathf.CeilToInt(cabinetLocalSize.x / ColumnWidth - 0.01f), 1, Columns);
            foreach (int level in LevelOrder)
            {
                if (Clearance(level) < cabinetLocalSize.y)
                    continue;

                int first = FindFreeRun(occupied, level, needed);
                if (first < 0)
                    continue;

                for (int i = 0; i < needed; i++)
                    occupied[level * Columns + first + i] = true;

                float x = (first + (needed - 1) * 0.5f - (Columns - 1) * 0.5f) * ColumnWidth;
                cabinetLocalSurfacePoint = new Vector3(x, SurfaceY[level], SlotZ);
                return true;
            }

            cabinetLocalSurfacePoint = default;
            return false;
        }

        // Vanilla's next-frame fall raycasts down from the item's pivot, so the start sits just above the surface,
        // below the shelf above.
        internal static Vector3 SpawnStart(Transform stash, Transform cabinet, Vector3 surfacePoint)
        {
            return cabinet.TransformPoint(surfacePoint) + stash.up * StartLift;
        }

        // Where vanilla's fall would leave an item that never falls: on the first drop-mask surface below start.
        internal static Vector3 RestingPosition(Vector3 start, float verticalOffset)
        {
            return Physics.Raycast(start, Vector3.down, out RaycastHit hit, DropRayLength, ItemDropMask, QueryTriggerInteraction.Ignore)
                ? hit.point + Vector3.up * verticalOffset
                : start;
        }

        private static float Clearance(int level)
        {
            float above = level == Levels - 1 ? CeilingUndersideY : SurfaceY[level + 1] - ShelfThickness;
            return above - SurfaceY[level];
        }

        private static int FindFreeRun(bool[] occupied, int level, int needed)
        {
            int starts = Columns - needed + 1;
            for (int i = 0; i < starts; i++)
            {
                int first = needed == 1 ? SingleColumnOrder[i] : i;
                bool free = true;
                for (int c = 0; c < needed && free; c++)
                    free = !occupied[level * Columns + first + c];
                if (free)
                    return first;
            }

            return -1;
        }
    }
}
