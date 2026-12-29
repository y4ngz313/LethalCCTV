using System;
using System.Collections;
using System.Collections.Generic;
using System.Text;
using DunGen;
using UnityEngine;
using Y4NGZCompany.Facility.Cameras.Placement;
using Y4NGZCompany.ShipSystems.Surveillance;
using Y4NGZCompany.Facility.Interior.Placement.Authored;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Facility.Cameras
{
    public sealed partial class DungeonCameraSpawner
    {
        // P2.0 §6 — additive post-cap promotion layer. Pure function of
        // allTiles + the current orderedPicks; does NOT modify the
        // selector or the capper. Eviction order matches the active
        // CameraBudgetPriority (the same comparator the capper used to
        // truncate), so the survivors of this method are exactly the
        // set the capper would have produced at cap-1, plus the entrance.
        //
        // Constraints honored (per §6 sign-off):
        //   - One-for-one swap; never grows past the cap.
        //   - Deterministic eviction target (capper's sort is totally
        //     ordered on SrcIndex; same on host and client).
        //   - No-op when the entrance is already in orderedPicks
        //     (common case — emits the "none (already-picked)" log line).
        //   - Cap == 0 / empty pick set / no entrance found → no-op.
        private List<CameraPick> ApplyEntrancePromotion(
            IReadOnlyList<Tile> allTiles,
            List<CameraPick> orderedPicks)
        {
            // Prefer the tile the MAIN EntranceTeleport actually attributed to
            // (ground truth: the player walks in there) over EntranceRoom's
            // name/pathdepth heuristics; fall back to the heuristic pick when
            // attribution found nothing this roll.
            Placement.EntranceRoom.Result entranceResult;
            if (_mainEntranceTile != null && TryFindSrcIndex(allTiles, _mainEntranceTile, out int mainEntranceSrc))
            {
                entranceResult = new Placement.EntranceRoom.Result(
                    _mainEntranceTile, mainEntranceSrc, "teleport-attribution", "none", -1);
            }
            else
            {
                entranceResult = Placement.EntranceRoom.Pick(allTiles);
            }

            if (!entranceResult.Found)
            {
                if (_config.PlacementDebugLoggingEnabled.Value)
                    SurveillanceBootstrap.Log.LogInfo("[LethalCCTV] ENTRANCE_PROMOTION none (no entrance candidate found)");
                return orderedPicks;
            }

            return PromoteTile(orderedPicks, entranceResult.Tile, entranceResult.SrcIndex,
                CameraPickReason.EntrancePromotion,
                $"ENTRANCE_PROMOTION picked_by={entranceResult.PickedBy} token={entranceResult.MatchedToken} entranceDoor={entranceResult.EntranceDoorIdx}");
        }

        // Gives one room a camera slot that no later pass can take: an already picked room is
        // marked in place, a new one uses a free slot and evicts the lowest-priority
        // unpromoted pick only at the cap. Total-ordered, so every peer swaps the same room.
        private List<CameraPick> PromoteTile(
            List<CameraPick> orderedPicks, Tile tile, int srcIndex, CameraPickReason reason, string label)
        {
            bool debug = _config.PlacementDebugLoggingEnabled.Value;
            for (int i = 0; i < orderedPicks.Count; i++)
            {
                CameraPick pick = orderedPicks[i];
                if (!ReferenceEquals(pick.Tile, tile)) continue;
                // Objective markers may reach a client later than the host, so an objective room that is
                // already picked keeps the ordinary rules on every peer.
                if (!IsPromotedPick(pick.Reason) && reason != CameraPickReason.ObjectivePromotion)
                {
                    orderedPicks[i] = new CameraPick(pick.Tile, pick.Component, reason,
                        pick.Degree, pick.FootprintM2, pick.IsOnMainPath, pick.SrcIndex);
                }
                if (debug)
                    SurveillanceBootstrap.Log.LogInfo($"[LethalCCTV] {label} already-picked tile=idx{srcIndex} name={tile.name}");
                return orderedPicks;
            }

            int cap = _config.NormalizedMaximumCameraCount;
            if (cap <= 0) return orderedPicks;
            string evictedText = "none";
            var result = new List<CameraPick>(orderedPicks);
            // An objective room always swaps: a client that learns the marker later than the host must
            // still end with the same number of cameras, or it rejects the host's support cameras.
            if (result.Count >= cap || reason == CameraPickReason.ObjectivePromotion)
            {
                if (!TryPickEvictionTarget(orderedPicks, out CameraPick evicted))
                {
                    SurveillanceBootstrap.Log.LogInfo(
                        $"[LethalCCTV] {label} skipped (every slot is promoted) tile=idx{srcIndex} name={tile.name}");
                    return orderedPicks;
                }
                result.RemoveAll(p => ReferenceEquals(p.Tile, evicted.Tile));
                evictedText = $"idx{evicted.SrcIndex} name={evicted.Tile?.name}";
            }

            result.Add(MakeTilePick(tile, srcIndex, reason));
            result.Sort(ComparePicksForInstantiation);
            SurveillanceBootstrap.Log.LogInfo(
                $"[LethalCCTV] {label} evicted={evictedText} inserted=idx{srcIndex} name={tile.name}");
            return result;
        }

        private static CameraPick MakeTilePick(Tile tile, int srcIndex, CameraPickReason reason)
        {
            Bounds box = ComputeWorldAabbLocal(tile);
            if (box.size.sqrMagnitude < 1e-6f) box = FallbackBox(tile);
            return new CameraPick(
                tile,
                component: null,
                reason: reason,
                degree: tile.UsedDoorways != null ? tile.UsedDoorways.Count : 0,
                footprintM2: box.size.x * box.size.z,
                isOnMainPath: tile.Placement != null && tile.Placement.IsOnMainPath,
                srcIndex: srcIndex);
        }

        private List<CameraPick> ApplyApparatusPromotion(
            IReadOnlyList<Tile> allTiles,
            List<CameraPick> orderedPicks,
            IReadOnlyList<Vector3> apparatusPositions)
        {
            _apparatusTile = null;
            _apparatusWorldPosition = Vector3.zero;
            _hasApparatusTarget = false;

            if (allTiles == null || orderedPicks == null)
                return orderedPicks;
            if (!TryResolveApparatusPromotionTarget(
                    allTiles,
                    apparatusPositions,
                    out Tile apparatusTile,
                    out int apparatusSrcIndex,
                    out Vector3 apparatusPosition))
            {
                if (_config.PlacementDebugLoggingEnabled.Value)
                    SurveillanceBootstrap.Log.LogInfo("[LethalCCTV] APPARATUS_PROMOTION none (no facility apparatus found)");
                return orderedPicks;
            }

            _apparatusTile = apparatusTile;
            _apparatusWorldPosition = apparatusPosition;
            _hasApparatusTarget = true;

            return PromoteTile(orderedPicks, apparatusTile, apparatusSrcIndex, CameraPickReason.ApparatusPromotion,
                $"APPARATUS_PROMOTION pos=({apparatusPosition.x:F2},{apparatusPosition.y:F2},{apparatusPosition.z:F2})");
        }

        // Mainframe-room coverage guarantee, mirroring ApplyFireExitPromotion.
        // The mainframe is an authored injected tile owned by the LGUContractHUD
        // module; this assembly cannot reference that type, so the tile is
        // identified structurally: a component named MainframeAuthoredTileMarker
        // or the authored-template token stamped into the tile prefab's name.
        // Both are seed-stable and identical on host and clients.
        private List<CameraPick> ApplyMainframePromotion(
            IReadOnlyList<Tile> allTiles,
            List<CameraPick> orderedPicks)
        {
            if (allTiles == null || orderedPicks == null)
                return orderedPicks;

            Tile mainframeTile = null;
            int mainframeSrcIndex = -1;
            for (int i = 0; i < allTiles.Count; i++)
            {
                Tile candidate = allTiles[i];
                if (candidate == null || !IsMainframeTile(candidate))
                    continue;
                mainframeTile = candidate;
                mainframeSrcIndex = i;
                break;
            }

            if (mainframeTile == null)
            {
                if (_config.PlacementDebugLoggingEnabled.Value)
                    SurveillanceBootstrap.Log.LogInfo("[LethalCCTV] MAINFRAME_PROMOTION none (no mainframe tile on this interior)");
                return orderedPicks;
            }

            return PromoteTile(orderedPicks, mainframeTile, mainframeSrcIndex,
                CameraPickReason.MainframePromotion, "MAINFRAME_PROMOTION");
        }

        private static bool IsMainframeTile(Tile tile)
        {
            if (tile == null) return false;
            string tileName = tile.name ?? string.Empty;
            if (tileName.IndexOf("MainframeAuthoredTemplate", StringComparison.OrdinalIgnoreCase) >= 0)
                return true;

            Component[] components = tile.GetComponents<Component>();
            for (int i = 0; i < components.Length; i++)
            {
                Component component = components[i];
                if (component != null && component.GetType().Name == "MainframeAuthoredTileMarker")
                    return true;
            }
            return false;
        }

        private List<CameraPick> ApplyObjectivePromotion(
            IReadOnlyList<Tile> allTiles,
            List<CameraPick> orderedPicks)
        {
            if (allTiles == null || orderedPicks == null)
                return orderedPicks;

            if (!TryResolveObjectivePromotionTarget(allTiles, out Tile objectiveTile, out int objectiveSrcIndex, out ContractObjectiveProvider.MarkerSnapshot marker))
                return orderedPicks;

            return PromoteTile(orderedPicks, objectiveTile, objectiveSrcIndex, CameraPickReason.ObjectivePromotion,
                $"OBJECTIVE_PROMOTION marker='{marker.Label}' pos=({marker.Position.x:F2},{marker.Position.y:F2},{marker.Position.z:F2})");
        }

        // Fire-exit coverage guarantee. Fire-exit tiles are excluded by TileExclusionFilter,
        // so without this pass the selector can never place a camera on one. Every exit room
        // is promoted, in allTiles order (identical on host and clients).
        private List<CameraPick> ApplyFireExitPromotion(
            IReadOnlyList<Tile> allTiles,
            List<CameraPick> orderedPicks,
            ISet<Tile> fireExitTiles)
        {
            if (allTiles == null || orderedPicks == null)
                return orderedPicks;

            if (fireExitTiles == null || fireExitTiles.Count == 0)
            {
                if (_config.PlacementDebugLoggingEnabled.Value)
                    SurveillanceBootstrap.Log.LogInfo("[LethalCCTV] FIREEXIT_PROMOTION none (no fire-exit tiles on this interior)");
                return orderedPicks;
            }

            for (int i = 0; i < allTiles.Count; i++)
            {
                Tile candidate = allTiles[i];
                if (candidate != null && fireExitTiles.Contains(candidate))
                    orderedPicks = PromoteTile(orderedPicks, candidate, i, CameraPickReason.FireExitPromotion, "FIREEXIT_PROMOTION");
            }
            return orderedPicks;
        }

        // Shared eviction-target selection for the promotion passes. Sorts
        // a clone by the active capper-priority comparator and walks from
        // the lowest-priority end, skipping picks that were themselves
        // inserted by a promotion — a guarantee established by one pass
        // must survive every later pass. Returns false when every pick is
        // promoted (tiny caps); the caller skips its promotion to honor
        // the cap budget.
        private bool TryPickEvictionTarget(List<CameraPick> orderedPicks, out CameraPick evicted)
        {
            Comparison<CameraPick> capCmp = CameraBudgetCapper.GetCapPriorityComparison(_config);
            List<CameraPick> byPriority = new List<CameraPick>(orderedPicks);
            byPriority.Sort(capCmp);
            for (int i = byPriority.Count - 1; i >= 0; i--)
            {
                if (IsPromotedPick(byPriority[i].Reason))
                    continue;
                evicted = byPriority[i];
                return true;
            }
            evicted = default;
            return false;
        }

        // ALWAYS-ON warning: a promotion pass reserved this room a camera and
        // the mount pipeline still couldn't place one. Every such miss must be
        // visible without debug logging, because the user-facing symptom
        // ("no camera in the mainframe/entrance/objective room") is otherwise
        // indistinguishable from the promotion never having run.
        private static void WarnPromotedPickUnmounted(CameraPick pick, string reason)
        {
            SurveillanceBootstrap.Log.LogWarning(
                $"[LethalCCTV] PROMOTED_PICK_UNMOUNTED reason={reason} promotion={pick.Reason} tile=idx{pick.SrcIndex} name={pick.Tile?.name}");
        }

        private static bool IsPromotedPick(CameraPickReason reason)
        {
            return reason == CameraPickReason.EntrancePromotion
                || reason == CameraPickReason.ApparatusPromotion
                || reason == CameraPickReason.MainframePromotion
                || reason == CameraPickReason.ObjectivePromotion
                || reason == CameraPickReason.FireExitPromotion;
        }

        private static bool TryFindSrcIndex(IReadOnlyList<Tile> allTiles, Tile tile, out int srcIndex)
        {
            srcIndex = -1;
            if (allTiles == null || tile == null) return false;
            for (int i = 0; i < allTiles.Count; i++)
            {
                if (ReferenceEquals(allTiles[i], tile))
                {
                    srcIndex = i;
                    return true;
                }
            }
            return false;
        }

        private bool TryResolveObjectivePromotionTarget(
            IReadOnlyList<Tile> allTiles,
            out Tile objectiveTile,
            out int objectiveSrcIndex,
            out ContractObjectiveProvider.MarkerSnapshot marker)
        {
            objectiveTile = null;
            objectiveSrcIndex = -1;
            marker = default;

            IReadOnlyList<ContractObjectiveProvider.MarkerSnapshot> markers = ContractObjectiveProvider.GetMarkers();
            if (markers == null || markers.Count == 0)
                return false;

            for (int i = 0; i < markers.Count; i++)
            {
                ContractObjectiveProvider.MarkerSnapshot current = markers[i];
                if (current.IsComplete)
                    continue;

                if (!TryFindTileForMarker(allTiles, current.Position, out objectiveTile, out objectiveSrcIndex))
                    continue;

                marker = current;
                return true;
            }

            return false;
        }

        // #1283: the positions come from the SpawnSyncedObject markers
        // (CollectSpawnMarkerInputs); the LungProp itself is network-spawned after the
        // dungeon-finished event. A freshly spawned apparatus is never in the ship room or
        // the elevator, so every marker position is a facility apparatus.
        private static bool TryResolveApparatusPromotionTarget(
            IReadOnlyList<Tile> allTiles,
            IReadOnlyList<Vector3> apparatusPositions,
            out Tile apparatusTile,
            out int apparatusSrcIndex,
            out Vector3 apparatusPosition)
        {
            apparatusTile = null;
            apparatusSrcIndex = -1;
            apparatusPosition = Vector3.zero;
            if (allTiles == null || allTiles.Count == 0 || apparatusPositions == null)
                return false;

            for (int i = 0; i < apparatusPositions.Count; i++)
            {
                Vector3 position = apparatusPositions[i];
                if (!TryFindTileForMarker(allTiles, position, out Tile tile, out int srcIndex))
                    continue;
                Vector3 closest = tile.Bounds.ClosestPoint(position);
                if (Vector3.SqrMagnitude(closest - position) > 16f)
                    continue;

                bool better = apparatusTile == null || srcIndex < apparatusSrcIndex;
                if (!better && srcIndex == apparatusSrcIndex)
                {
                    int cmp = QuantizeDm(position.x).CompareTo(QuantizeDm(apparatusPosition.x));
                    if (cmp == 0) cmp = QuantizeDm(position.z).CompareTo(QuantizeDm(apparatusPosition.z));
                    if (cmp == 0) cmp = QuantizeDm(position.y).CompareTo(QuantizeDm(apparatusPosition.y));
                    better = cmp < 0;
                }
                if (!better)
                    continue;

                apparatusTile = tile;
                apparatusSrcIndex = srcIndex;
                apparatusPosition = position;
            }

            return apparatusTile != null;
        }

        private static bool TryFindTileForMarker(IReadOnlyList<Tile> allTiles, Vector3 markerPosition, out Tile tile, out int srcIndex)
        {
            tile = null;
            srcIndex = -1;
            if (allTiles == null || allTiles.Count == 0)
                return false;

            for (int i = 0; i < allTiles.Count; i++)
            {
                Tile candidate = allTiles[i];
                if (candidate == null)
                    continue;
                if (!candidate.Bounds.Contains(markerPosition))
                    continue;

                tile = candidate;
                srcIndex = i;
                return true;
            }

            float bestDistance = float.MaxValue;
            for (int i = 0; i < allTiles.Count; i++)
            {
                Tile candidate = allTiles[i];
                if (candidate == null)
                    continue;

                Vector3 closest = candidate.Bounds.ClosestPoint(markerPosition);
                float distance = Vector3.SqrMagnitude(closest - markerPosition);
                if (distance >= bestDistance)
                    continue;

                bestDistance = distance;
                tile = candidate;
                srcIndex = i;
            }

            return tile != null;
        }

    }
}
