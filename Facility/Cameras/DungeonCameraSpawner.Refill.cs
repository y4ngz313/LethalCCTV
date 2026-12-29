using System;
using System.Collections.Generic;
using DunGen;
using UnityEngine;
using Y4NGZCompany.Facility.Cameras.Placement;
using Y4NGZCompany.ShipSystems.Surveillance;

namespace Y4NGZCompany.Facility.Cameras
{
    // Refill of camera slots whose room had no usable mount. Every input (tile order, tile
    // bounds, accepted poses) is identical on host and clients, and distances are compared in
    // whole decimetres with the priority order as tiebreak, so peers draw the same rooms.
    public sealed partial class DungeonCameraSpawner
    {
        // A room without a mount costs up to four searches of loading time.
        private const int MaxFailedRefills = 12;

        private sealed class RefillQueue
        {
            internal readonly List<CameraPick> Rooms = new List<CameraPick>();
            internal readonly List<CameraPick> Corridors = new List<CameraPick>();
            internal readonly List<(CameraPick pick, Vector3 focus, Tile origin)> ExitViews =
                new List<(CameraPick, Vector3, Tile)>();

            // Set for the pick being placed when it stands in for a guaranteed room.
            internal Vector3? Focus;
            internal bool FocusIsMainEntrance;
            internal int Drawn, Failed;
            // Set by the pick loop when it really searched the drawn room for a mount.
            internal bool Searched;
            private Tile _origin;
            private int _spawnedBefore = -1;

            internal void Settle(int spawned)
            {
                if (_spawnedBefore < 0) return;
                if (spawned == _spawnedBefore)
                {
                    if (Searched) Failed++;
                }
                else if (_origin != null)
                {
                    Tile origin = _origin;
                    ExitViews.RemoveAll(v => ReferenceEquals(v.origin, origin));
                }
                _spawnedBefore = -1;
                Focus = null;
                _origin = null;
            }

            internal void Begin(int spawned, Vector3? focus, Tile origin)
            {
                Drawn++;
                Searched = false;
                _spawnedBefore = spawned;
                Focus = focus;
                _origin = origin;
            }
        }

        private RefillQueue BuildRefillQueue(
            IReadOnlyList<Tile> allTiles, List<CameraPick> rawPicks, List<CameraPick> orderedPicks,
            ISet<Tile> entranceTiles, ISet<Tile> fireExitTiles)
        {
            var queue = new RefillQueue();
            var used = new HashSet<Tile>();
            foreach (CameraPick pick in orderedPicks) used.Add(pick.Tile);
            foreach (CameraPick pick in rawPicks)
            {
                if (pick.Tile != null && used.Add(pick.Tile)) queue.Rooms.Add(pick);
            }
            for (int i = 0; i < allTiles.Count; i++)
            {
                Tile tile = allTiles[i];
                if (tile == null || used.Contains(tile)) continue;
                if (_filter.ShouldInclude(tile, out string reason, entranceTiles, fireExitTiles)) continue;
                if (reason == TileExclusionFilter.ReasonCorridor)
                    queue.Corridors.Add(MakeTilePick(tile, i, CameraPickReason.CorridorFallback));
            }
            Comparison<CameraPick> priority = CameraBudgetCapper.GetCapPriorityComparison(_config);
            queue.Rooms.Sort(priority);
            queue.Corridors.Sort(priority);
            return queue;
        }

        // Appends the next pick once the planned ones are used up and slots are still free.
        private bool TryDrawRefill(RefillQueue queue, List<CameraPick> orderedPicks, List<AcceptedPose> accepted)
        {
            queue.Settle(_spawnedCameras.Count);
            if (_spawnedCameras.Count >= _config.NormalizedMaximumCameraCount || queue.Failed >= MaxFailedRefills)
                return false;

            CameraPick next;
            if (queue.ExitViews.Count > 0)
            {
                var view = queue.ExitViews[0];
                queue.ExitViews.RemoveAt(0);
                next = view.pick;
                queue.Begin(_spawnedCameras.Count, view.focus, view.origin);
                queue.FocusIsMainEntrance = ReferenceEquals(view.origin, _mainEntranceTile);
            }
            else
            {
                List<CameraPick> pool = queue.Rooms.Count > 0 ? queue.Rooms : queue.Corridors;
                if (pool.Count == 0) return false;
                int best = FarthestFromCameras(pool, accepted);
                next = pool[best];
                pool.RemoveAt(best);
                queue.Begin(_spawnedCameras.Count, null, null);
            }
            orderedPicks.Add(next);
            return true;
        }

        private static int FarthestFromCameras(List<CameraPick> pool, List<AcceptedPose> accepted)
        {
            int best = 0, bestDistance = -1;
            for (int i = 0; i < pool.Count; i++)
            {
                Vector3 center = pool[i].Tile.Bounds.center;
                float nearest = float.PositiveInfinity;
                foreach (AcceptedPose pose in accepted)
                    nearest = Mathf.Min(nearest, (pose.Pos - center).sqrMagnitude);
                int distance = accepted.Count == 0 ? 0 : QuantizeDm(Mathf.Sqrt(nearest));
                if (distance <= bestDistance) continue;
                bestDistance = distance;
                best = i;
            }
            return best;
        }

        // A guaranteed room without a mount: the rooms next to it may see its door instead.
        private void QueueExitViews(RefillQueue queue, IReadOnlyList<Tile> allTiles, CameraPick failed)
        {
            if (!TryGetGuaranteedFocus(failed.Tile, out Vector3 focus) || failed.Tile.UsedDoorways == null) return;
            var seen = new HashSet<Tile> { failed.Tile };
            foreach (Doorway door in failed.Tile.UsedDoorways)
            {
                // A door leaf spawns into the passage after this pass and would shut the view.
                if (door == null || SpawnsDoor(door) || SpawnsDoor(door.ConnectedDoorway)) continue;
                Tile neighbour = door.ConnectedDoorway != null ? door.ConnectedDoorway.Tile : null;
                if (neighbour == null || !seen.Add(neighbour)) continue;
                if (TryFindSrcIndex(allTiles, neighbour, out int srcIndex))
                    queue.ExitViews.Add((MakeTilePick(neighbour, srcIndex, failed.Reason), focus, failed.Tile));
            }
        }

        private static bool SpawnsDoor(Doorway doorway)
        {
            if (doorway == null) return false;
            foreach (SpawnSyncedObject marker in doorway.GetComponentsInChildren<SpawnSyncedObject>(true))
                if (marker.spawnPrefab != null && marker.spawnPrefab.GetComponentInChildren<DoorLock>(true) != null) return true;
            return false;
        }

        // A stand-in shares its room with that room's own camera, so the bodies must stay apart.
        private static bool TooCloseToCamera(Vector3 position, List<AcceptedPose> accepted)
        {
            float clearance = 4f * SurfaceMount.CameraBodyOverlapHalfExtentsM.sqrMagnitude;
            foreach (AcceptedPose pose in accepted)
                if ((pose.Pos - position).sqrMagnitude < clearance) return true;
            return false;
        }

        // The point a guaranteed room's camera must watch: the main door, the apparatus or a fire exit.
        private bool TryGetGuaranteedFocus(Tile tile, out Vector3 focus)
        {
            focus = Vector3.zero;
            if (tile == null) return false;
            if (_hasMainEntrancePad && ReferenceEquals(tile, _mainEntranceTile))
                focus = _mainEntrancePadWorld + Vector3.up * 1.0f;
            else if (_hasApparatusTarget && ReferenceEquals(tile, _apparatusTile))
                focus = _apparatusWorldPosition + Vector3.up * 0.8f;
            else if (_fireExitPads.TryGetValue(tile, out Vector3 pad))
                focus = pad + Vector3.up * 1.0f;
            else
                return false;
            return true;
        }
    }
}
