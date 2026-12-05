using System;
using System.Collections;
using System.Collections.Generic;
using DunGen;
using UnityEngine;
using UnityEngine.AI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Facility.Interior.Placement;
using Y4NGZCompany.Facility.Security;
using Y4NGZCompany.Facility.Security.Drone;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.Facility.Interior
{
    // The Security Drone bay section. Bays are wall fixtures the host places once per
    // round, after the stash/mainframe placement (their positions are the support points the
    // bays keep away from) and before camera coverage, so no camera pose is ever derived from a bay.
    internal static partial class InteriorSupportSpawner
    {
        private const string DroneBayAssetName = SecurityDroneNodes.BayPrefab;
        private const string DroneBayReservationSource = "security-drone-bay";

        // Bay plate is 0.9 x 0.7 m; the structural probe grid is widened by a small margin.
        private const float DroneBayPlateHalfWidth = 0.45f;
        private const float DroneBayPlateHalfHeight = 0.35f;
        private const float DroneBayPatchMargin = 0.05f;
        private const float DroneBayWallNormalMaxUp = 0.15f;
        private const float DroneBayMinWallDistance = 0.6f;
        private const float DroneBayNudgeMeters = 0.005f;
        // Plate swing plus launch: a 1.0 m deep box in front of the wall, clear of the wall surface.
        private const float DroneBayClearanceDepth = 1.0f;
        private const float DroneBayClearanceWallGap = 0.06f;
        private const float DroneBayNavMeshSnapMeters = 1.5f;
        private const float DroneBayFloorProbeInsetMeters = 0.3f;
        private const int DroneBayFloorSamplesPerTile = 4;
        private const int DroneBayMaxCandidatesPerTile = 2;
        private const int DroneBayMaxCandidates = 40;
        private const float DroneBaySameTileMinSeparation = 3f;

        // The reservation box is centred on the pivot's height and pushed out of the wall so it
        // covers the plate and the launch lane (about -0.05 to 0.95 m from the wall with padding).
        private const float DroneBayReservationForwardShift = 0.45f;
        private static readonly FixtureFootprint DroneBayFootprint = new FixtureFootprint(
            Vector3.forward,
            Vector3.back,
            Vector3.up,
            new Vector3(0.9f, 0.7f, 0.8f),
            0f,
            -0.35f,
            0.5f,
            1.0f);

        private static GameObject _droneBayPrefab;

        private sealed class DroneBaySpot
        {
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal string TileName;
            internal BayCandidate Candidate;
        }

        // Always registered, regardless of the Security Drone config: every peer must hold the same
        // network prefab list (the stable hash comes from the asset name).
        private static void EnsureDroneBayPrefabRegistered()
        {
            if (_droneBayPrefab != null)
                return;

            try
            {
                GameObject prefab = LoadBundledFixturePrefab<SecurityDroneBay>(DroneBayAssetName);
                if (prefab == null)
                {
                    CctvModuleConfig.Log?.LogWarning(
                        $"[SecurityDrone] '{DroneBayAssetName}' was not found in the fixture bundle; no drone bays will be placed.");
                    return;
                }

                RegisterRuntimePrefab(prefab);
                _droneBayPrefab = prefab;
            }
            catch (Exception ex)
            {
                CctvModuleConfig.Log?.LogWarning($"[SecurityDrone] Drone bay prefab warm-up failed: {ex.Message}");
            }
        }

        // Drone bay pass for the support coroutine; the caller yields what this yields. The work that
        // can throw lives in non-iterator helpers (an iterator cannot yield inside try/catch), so the
        // routine itself stays throw-free and the round pass is never aborted by a bay failure.
        private static IEnumerator SpawnDroneBaysRoutine(
            List<PlacementPose> supportPoses,
            Func<bool> shouldYield,
            DroneBayPassStats stats)
        {
            if (!CctvNetworkRole.IsServer() || !SecurityDroneSettings.Enabled)
                yield break;

            stats.Requested = SecurityDroneSettings.BaysPerInterior;
            if (_droneBayPrefab == null)
                EnsureDroneBayPrefabRegistered();
            if (_droneBayPrefab == null)
            {
                // Still summarised, so a round with security active and no bay prefab warns like any empty pass.
                stats.PrefabMissing = true;
                LogDroneBaySummary(stats);
                yield break;
            }

            var spots = new List<DroneBaySpot>(DroneBayMaxCandidates);
            List<Tile> tiles = BuildSeededDroneBayTileOrder(out List<Vector3> entrances, out System.Random rng);
            for (int i = 0; i < tiles.Count && spots.Count < DroneBayMaxCandidates; i++)
            {
                CollectDroneBayCandidatesForTile(tiles[i], entrances, rng, spots, stats);
                if (shouldYield != null && shouldYield())
                    yield return null;
            }

            var supports = new List<FleetPoint>(supportPoses != null ? supportPoses.Count : 0);
            if (supportPoses != null)
            {
                for (int i = 0; i < supportPoses.Count; i++)
                    supports.Add(ToFleetPoint(supportPoses[i].Position));
            }

            for (int i = 0; i < spots.Count; i++)
            {
                if (!SecurityDroneBayPlacementRules.IsClearOf(
                        spots[i].Candidate.Position, supports, SecurityDroneBayPlacementRules.MinSupportDistanceMeters))
                    stats.RejectedSupportDistance++;
            }

            // Each round of SelectBays may lose a candidate to its reservation or spawn; the lost
            // ones leave the pool and the already placed bays join the supports (MinBaySpacing equals
            // MinSupportDistance), so the next round only fills the shortfall.
            var pool = new List<DroneBaySpot>(spots);
            while (stats.Placed < stats.Requested && pool.Count > 0)
            {
                bool anyLost = PlaceNextDroneBays(pool, supports, stats);
                if (!anyLost)
                    break;
                if (shouldYield != null && shouldYield())
                    yield return null;
            }

            LogDroneBaySummary(stats);
        }

        private static List<Tile> BuildSeededDroneBayTileOrder(out List<Vector3> entrances, out System.Random rng)
        {
            rng = new System.Random(BuildSelectionSeed("security-drone-bays"));
            entrances = null;
            var tiles = new List<Tile>();
            try
            {
                Dungeon dungeon = RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
                if (dungeon?.AllTiles == null || dungeon.AllTiles.Count == 0)
                    return tiles;

                entrances = InteriorAnchorService.GetInteriorEntrancePositions();
                for (int i = 0; i < dungeon.AllTiles.Count; i++)
                {
                    Tile tile = dungeon.AllTiles[i];
                    if (tile != null)
                        tiles.Add(tile);
                }
                Shuffle(tiles, rng);
            }
            catch (Exception ex)
            {
                CctvModuleConfig.Log?.LogWarning($"[SecurityDrone] Drone bay tile enumeration failed: {ex.Message}");
                tiles.Clear();
            }
            return tiles;
        }

        private static void CollectDroneBayCandidatesForTile(
            Tile tile,
            List<Vector3> entrances,
            System.Random rng,
            List<DroneBaySpot> spots,
            DroneBayPassStats stats)
        {
            try
            {
                StartOfRound sor = StartOfRound.Instance;
                if (sor == null || tile == null)
                    return;
                // Each skip is counted, so an empty pass names the gate that emptied it.
                if (InteriorAnchorService.IsTileExcludedFromPlacement(tile))
                {
                    stats.SkippedExcluded++;
                    return;
                }
                if (PlacementValidator.IsEntranceTile(tile, entrances))
                {
                    stats.SkippedEntrance++;
                    return;
                }
                // Keep security drone bays in real rooms whenever the interior has rooms,
                // rather than mounting them in hallways and narrow corridor junctions.
                Dungeon surveyDungeon = RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
                if (InteriorSurvey.HasAnyRoom(surveyDungeon) && !TileRoomClassifierRuntime.IsRoom(tile, strictShape: true))
                {
                    stats.SkippedExcluded++;
                    return;
                }
                if (!InteriorAnchorService.IsTileReachableFromEntrance(tile, entrances))
                {
                    stats.SkippedUnreachable++;
                    return;
                }

                int mask = sor.collidersAndRoomMaskAndDefault;
                Bounds bounds = tile.Bounds;
                Transform basis = tile.transform;
                Vector3[] directions = { basis.forward, basis.right, -basis.forward, -basis.right };
                int directionStart = rng.Next(directions.Length);
                int addedForTile = 0;
                int firstSpotOfTile = spots.Count;

                for (int sample = 0; sample < DroneBayFloorSamplesPerTile && addedForTile < DroneBayMaxCandidatesPerTile; sample++)
                {
                    Vector3 around = bounds.center;
                    if (sample > 0)
                    {
                        around.x += ((float)rng.NextDouble() - 0.5f) * bounds.size.x * 0.8f;
                        around.z += ((float)rng.NextDouble() - 0.5f) * bounds.size.z * 0.8f;
                    }
                    if (!InteriorAnchorService.TryResolveFloorPosition(around, out Vector3 floor)
                        || !NavMesh.SamplePosition(floor, out NavMeshHit floorNav, 2f, NavMesh.AllAreas))
                    {
                        stats.NoFloorSample++;
                        continue;
                    }

                    for (int d = 0; d < directions.Length && addedForTile < DroneBayMaxCandidatesPerTile; d++)
                    {
                        Vector3 direction = directions[(directionStart + d) % directions.Length];
                        direction.y = 0f;
                        if (direction.sqrMagnitude < 1e-4f)
                            continue;
                        direction.Normalize();

                        float mountHeight = SecurityDroneBayPlacementRules.MinMountHeightMeters
                            + (float)rng.NextDouble()
                            * (SecurityDroneBayPlacementRules.MaxMountHeightMeters - SecurityDroneBayPlacementRules.MinMountHeightMeters);
                        if (!TryBuildDroneBaySpot(tile, floorNav.position, direction, mountHeight, mask, stats, out DroneBaySpot spot))
                            continue;

                        if (IsTooCloseToEarlierBaySpot(spots, firstSpotOfTile, spot.Position))
                        {
                            stats.SameTileSpacing++;
                            continue;
                        }

                        spots.Add(spot);
                        stats.Candidates++;
                        addedForTile++;
                        if (spots.Count >= DroneBayMaxCandidates)
                            return;
                    }
                }
            }
            catch (Exception ex)
            {
                if (LogGate.Once("LethalCCTV.DroneBays.tileProbe"))
                    CctvModuleConfig.Log?.LogWarning($"[SecurityDrone] Drone bay probe failed on tile '{FormatTileName(tile)}'; that tile gets no drone bay this round and later tile failures log at Debug; check the Debug log for the exception.");
                CctvModuleConfig.Log?.LogDebug($"[SecurityDrone] Drone bay probe failed on tile '{FormatTileName(tile)}': {ex}");
            }
        }

        private static bool IsTooCloseToEarlierBaySpot(List<DroneBaySpot> spots, int fromIndex, Vector3 position)
        {
            for (int i = fromIndex; i < spots.Count; i++)
            {
                if ((spots[i].Position - position).sqrMagnitude
                    < DroneBaySameTileMinSeparation * DroneBaySameTileMinSeparation)
                    return true;
            }
            return false;
        }

        // Cheap checks first; the structural patch (a grid of raycasts) runs last.
        private static bool TryBuildDroneBaySpot(
            Tile tile,
            Vector3 floor,
            Vector3 direction,
            float mountHeight,
            int mask,
            DroneBayPassStats stats,
            out DroneBaySpot spot)
        {
            spot = null;
            Vector3 origin = new Vector3(floor.x, floor.y + mountHeight, floor.z);
            if (!Physics.Raycast(origin, direction, out RaycastHit hit, MountSearchDistance, mask, QueryTriggerInteraction.Ignore))
            {
                stats.NoWallHit++;
                return false;
            }
            if (hit.distance < DroneBayMinWallDistance)
            {
                stats.WallTooNear++;
                return false;
            }
            if (!InteriorSurvey.IsRenderedWallCollider(hit.collider))
            {
                stats.RejectedStructural++;
                return false;
            }

            Vector3 normal = hit.normal;
            Vector3 flat = new Vector3(normal.x, 0f, normal.z);
            if (Mathf.Abs(normal.y) > DroneBayWallNormalMaxUp || flat.sqrMagnitude < 1e-4f
                || Vector3.Dot(flat.normalized, direction) > -0.7f)
            {
                stats.RejectedStructural++;
                return false;
            }
            flat.Normalize();

            // Measured height: the real floor in front of the wall, not the sampled floor point.
            Vector3 front = hit.point + flat * DroneBayFloorProbeInsetMeters;
            if (!Physics.Raycast(front, Vector3.down, out RaycastHit floorHit, mountHeight + 1.5f, mask, QueryTriggerInteraction.Ignore)
                || floorHit.normal.y < 0.7f
                || !SecurityDroneBayPlacementRules.IsMountHeightValid(hit.point.y - floorHit.point.y))
            {
                stats.RejectedHeight++;
                return false;
            }

            Vector3 frontFloor = new Vector3(hit.point.x + flat.x, floorHit.point.y, hit.point.z + flat.z);
            if (!NavMesh.SamplePosition(frontFloor, out _, DroneBayNavMeshSnapMeters, NavMesh.AllAreas))
            {
                stats.RejectedNavMesh++;
                return false;
            }

            Quaternion rotation = Quaternion.LookRotation(flat, Vector3.up);
            Vector3 clearCenter = hit.point + flat * (DroneBayClearanceWallGap + DroneBayClearanceDepth * 0.5f);
            Vector3 clearHalf = new Vector3(
                DroneBayPlateHalfWidth + DroneBayPatchMargin,
                DroneBayPlateHalfHeight + DroneBayPatchMargin,
                DroneBayClearanceDepth * 0.5f);
            if (Physics.CheckBox(clearCenter, clearHalf, rotation, mask, QueryTriggerInteraction.Ignore))
            {
                stats.RejectedClearance++;
                return false;
            }

            var patchHalf = new Vector2(DroneBayPlateHalfWidth + DroneBayPatchMargin, DroneBayPlateHalfHeight + DroneBayPatchMargin);
            if (!PlacementValidator.IsStructuralPatch(in hit, patchHalf, mask, out _))
            {
                stats.RejectedStructural++;
                return false;
            }

            Vector3 position = hit.point + flat * DroneBayNudgeMeters;
            spot = new DroneBaySpot
            {
                Position = position,
                Rotation = rotation,
                TileName = tile != null ? tile.name : "unknown",
                Candidate = new BayCandidate(ToFleetPoint(position), hit.point.y - floorHit.point.y, true),
            };
            return true;
        }

        // One selection round. Returns true when at least one chosen candidate could not be reserved
        // or spawned (the shortfall is retried from the remaining pool).
        private static bool PlaceNextDroneBays(List<DroneBaySpot> pool, List<FleetPoint> supports, DroneBayPassStats stats)
        {
            bool anyLost = false;
            try
            {
                var candidates = new List<BayCandidate>(pool.Count);
                for (int i = 0; i < pool.Count; i++)
                    candidates.Add(pool[i].Candidate);

                List<int> chosen = SecurityDroneBayPlacementRules.SelectBays(candidates, supports, stats.Requested - stats.Placed);
                if (chosen.Count == 0)
                {
                    pool.Clear();
                    return false;
                }

                for (int i = 0; i < chosen.Count; i++)
                {
                    DroneBaySpot spot = pool[chosen[i]];
                    if (!TryReserveAndSpawnDroneBay(spot, stats))
                    {
                        anyLost = true;
                        continue;
                    }

                    stats.Placed++;
                    supports.Add(spot.Candidate.Position);
                }

                chosen.Sort();
                for (int i = chosen.Count - 1; i >= 0; i--)
                    pool.RemoveAt(chosen[i]);
            }
            catch (Exception ex)
            {
                CctvModuleConfig.Log?.LogWarning($"[SecurityDrone] Drone bay selection failed: {ex.Message}");
                pool.Clear();
                return false;
            }
            return anyLost;
        }

        // The reservation is claimed only for a bay that is about to spawn and released again
        // when the spawn fails, so a rejected candidate never holds volume.
        private static bool TryReserveAndSpawnDroneBay(DroneBaySpot spot, DroneBayPassStats stats)
        {
            int ordinal = stats.Placed + 1;
            Vector3 forward = spot.Rotation * Vector3.forward;
            if (!FixtureReservationRegistry.TryReserve(
                    $"Drone bay {ordinal}",
                    DroneBayReservationSource,
                    DroneBayFootprint,
                    spot.Position + forward * DroneBayReservationForwardShift,
                    spot.Rotation,
                    out FixtureReservationHandle handle,
                    out FixtureReservationConflict conflict))
            {
                stats.RejectedClearance++;
                CctvModuleConfig.Log?.LogInfo(
                    $"[SecurityDrone] Drone bay in '{spot.TileName}' lost its reservation: {conflict.ToDiagnosticString()}.");
                return false;
            }

            if (SpawnFixture(_droneBayPrefab, spot.Position, spot.Rotation, $"DroneBay{ordinal}", spot.TileName))
                return true;

            FixtureReservationRegistry.Release(handle);
            return false;
        }

        private static void LogDroneBaySummary(DroneBayPassStats stats)
        {
            string summary = "[SecurityDrone] " + SecurityDroneBayPlacementRules.FormatPassSummary(stats);
            // The profile is rolled just before the bay pass, so this round's verdict is already published.
            SecurityProfile profile = CctvSecurityState.Current;
            if (SecurityDroneBayPlacementRules.ShouldWarnNoBays(SecurityDroneSettings.Enabled, profile.Known && profile.Active, stats.Placed))
                CctvModuleConfig.Log?.LogWarning(summary + " Security is active and the Security Drone is enabled, so a drone rung falls back to the nearest vanilla vent, if the interior has one.");
            else
                CctvModuleConfig.Log?.LogInfo(summary);
        }

        private static FleetPoint ToFleetPoint(Vector3 value)
        {
            return new FleetPoint(value.x, value.y, value.z);
        }
    }
}
