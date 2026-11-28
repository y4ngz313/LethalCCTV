using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Facility.Security.Drone
{
    internal readonly struct BayCandidate
    {
        public readonly FleetPoint Position;
        public readonly float HeightAboveFloor;
        public readonly bool StructuralWall;

        public BayCandidate(FleetPoint position, float heightAboveFloor, bool structuralWall)
        {
            Position = position;
            HeightAboveFloor = heightAboveFloor;
            StructuralWall = structuralWall;
        }
    }

    /// <summary>
    /// One bay pass's counters. Tile skips count once per tile, floor and wall misses once per probe, and the
    /// rejected buckets once per wall the probe reached.
    /// </summary>
    internal sealed class DroneBayPassStats
    {
        internal int Requested;
        internal int Placed;
        internal int Candidates;
        internal bool PrefabMissing;
        internal int SkippedExcluded;
        internal int SkippedEntrance;
        internal int SkippedUnreachable;
        internal int NoFloorSample;
        internal int NoWallHit;
        internal int WallTooNear;
        internal int SameTileSpacing;
        internal int RejectedHeight;
        internal int RejectedStructural;
        internal int RejectedSupportDistance;
        internal int RejectedClearance;
        internal int RejectedNavMesh;
    }

    internal static class SecurityDroneBayPlacementRules
    {
        internal const float MinMountHeightMeters = 1.6f;
        internal const float MaxMountHeightMeters = 2.2f;
        internal const float MinSupportDistanceMeters = 8f;
        internal const float MinBaySpacingMeters = 8f;

        internal static bool IsMountHeightValid(float heightAboveFloor)
        {
            return heightAboveFloor >= MinMountHeightMeters && heightAboveFloor <= MaxMountHeightMeters;
        }

        internal static bool IsClearOf(FleetPoint candidate, IReadOnlyList<FleetPoint> others, float minDistance)
        {
            for (int i = 0; i < others.Count; i++)
            {
                if (!(FleetPoint.Distance(candidate, others[i]) >= minDistance))
                    return false;
            }
            return true;
        }

        internal static List<int> SelectBays(IReadOnlyList<BayCandidate> candidates, IReadOnlyList<FleetPoint> supports, int count)
        {
            var selected = new List<int>(Math.Max(0, Math.Min(count, candidates.Count)));
            for (int i = 0; i < candidates.Count && selected.Count < count; i++)
            {
                BayCandidate candidate = candidates[i];
                if (!candidate.StructuralWall || !IsMountHeightValid(candidate.HeightAboveFloor) ||
                    !IsClearOf(candidate.Position, supports, MinSupportDistanceMeters))
                    continue;

                bool spaced = true;
                for (int j = 0; j < selected.Count; j++)
                {
                    if (!(FleetPoint.Distance(candidate.Position, candidates[selected[j]].Position) >= MinBaySpacingMeters))
                    {
                        spaced = false;
                        break;
                    }
                }
                if (spaced)
                    selected.Add(i);
            }
            return selected;
        }

        // With no bay, a drone rung on a round whose security is active falls back to a vanilla vent; that is worth a warning.
        internal static bool ShouldWarnNoBays(bool droneEnabled, bool securityActive, int placed)
        {
            return droneEnabled && securityActive && placed <= 0;
        }

        internal static string FormatPassSummary(DroneBayPassStats stats)
        {
            string head = stats.PrefabMissing
                ? $"Placed {stats.Placed}/{stats.Requested} drone bays: no bay prefab in the fixture bundle"
                : $"Placed {stats.Placed}/{stats.Requested} drone bays";
            return head
                + $" (candidates {stats.Candidates}; tiles skipped: excluded {stats.SkippedExcluded}, entrance {stats.SkippedEntrance}, "
                + $"unreachable {stats.SkippedUnreachable}; probes failed: no-floor-sample {stats.NoFloorSample}, "
                + $"no-wall-hit {stats.NoWallHit}, wall-too-near {stats.WallTooNear}, same-tile-spacing {stats.SameTileSpacing}; "
                + $"rejected: height {stats.RejectedHeight}, structural {stats.RejectedStructural}, "
                + $"support-distance {stats.RejectedSupportDistance}, clearance {stats.RejectedClearance}, navmesh {stats.RejectedNavMesh}).";
        }
    }
}
