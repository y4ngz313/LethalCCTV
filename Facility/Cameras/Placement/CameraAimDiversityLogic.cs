using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Facility.Cameras.Placement
{
    // How a camera is mounted, as the aim-diversity rules compare it (#1741).
    internal enum PlacementMountClass { Wall, Ceiling, Corner, DoorwayHeader }

    // Unity-free 3-vector so CctvGameplayRegression can link this file.
    internal readonly struct AimVector
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Z;

        public AimVector(float x, float y, float z)
        {
            X = x;
            Y = y;
            Z = z;
        }
    }

    // One accepted camera pose as the aim-diversity rules see it.
    internal readonly struct PlacedAimPose
    {
        public readonly AimVector Position;
        public readonly AimVector Forward;      // world
        public readonly AimVector LocalForward; // tile-local, normalized
        public readonly PlacementMountClass MountClass;
        public readonly string NormalizedTileName;

        public PlacedAimPose(
            AimVector position, AimVector forward, AimVector localForward,
            PlacementMountClass mountClass, string normalizedTileName)
        {
            Position = position;
            Forward = forward;
            LocalForward = localForward;
            MountClass = mountClass;
            NormalizedTileName = normalizedTileName;
        }
    }

    // Pure placement-variety rules (#1741). Cross-instance dedup keeps a later copy of the
    // same tile prefab from repeating an earlier copy's tile-local view; the diversity term
    // penalises nearby same-mount cameras aiming the same way and rewards aiming at a
    // doorway no camera covers yet. Depends only on its inputs, so every peer agrees.
    internal static class CameraAimDiversityLogic
    {
        internal const float CrossInstanceMinAimDeltaDeg = 35f;
        internal const float DiversityRadiusM = 18f;
        internal const float DiversityFloorBandM = 4f;
        internal const float DiversityAimToleranceDeg = 25f;
        internal const float DiversityPenaltyPerNeighbour = 200f;
        internal const int DiversityMaxPenalisedNeighbours = 2;
        internal const float DoorwayCoverageBonus = 150f;

        // Half horizontal FOV of a feed: 75 degree vertical FOV at a 4:3 aspect.
        internal static readonly float FeedHalfHorizontalFovDeg =
            (float)(Math.Atan(Math.Tan(37.5 * Math.PI / 180.0) * 4.0 / 3.0) * 180.0 / Math.PI);

        internal const string DoorwayHeaderAimProfile = "hallway-doorway-header";

        // Reviewed records keep the mount mode, the packed corner id
        // (kind*100 + origin*10 + dir, kind 1 = corner) and the aim profile.
        internal static PlacementMountClass ClassifyReviewed(bool ceilingMount, int placementCornerId, string aimProfile)
        {
            if (string.Equals(aimProfile, DoorwayHeaderAimProfile, StringComparison.Ordinal))
                return PlacementMountClass.DoorwayHeader;
            if (ceilingMount) return PlacementMountClass.Ceiling;
            if (placementCornerId >= 0 && placementCornerId <= 299 && placementCornerId / 100 == 1)
                return PlacementMountClass.Corner;
            return PlacementMountClass.Wall;
        }

        internal static bool ConflictsWithSameNameInstance(
            AimVector candidateLocalFwd,
            PlacementMountClass candidateMount,
            string normalizedName,
            IReadOnlyList<PlacedAimPose> placed)
        {
            return ConflictsWithSameNameInstance(
                candidateLocalFwd, candidateMount, normalizedName, placed, out _, out _);
        }

        // True when a placed pose on a tile with the same normalized name has the same mount
        // class and a tile-local aim within CrossInstanceMinAimDeltaDeg. minDeltaDeg is the
        // smallest tile-local aim angle to a same-name, same-mount pose (180 when none).
        internal static bool ConflictsWithSameNameInstance(
            AimVector candidateLocalFwd,
            PlacementMountClass candidateMount,
            string normalizedName,
            IReadOnlyList<PlacedAimPose> placed,
            out int sameNamePlaced,
            out float minDeltaDeg)
        {
            sameNamePlaced = 0;
            minDeltaDeg = 180f;
            if (string.IsNullOrEmpty(normalizedName) || placed == null) return false;

            for (int i = 0; i < placed.Count; i++)
            {
                PlacedAimPose p = placed[i];
                if (!string.Equals(p.NormalizedTileName, normalizedName, StringComparison.OrdinalIgnoreCase))
                    continue;
                sameNamePlaced++;
                if (p.MountClass != candidateMount) continue;
                float delta = AngleDeg(candidateLocalFwd, p.LocalForward);
                if (delta < minDeltaDeg) minDeltaDeg = delta;
            }

            return minDeltaDeg < CrossInstanceMinAimDeltaDeg;
        }

        // Index of the highest-scoring entry that does not conflict, else of the highest-scoring
        // entry, so a tile is never left uncovered; -1 when empty. Ties keep the lower index.
        // bestIndex is the highest-scoring entry regardless of conflicts.
        internal static int ChooseIndex(IReadOnlyList<float> scores, IReadOnlyList<bool> conflicts, out int bestIndex)
        {
            bestIndex = -1;
            int bestFree = -1;
            if (scores == null) return -1;

            for (int i = 0; i < scores.Count; i++)
            {
                float s = scores[i];
                if (bestIndex < 0 || s > scores[bestIndex])
                    bestIndex = i;
                bool conflict = conflicts != null && i < conflicts.Count && conflicts[i];
                if (!conflict && (bestFree < 0 || s > scores[bestFree]))
                    bestFree = i;
            }

            return bestFree >= 0 ? bestFree : bestIndex;
        }

        // Score delta for one procedural candidate against every camera placed so far.
        internal static float DiversityDelta(
            AimVector candidatePos,
            AimVector candidateFwd,
            PlacementMountClass candidateMount,
            bool hasAimDoorway,
            AimVector aimDoorwayPos,
            IReadOnlyList<PlacedAimPose> placed,
            float weight)
        {
            if (weight <= 0f) return 0f;

            int similar = 0;
            bool doorwayCovered = false;
            int count = placed != null ? placed.Count : 0;
            for (int i = 0; i < count; i++)
            {
                PlacedAimPose p = placed[i];
                if (p.MountClass == candidateMount &&
                    WithinNeighbourhood(candidatePos, p.Position) &&
                    AngleDeg(candidateFwd, p.Forward) <= DiversityAimToleranceDeg)
                {
                    similar++;
                }

                if (hasAimDoorway && !doorwayCovered && Covers(p, aimDoorwayPos))
                    doorwayCovered = true;
            }

            float delta = -DiversityPenaltyPerNeighbour * Math.Min(DiversityMaxPenalisedNeighbours, similar);
            if (hasAimDoorway && !doorwayCovered)
                delta += DoorwayCoverageBonus;
            return weight * delta;
        }

        // Unordered pairs of placed poses that share a neighbourhood and aim within
        // DiversityAimToleranceDeg of each other, whatever their mount class.
        internal static int CountSimilarPairs(IReadOnlyList<PlacedAimPose> placed)
        {
            if (placed == null) return 0;
            int pairs = 0;
            for (int i = 0; i < placed.Count; i++)
            {
                for (int j = i + 1; j < placed.Count; j++)
                {
                    if (WithinNeighbourhood(placed[i].Position, placed[j].Position) &&
                        AngleDeg(placed[i].Forward, placed[j].Forward) <= DiversityAimToleranceDeg)
                    {
                        pairs++;
                    }
                }
            }
            return pairs;
        }

        // A placed feed covers a point within the neighbourhood that lies inside its half
        // horizontal FOV cone.
        internal static bool Covers(in PlacedAimPose pose, AimVector point)
        {
            if (!WithinNeighbourhood(pose.Position, point)) return false;
            var toPoint = new AimVector(
                point.X - pose.Position.X, point.Y - pose.Position.Y, point.Z - pose.Position.Z);
            return AngleDeg(pose.Forward, toPoint) <= FeedHalfHorizontalFovDeg;
        }

        // Angle between two directions in degrees; 180 when either is zero length.
        internal static float AngleDeg(AimVector a, AimVector b)
        {
            double la = Math.Sqrt((double)a.X * a.X + (double)a.Y * a.Y + (double)a.Z * a.Z);
            double lb = Math.Sqrt((double)b.X * b.X + (double)b.Y * b.Y + (double)b.Z * b.Z);
            if (la < 1e-6 || lb < 1e-6) return 180f;
            double cos = ((double)a.X * b.X + (double)a.Y * b.Y + (double)a.Z * b.Z) / (la * lb);
            if (cos > 1.0) cos = 1.0;
            else if (cos < -1.0) cos = -1.0;
            return (float)(Math.Acos(cos) * 180.0 / Math.PI);
        }

        private static bool WithinNeighbourhood(AimVector a, AimVector b)
        {
            float dx = a.X - b.X;
            float dz = a.Z - b.Z;
            if (dx * dx + dz * dz > DiversityRadiusM * DiversityRadiusM) return false;
            return Math.Abs(a.Y - b.Y) <= DiversityFloorBandM;
        }
    }
}
