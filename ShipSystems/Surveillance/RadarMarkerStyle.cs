using System;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal enum RadarMarkerKind
    {
        Player, PlayerOtherFloor, Enemy, Objective, CameraActive, CameraIdle,
        MainEntrance, FireExit, Ship, Mainframe, Stash, Scrap, DroneBay
    }

    internal readonly struct RadarPoint
    {
        internal readonly float X, Y;
        internal RadarPoint(float x, float y) { X = x; Y = y; }
    }

    internal readonly struct RadarColor
    {
        internal readonly byte R, G, B, A;
        internal RadarColor(byte r, byte g, byte b, byte a = 255)
        { R = r; G = g; B = b; A = a; }
    }

    internal enum RadarContourMode { Fill, Stroke }

    internal readonly struct RadarContour
    {
        internal readonly RadarPoint[] Points;
        internal readonly RadarContourMode Mode;
        internal readonly bool Closed;
        internal RadarContour(RadarContourMode mode, bool closed, RadarPoint[] points)
        { Mode = mode; Closed = closed; Points = points; }
    }

#if !RADAR_STYLE_CPU
    internal readonly struct RadarViewContext
    {
        internal readonly bool IsInterior;
        internal readonly float FloorY;
        internal RadarViewContext(bool isInterior, float floorY)
        { IsInterior = isInterior; FloorY = floorY; }
    }
#endif

    // Coordinates are screen oriented (+Y is up). Each stroke has a 1.5 px dark
    // under-stroke; fills get the same dark 1.5 px edge. No per-tick geometry.
    internal static class RadarMarkerStyle
    {
#if !RADAR_STYLE_CPU
        // Defaults to the player the radar follows; callers may overwrite it.
        public static Func<GameNetcodeStuff.PlayerControllerB> HighlightedPlayerProvider = () => VanillaRadarFeed.FollowedPlayer;
        public static Func<GameNetcodeStuff.PlayerControllerB, UnityEngine.Vector3> HighlightedPlayerPositionResolver =
            VanillaRadarFeed.ResolveFollowPlayerPosition;
        internal static RadarViewContext ResolveViewContext(bool activeCameraIsInterior, float activeFloorY)
        {
            return ResolveViewContext(activeCameraIsInterior, activeFloorY,
                HighlightedPlayerProvider != null ? HighlightedPlayerProvider() : null);
        }

        internal static RadarViewContext ResolveViewContext(bool activeCameraIsInterior, float activeFloorY,
            GameNetcodeStuff.PlayerControllerB player)
        {
            return player != null
                ? new RadarViewContext(player.isInsideFactory, HighlightedPlayerPositionResolver(player).y)
                : new RadarViewContext(activeCameraIsInterior, activeFloorY);
        }
#endif
        internal const float OutlinePixels = 1.5f;
        internal const float StrokePixels = 2f;
        internal const int LabelMaxChars = 10;
        internal const float LabelGapPixels = 3f;
        internal const float PillPaddingPixels = 3f;
        internal const int CollisionCellPixels = 32;
        internal static readonly RadarColor Outline = new RadarColor(9, 20, 27);
        internal static readonly RadarColor LabelText = new RadarColor(234, 247, 255);
        internal static readonly RadarColor LabelPill = new RadarColor(9, 20, 27, 210);
        // #1741: four category colours own the map (crew yellow, threats red, cameras white,
        // contract objectives blue); no other marker may read as one of them.
        private static readonly RadarColor CrewYellow = new RadarColor(255, 221, 26);
        private static readonly RadarColor ThreatRed = new RadarColor(255, 46, 26);
        private static readonly RadarColor CameraWhite = new RadarColor(240, 246, 255);
        private static readonly RadarColor ObjectiveBlue = new RadarColor(51, 140, 255);
        // The entrance door and the ship used to share the cameras' white.
        private static readonly RadarColor Steel = new RadarColor(160, 172, 184);
        // Health tints fill only the crew glyph's inner core, so each stands off the yellow body.
        internal static readonly RadarColor Healthy = new RadarColor(77, 255, 117);
        internal static readonly RadarColor Hurt = new RadarColor(255, 150, 0);
        internal static readonly RadarColor Critical = new RadarColor(255, 102, 79);
        internal static readonly RadarColor OtherFloor = new RadarColor(214, 184, 30, 200);
        internal static readonly RadarColor Highlight = new RadarColor(250, 253, 188);
        internal static readonly RadarColor Danger = new RadarColor(255, 77, 200);
        // Pale crew yellow: a white wedge would read as a camera chevron.
        internal static readonly RadarColor Facing = new RadarColor(255, 240, 150);
        // The core's share of the crew glyph radius before any security-mark pulse.
        internal const float PlayerCoreRatio = 0.45f;

        private static RadarPoint P(float x, float y) { return new RadarPoint(x, y); }
        private static readonly RadarPoint[] Disc = CreateDisc();
        private static readonly RadarContour[] PlayerContours = { new RadarContour(RadarContourMode.Fill, true, Disc) };
        private static readonly RadarContour[] OtherFloorContours = { new RadarContour(RadarContourMode.Stroke, true, Disc) };
        private static readonly RadarContour[] EnemyContours = { new RadarContour(RadarContourMode.Fill, true, new[] { P(0, 1), P(-0.94f, -0.84f), P(0.94f, -0.84f) }) };
        private static readonly RadarContour[] ObjectiveContours = { new RadarContour(RadarContourMode.Stroke, true, new[] { P(0, 1), P(-1, 0), P(0, -1), P(1, 0) }) };
        private static readonly RadarPoint[] Chevron = { P(0, 1), P(-0.82f, -0.72f), P(0, -0.35f), P(0.82f, -0.72f) };
        private static readonly RadarContour[] ChevronContours = { new RadarContour(RadarContourMode.Fill, true, Chevron) };
        // #1741: both camera kinds are white, so the idle one is the hollow chevron.
        private static readonly RadarContour[] HollowChevronContours = { new RadarContour(RadarContourMode.Stroke, true, Chevron) };
        private static readonly RadarContour[] DoorContours = {
            new RadarContour(RadarContourMode.Stroke, false, new[] { P(-0.8f, -0.95f), P(-0.8f, 0.95f), P(0.8f, 0.95f), P(0.8f, -0.95f) }),
            new RadarContour(RadarContourMode.Stroke, false, new[] { P(0.35f, -0.2f), P(0.55f, -0.2f) })
        };
        private static readonly RadarContour[] ShipContours = {
            new RadarContour(RadarContourMode.Stroke, true, new[] { P(0, 1), P(-0.87f, -0.5f), P(0, -0.28f), P(0.87f, -0.5f) }),
            new RadarContour(RadarContourMode.Stroke, false, new[] { P(0, -0.28f), P(0, -0.85f) })
        };
        private static readonly RadarContour[] MainframeContours = {
            new RadarContour(RadarContourMode.Stroke, false, new[] { P(-0.95f, 0), P(0.95f, 0) }),
            new RadarContour(RadarContourMode.Stroke, false, new[] { P(0, -0.95f), P(0, 0.95f) }),
            new RadarContour(RadarContourMode.Stroke, true, new[] { P(-0.38f, -0.38f), P(0.38f, -0.38f), P(0.38f, 0.38f), P(-0.38f, 0.38f) })
        };
        private static readonly RadarContour[] StashContours = {
            new RadarContour(RadarContourMode.Stroke, true, new[] { P(-0.8f, -0.9f), P(0.8f, -0.9f), P(0.8f, 0.5f), P(-0.8f, 0.5f) }),
            new RadarContour(RadarContourMode.Stroke, false, new[] { P(-0.5f, 0.5f), P(-0.5f, 0.9f), P(0.5f, 0.9f), P(0.5f, 0.5f) }),
            new RadarContour(RadarContourMode.Stroke, true, new[] { P(-0.16f, -0.45f), P(0.16f, -0.45f), P(0.16f, -0.12f), P(-0.16f, -0.12f) })
        };
        // A wall plate with its launch slot: landscape frame, slot bar across the middle.
        private static readonly RadarContour[] DroneBayContours = {
            new RadarContour(RadarContourMode.Stroke, true, new[] { P(-0.95f, -0.6f), P(0.95f, -0.6f), P(0.95f, 0.6f), P(-0.95f, 0.6f) }),
            new RadarContour(RadarContourMode.Stroke, false, new[] { P(-0.5f, -0.1f), P(0.5f, -0.1f) })
        };
        private static readonly RadarContour[] ScrapContours = { new RadarContour(RadarContourMode.Fill, true, new[] { P(-0.8f, -0.8f), P(0.8f, -0.8f), P(0.8f, 0.8f), P(-0.8f, 0.8f) }) };
        internal static readonly RadarPoint[] FacingWedge = { P(0, 1.55f), P(-0.38f, 0.52f), P(0.38f, 0.52f) };
        internal static readonly RadarPoint[] FloorChevron = { P(-0.55f, -0.15f), P(0, 0.4f), P(0.55f, -0.15f) };

        private static RadarPoint[] CreateDisc()
        {
            var points = new RadarPoint[24];
            for (int i = 0; i < points.Length; i++)
            {
                double angle = i * Math.PI * 2 / points.Length;
                points[i] = P((float)Math.Cos(angle), (float)Math.Sin(angle));
            }
            return points;
        }

        internal static RadarContour[] GetContours(RadarMarkerKind kind)
        {
            switch (kind)
            {
                case RadarMarkerKind.Player: return PlayerContours;
                case RadarMarkerKind.PlayerOtherFloor: return OtherFloorContours;
                case RadarMarkerKind.Enemy: return EnemyContours;
                case RadarMarkerKind.Objective: return ObjectiveContours;
                case RadarMarkerKind.CameraActive: return ChevronContours;
                case RadarMarkerKind.CameraIdle: return HollowChevronContours;
                case RadarMarkerKind.MainEntrance:
                case RadarMarkerKind.FireExit: return DoorContours;
                case RadarMarkerKind.Ship: return ShipContours;
                case RadarMarkerKind.Mainframe: return MainframeContours;
                case RadarMarkerKind.Stash: return StashContours;
                case RadarMarkerKind.DroneBay: return DroneBayContours;
                default: return ScrapContours;
            }
        }

        internal static RadarColor GetColor(RadarMarkerKind kind)
        {
            switch (kind)
            {
                case RadarMarkerKind.Player: return CrewYellow;
                case RadarMarkerKind.PlayerOtherFloor: return OtherFloor;
                case RadarMarkerKind.Enemy: return ThreatRed;
                case RadarMarkerKind.Objective: return ObjectiveBlue;
                case RadarMarkerKind.CameraActive:
                case RadarMarkerKind.CameraIdle: return CameraWhite;
                case RadarMarkerKind.MainEntrance: return Steel;
                case RadarMarkerKind.FireExit: return new RadarColor(255, 151, 42);
                case RadarMarkerKind.Ship: return Steel;
                case RadarMarkerKind.Mainframe: return new RadarColor(56, 255, 107);
                case RadarMarkerKind.Stash: return new RadarColor(214, 176, 120);
                case RadarMarkerKind.DroneBay: return new RadarColor(200, 130, 255);
                default: return new RadarColor(117, 255, 214);
            }
        }

        // An other-floor teammate is the hollow ring; only a security mark puts a core in it.
        internal static bool HasPlayerCore(bool otherFloor, bool marked)
        { return !otherFloor || marked; }

        // A marked player's core is red whatever its health; the mark also pulses the core.
        internal static RadarColor ResolvePlayerCoreColor(int health, bool marked)
        {
            if (marked) return Critical;
            return health >= 66 ? Healthy : health >= 33 ? Hurt : Critical;
        }

        internal static float ResolvePlayerCoreRadius(float bodyRadius, float pulse)
        { return bodyRadius * PlayerCoreRatio * pulse; }

        internal static RadarColor ResolveObjectiveColor(bool danger)
        { return danger ? Danger : GetColor(RadarMarkerKind.Objective); }


        // The minimum is a visible diameter after the smallest allowed scale.
        internal static float MinimumRadiusPixels(RadarMarkerKind kind)
        {
            switch (kind)
            {
                case RadarMarkerKind.Objective: return 9f;
                case RadarMarkerKind.Player:
                case RadarMarkerKind.PlayerOtherFloor:
                case RadarMarkerKind.Enemy: return 7.5f;
                case RadarMarkerKind.CameraActive:
                case RadarMarkerKind.MainEntrance:
                case RadarMarkerKind.FireExit:
                case RadarMarkerKind.Ship:
                case RadarMarkerKind.Mainframe:
                case RadarMarkerKind.Stash:
                case RadarMarkerKind.DroneBay: return 6f;
                default: return 4.5f;
            }
        }

        internal static float ResolveRadiusPixels(RadarMarkerKind kind, int width, int height, float blipScale)
        {
            int shorter = Math.Min(width, height);
            if (shorter <= 0) return 0f;
            float ratio;
            switch (kind)
            {
                // #1741: every ratio is 1.5x its pre-rework value; the 0.065 cap is unchanged.
                case RadarMarkerKind.Objective: ratio = 0.030f; break;
                case RadarMarkerKind.Enemy: ratio = 0.024f; break;
                case RadarMarkerKind.CameraActive: ratio = 0.027f; break;
                case RadarMarkerKind.Player:
                case RadarMarkerKind.PlayerOtherFloor: ratio = 0.021f; break;
                case RadarMarkerKind.Mainframe:
                case RadarMarkerKind.Stash:
                case RadarMarkerKind.DroneBay: ratio = 0.024f; break;
                case RadarMarkerKind.CameraIdle: ratio = 0.0165f; break;
                case RadarMarkerKind.Scrap: ratio = 0.0135f; break;
                default: ratio = 0.021f; break;
            }
            float limit = shorter * 0.065f;
            float minimum = Math.Min(MinimumRadiusPixels(kind), limit);
            float scaled = shorter * ratio * Math.Max(0.5f, Math.Min(2.5f, blipScale));
            return Math.Max(minimum, Math.Min(limit, scaled));
        }

        internal static float ResolveEnemyPulse(float timeSeconds)
        { return 1f + 0.1f * (float)Math.Sin(timeSeconds * Math.PI * 3.0); }

        // The first two candidates sit a full two radii apart; later samples
        // expand on a golden-angle spiral. Layout tests actual neighbours.
        internal static void SpiralOffset(int ordinal, float radius, out float x, out float y)
        {
            if (ordinal == 0) { x = 0f; y = 0f; return; }
            double angle = ordinal * 2.399963229728653;
            float distance = radius * 2f * (float)Math.Sqrt(ordinal);
            x = distance * (float)Math.Cos(angle);
            y = distance * (float)Math.Sin(angle);
        }

        internal static float LabelOffsetPixels(float radius, bool highlighted = false)
        { return radius + LabelGapPixels + (highlighted ? 10f : 7f); }
    }

    // Reused between passes. Storage is fixed at construction, including buckets
    // for cells first visited by moving markers. Overflow never records a position.
    internal sealed class RadarMarkerLayout
    {
        // Conservative shared budget for crew, cameras, threats, fixtures and scrap.
        internal const int Capacity = 2048;
        private const int BucketCount = 4096;
        private const int CandidateCount = 512;
        private struct Placement
        {
            internal float X, Y, Radius;
            internal int CellX, CellY, Next;
        }
        private readonly Placement[] _placements = new Placement[Capacity];
        // Entries are index + 1; zero is empty, so construction needs no fill pass.
        private readonly int[] _bucketHeads = new int[BucketCount];
        private int _count;
        private int _maxCellReach;

        internal void Clear()
        {
            Array.Clear(_bucketHeads, 0, _bucketHeads.Length);
            _count = 0;
            _maxCellReach = 0;
        }

        private static int Bucket(int x, int y)
        { return unchecked(x * 73856093 ^ y * 19349663) & (BucketCount - 1); }
        private static int Cell(float value) { return (int)Math.Floor(value / RadarMarkerStyle.CollisionCellPixels); }

        // False means neither output is a placement and no occupancy was added.
        internal bool Place(float x, float y, float radius, int width, int height, out float placedX, out float placedY)
        {
            placedX = placedY = 0f;
            radius = Math.Max(1f, radius);
            if (_count == Capacity || !(radius * 2f <= Math.Min(width, height))
                || float.IsNaN(x) || float.IsNaN(y)) return false;

            int reach = Math.Max((int)Math.Ceiling(radius / RadarMarkerStyle.CollisionCellPixels), _maxCellReach);
            for (int attempt = 0; attempt < CandidateCount; attempt++)
            {
                RadarMarkerStyle.SpiralOffset(attempt, radius, out float dx, out float dy);
                float candidateX = Math.Max(radius, Math.Min(width - radius, x + dx));
                float candidateY = Math.Max(radius, Math.Min(height - radius, y + dy));
                if (!IsClear(candidateX, candidateY, radius, reach)) continue;

                int cx = Cell(candidateX), cy = Cell(candidateY);
                int bucket = Bucket(cx, cy);
                int index = _count++;
                _placements[index] = new Placement
                {
                    X = candidateX, Y = candidateY, Radius = radius,
                    CellX = cx, CellY = cy, Next = _bucketHeads[bucket]
                };
                _bucketHeads[bucket] = index + 1;
                _maxCellReach = reach;
                placedX = candidateX;
                placedY = candidateY;
                return true;
            }
            return false;
        }

        private bool IsClear(float x, float y, float radius, int reach)
        {
            int cx = Cell(x), cy = Cell(y);
            for (int bx = cx - reach; bx <= cx + reach; bx++)
                for (int by = cy - reach; by <= cy + reach; by++)
                    for (int entry = _bucketHeads[Bucket(bx, by)]; entry != 0; entry = _placements[entry - 1].Next)
                    {
                        ref readonly Placement other = ref _placements[entry - 1];
                        if (other.CellX != bx || other.CellY != by) continue;
                        float dx = x - other.X, dy = y - other.Y;
                        float required = Math.Max(radius, other.Radius);
                        if (dx * dx + dy * dy < required * required) return false;
                    }
            return true;
        }
    }
}
