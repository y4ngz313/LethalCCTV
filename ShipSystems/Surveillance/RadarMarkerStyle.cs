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
        // Labels on the live picture: player names in a dark pill, other labels as bare text.
        internal const float LabelFontPixels = 30f;
        internal const float LabelPillPixels = 30f;
        internal const float MinorLabelFontPixels = 20f;
        // The followed player's ring sits this far outside the player disc.
        internal const float HighlightRingGapPixels = 3f;
        internal const int CollisionCellPixels = 32;
        internal static readonly RadarColor Outline = new RadarColor(9, 20, 27);
        internal static readonly RadarColor LabelText = new RadarColor(234, 247, 255);
        internal static readonly RadarColor LabelPill = new RadarColor(9, 20, 27, 210);
        // Six category colours own the map (crew yellow, threats red, contract objectives blue,
        // the mainframe violet, cameras white, scrap teal); no other marker may read as one of them.
        private static readonly RadarColor CrewYellow = new RadarColor(255, 221, 26);
        private static readonly RadarColor ThreatRed = new RadarColor(255, 46, 26);
        private static readonly RadarColor ObjectiveBlue = new RadarColor(51, 140, 255);
        private static readonly RadarColor MainframeViolet = new RadarColor(190, 120, 255);
        private static readonly RadarColor CameraWhite = new RadarColor(240, 246, 255);
        private static readonly RadarColor ScrapTeal = new RadarColor(117, 255, 214);
        // The entrance door and the ship: grey, apart from the cameras' white.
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

        // The player disc's radius as a share of the picture's shorter side: 40 px across on the
        // 630 px tall live picture. Every other kind is its SizeTier share of it.
        internal const float PlayerRadiusPerShorterSide = 20f / 630f;
        // Below this a player disc stops reading on the monitor; every kind keeps its tier share of it.
        internal const float MinimumPlayerRadiusPixels = 7.5f;
        // Room for the largest blip scale on the live picture, and the cap on tiny targets.
        internal const float MaxRadiusPerShorterSide = 0.08f;
        internal const float MinimumBlipScale = 0.5f;
        internal const float MaximumBlipScale = 2.5f;
        // The suggested camera's ring radius as a multiple of the camera chevron's radius: 27 px on the live picture.
        internal const float ViewedCameraRingScale = 1.95f;

        private static RadarPoint P(float x, float y) { return new RadarPoint(x, y); }
        private static readonly RadarPoint[] Disc = CreateDisc(1f);
        private static readonly RadarContour[] DiscContours = { new RadarContour(RadarContourMode.Fill, true, Disc) };
        // The other-floor teammate and the suggested camera's halo.
        internal static readonly RadarContour[] RingContours = { new RadarContour(RadarContourMode.Stroke, true, Disc) };
        private static readonly RadarPoint[] Chevron = { P(0, 1), P(-0.82f, -0.72f), P(0, -0.35f), P(0.82f, -0.72f) };
        private static readonly RadarContour[] ChevronContours = { new RadarContour(RadarContourMode.Fill, true, Chevron) };
        // Both camera kinds are white, so the idle one is the hollow chevron.
        private static readonly RadarContour[] HollowChevronContours = { new RadarContour(RadarContourMode.Stroke, true, Chevron) };
        private static readonly RadarContour[] DoorContours = {
            new RadarContour(RadarContourMode.Stroke, false, new[] { P(-0.8f, -0.95f), P(-0.8f, 0.95f), P(0.8f, 0.95f), P(0.8f, -0.95f) }),
            new RadarContour(RadarContourMode.Stroke, false, new[] { P(0.35f, -0.2f), P(0.55f, -0.2f) })
        };
        private static readonly RadarContour[] ShipContours = {
            new RadarContour(RadarContourMode.Stroke, true, new[] { P(0, 1), P(-0.87f, -0.5f), P(0, -0.28f), P(0.87f, -0.5f) }),
            new RadarContour(RadarContourMode.Stroke, false, new[] { P(0, -0.28f), P(0, -0.85f) })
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
        // Centre marks in the glyph's radius units: a dark dot in a threat, a light ring in an objective.
        private static readonly RadarContour[] EnemyCentreContours = { new RadarContour(RadarContourMode.Fill, true, CreateDisc(0.32f)) };
        private static readonly RadarContour[] ObjectiveCentreContours = { new RadarContour(RadarContourMode.Stroke, true, CreateDisc(0.54f)) };
        internal static readonly RadarPoint[] FacingWedge = { P(0, 1.55f), P(-0.38f, 0.52f), P(0.38f, 0.52f) };
        internal static readonly RadarPoint[] FloorChevron = { P(-0.55f, -0.15f), P(0, 0.4f), P(0.55f, -0.15f) };
        // An off-screen teammate's arrow, pointing at the teammate: from inside the disc to a tip past its rim.
        internal static readonly RadarContour[] EdgeArrowContours = {
            new RadarContour(RadarContourMode.Fill, true, new[] { P(0, 2.1f), P(-0.62f, 0.85f), P(0.62f, 0.85f) })
        };

        private static RadarPoint[] CreateDisc(float radius)
        {
            var points = new RadarPoint[24];
            for (int i = 0; i < points.Length; i++)
            {
                double angle = i * Math.PI * 2 / points.Length;
                points[i] = P(radius * (float)Math.Cos(angle), radius * (float)Math.Sin(angle));
            }
            return points;
        }

        // Enemies, objectives, the mainframe and scrap are discs told apart by size, colour and centre
        // mark; the camera keeps its chevron because it shows heading.
        internal static RadarContour[] GetContours(RadarMarkerKind kind)
        {
            switch (kind)
            {
                case RadarMarkerKind.PlayerOtherFloor: return RingContours;
                case RadarMarkerKind.CameraActive: return ChevronContours;
                case RadarMarkerKind.CameraIdle: return HollowChevronContours;
                case RadarMarkerKind.MainEntrance:
                case RadarMarkerKind.FireExit: return DoorContours;
                case RadarMarkerKind.Ship: return ShipContours;
                case RadarMarkerKind.Stash: return StashContours;
                case RadarMarkerKind.DroneBay: return DroneBayContours;
                default: return DiscContours;
            }
        }

        // The mark drawn over a disc in its own colour, so equal-sized discs also differ at their centre.
        // The player's health core is drawn from ResolvePlayerCoreColor instead.
        internal static bool TryGetCentreMark(RadarMarkerKind kind, out RadarContour[] contours, out RadarColor color)
        {
            switch (kind)
            {
                case RadarMarkerKind.Enemy:
                    contours = EnemyCentreContours;
                    color = Outline;
                    return true;
                case RadarMarkerKind.Objective:
                    contours = ObjectiveCentreContours;
                    color = CameraWhite;
                    return true;
                default:
                    contours = null;
                    color = default;
                    return false;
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
                case RadarMarkerKind.Mainframe: return MainframeViolet;
                case RadarMarkerKind.Stash: return new RadarColor(214, 176, 120);
                case RadarMarkerKind.DroneBay: return new RadarColor(230, 120, 150);
                default: return ScrapTeal;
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

        internal static string GetFixtureShortLabel(RadarMarkerKind kind)
        {
            switch (kind)
            {
                case RadarMarkerKind.DroneBay: return "BAY";
                case RadarMarkerKind.Stash: return "LK";
                default: return string.Empty;
            }
        }

        // The size ladder, as glyph extents: players 100%; enemies, objectives and the mainframe 80%;
        // cameras 60%; scrap 40%. Doors, the ship and the other fixtures sit with the cameras.
        internal static float SizeTier(RadarMarkerKind kind)
        {
            switch (kind)
            {
                case RadarMarkerKind.Player:
                case RadarMarkerKind.PlayerOtherFloor: return 1f;
                case RadarMarkerKind.Enemy:
                case RadarMarkerKind.Objective:
                case RadarMarkerKind.Mainframe: return 0.8f;
                case RadarMarkerKind.Scrap: return 0.4f;
                default: return 0.6f;
            }
        }

        // Each kind's glyph extent in radius units: the larger of its contours' width and height (2 for a disc).
        private static readonly float[] GlyphSpans = BuildGlyphSpans();

        private static float[] BuildGlyphSpans()
        {
            var kinds = (RadarMarkerKind[])Enum.GetValues(typeof(RadarMarkerKind));
            var spans = new float[kinds.Length];
            foreach (RadarMarkerKind kind in kinds)
            {
                float minX = float.MaxValue, maxX = float.MinValue, minY = float.MaxValue, maxY = float.MinValue;
                foreach (RadarContour contour in GetContours(kind))
                    foreach (RadarPoint point in contour.Points)
                    {
                        minX = Math.Min(minX, point.X); maxX = Math.Max(maxX, point.X);
                        minY = Math.Min(minY, point.Y); maxY = Math.Max(maxY, point.Y);
                    }
                spans[(int)kind] = Math.Max(maxX - minX, maxY - minY);
            }
            return spans;
        }

        // The radius that gives a kind's glyph its tier share of the player disc's extent.
        private static float TierRadius(RadarMarkerKind kind, float playerRadius)
        { return playerRadius * SizeTier(kind) * 2f / GlyphSpans[(int)kind]; }

        // The minimum is a visible radius after the smallest allowed scale.
        internal static float MinimumRadiusPixels(RadarMarkerKind kind)
        { return TierRadius(kind, MinimumPlayerRadiusPixels); }

        internal static float ResolveRadiusPixels(RadarMarkerKind kind, int width, int height, float blipScale)
        {
            int shorter = Math.Min(width, height);
            if (shorter <= 0) return 0f;
            float limit = shorter * MaxRadiusPerShorterSide;
            float minimum = Math.Min(MinimumRadiusPixels(kind), limit);
            float scale = Math.Max(MinimumBlipScale, Math.Min(MaximumBlipScale, blipScale));
            float scaled = TierRadius(kind, shorter * PlayerRadiusPerShorterSide * scale);
            return Math.Max(minimum, Math.Min(limit, scaled));
        }

        // How far an off-screen teammate's disc sits inside the picture edge, so its edge arrow fits.
        internal static float EdgeMarginPixels(float playerRadius)
        { return playerRadius * EdgeArrowContours[0].Points[0].Y + OutlinePixels + 2f; }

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

        // A label box's centre distance from its glyph's centre along one axis, for a box reaching
        // halfExtent from its centre on that axis: clear of the glyph and, when highlighted, of its ring.
        internal static float LabelOffsetPixels(float radius, bool highlighted = false, float halfExtent = LabelPillPixels * 0.5f)
        { return radius + LabelGapPixels + halfExtent + (highlighted ? HighlightRingGapPixels + 1f : 0f); }
    }

    /// <summary>The side of its marker a label sits on, in the order they are tried. Above is +Y.</summary>
    internal enum RadarLabelSide
    {
        Above,
        Below,
        Right,
        Left,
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
        // This pass's label boxes (min X, min Y, max X, max Y), so a later label avoids an earlier one.
        internal const int LabelCapacity = 128;
        private readonly float[] _labelBoxes = new float[LabelCapacity * 4];
        private int _labelCount;

        internal void Clear()
        {
            Array.Clear(_bucketHeads, 0, _bucketHeads.Length);
            _count = 0;
            _maxCellReach = 0;
            _labelCount = 0;
        }

        /// <summary>
        /// Puts a label box of the given half size beside the marker centred at (x, y): above, below, right or
        /// left of it, the first side whose box lies inside the picture and covers no placed marker and no
        /// earlier label. When no side is clear it takes the first side inside the picture (above when none
        /// is), clamped into the picture. The box is kept for later labels until Clear.
        /// </summary>
        internal RadarLabelSide PlaceLabel(float x, float y, float radius, float halfWidth, float halfHeight,
            bool highlighted, int width, int height, out float centreX, out float centreY)
        {
            RadarLabelSide chosen = RadarLabelSide.Above;
            bool hasInside = false;
            for (int side = 0; side <= (int)RadarLabelSide.Left; side++)
            {
                LabelCentre((RadarLabelSide)side, x, y, radius, halfWidth, halfHeight, highlighted, out float cx, out float cy);
                if (cx - halfWidth < 0f || cx + halfWidth > width || cy - halfHeight < 0f || cy + halfHeight > height)
                    continue;
                if (!hasInside)
                {
                    chosen = (RadarLabelSide)side;
                    hasInside = true;
                }
                if (IsBoxClear(cx - halfWidth, cy - halfHeight, cx + halfWidth, cy + halfHeight))
                {
                    chosen = (RadarLabelSide)side;
                    break;
                }
            }
            LabelCentre(chosen, x, y, radius, halfWidth, halfHeight, highlighted, out centreX, out centreY);
            centreX = Math.Max(halfWidth, Math.Min(width - halfWidth, centreX));
            centreY = Math.Max(halfHeight, Math.Min(height - halfHeight, centreY));
            if (_labelCount < LabelCapacity)
            {
                int box = _labelCount++ * 4;
                _labelBoxes[box] = centreX - halfWidth;
                _labelBoxes[box + 1] = centreY - halfHeight;
                _labelBoxes[box + 2] = centreX + halfWidth;
                _labelBoxes[box + 3] = centreY + halfHeight;
            }
            return chosen;
        }

        private static void LabelCentre(RadarLabelSide side, float x, float y, float radius, float halfWidth,
            float halfHeight, bool highlighted, out float centreX, out float centreY)
        {
            centreX = x;
            centreY = y;
            switch (side)
            {
                case RadarLabelSide.Above: centreY += RadarMarkerStyle.LabelOffsetPixels(radius, highlighted, halfHeight); break;
                case RadarLabelSide.Below: centreY -= RadarMarkerStyle.LabelOffsetPixels(radius, highlighted, halfHeight); break;
                case RadarLabelSide.Right: centreX += RadarMarkerStyle.LabelOffsetPixels(radius, highlighted, halfWidth); break;
                default: centreX -= RadarMarkerStyle.LabelOffsetPixels(radius, highlighted, halfWidth); break;
            }
        }

        private bool IsBoxClear(float minX, float minY, float maxX, float maxY)
        {
            for (int i = 0; i < _labelCount; i++)
            {
                int box = i * 4;
                if (minX < _labelBoxes[box + 2] && maxX > _labelBoxes[box]
                    && minY < _labelBoxes[box + 3] && maxY > _labelBoxes[box + 1]) return false;
            }
            int firstX = Cell(minX) - _maxCellReach, lastX = Cell(maxX) + _maxCellReach;
            int firstY = Cell(minY) - _maxCellReach, lastY = Cell(maxY) + _maxCellReach;
            for (int bx = firstX; bx <= lastX; bx++)
                for (int by = firstY; by <= lastY; by++)
                    for (int entry = _bucketHeads[Bucket(bx, by)]; entry != 0; entry = _placements[entry - 1].Next)
                    {
                        ref readonly Placement other = ref _placements[entry - 1];
                        if (other.CellX != bx || other.CellY != by) continue;
                        float dx = Math.Max(0f, Math.Max(minX - other.X, other.X - maxX));
                        float dy = Math.Max(0f, Math.Max(minY - other.Y, other.Y - maxY));
                        if (dx * dx + dy * dy < other.Radius * other.Radius) return false;
                    }
            return true;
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
