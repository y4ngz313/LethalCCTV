namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>How a marker on some floor rank draws against the tracked floor.</summary>
    internal enum RadarFloorClass
    {
        /// <summary>On the selected floor, or no floor filter is active: drawn as usual.</summary>
        Same,
        /// <summary>A teammate on another floor: the hollow glyph with the above/below cue.</summary>
        OtherFloor,
        /// <summary>Any other marker on another floor: nothing of it is drawn.</summary>
        Hidden,
    }

    // Both renderers use the band nearest the tracked player.
    internal static class RadarFloorTabs
    {
        /// <summary>More floors than any interior has; bands past it are not published.</summary>
        internal const int Capacity = 32;
        // Band centres ascend; ranks are signed floors from the main-entrance band (rank 0).
        private static readonly float[] _centers = new float[Capacity];
        private static readonly int[] _ranks = new int[Capacity];
        private static int _count;
        private static bool _hasFloorSource;
        private static int _followRank;
        internal static int BandCount => _count;

        /// <summary>True while markers are filtered by floor: an interior view with a floor
        /// source (the tracked player) and a published band set.</summary>
        internal static bool IsFiltering => _hasFloorSource && _count > 0;

        internal static int SelectedRank => _followRank;

        internal static void ClearBands()
        {
            _count = 0;
        }

        /// <summary>Adds one published band, kept in ascending centre order. False when full.</summary>
        internal static bool AddBand(float centerY, int rank)
        {
            if (_count == Capacity) return false;
            int at = _count;
            while (at > 0 && _centers[at - 1] > centerY)
            {
                _centers[at] = _centers[at - 1];
                _ranks[at] = _ranks[at - 1];
                at--;
            }
            _centers[at] = centerY;
            _ranks[at] = rank;
            _count++;
            return true;
        }

        internal static void Follow(bool indoors, int rank)
        {
            _hasFloorSource = indoors;
            _followRank = indoors ? rank : 0;
        }

        internal static void Reset()
        {
            ClearBands();
            Follow(false, 0);
        }

        /// <summary>The rank of the band whose centre is nearest; the lower band wins a tie; 0 with no bands.</summary>
        internal static int ResolveRankForWorldY(float worldY)
        {
            if (_count == 0) return 0;
            int best = 0;
            float bestDiff = System.Math.Abs(worldY - _centers[0]);
            for (int i = 1; i < _count; i++)
            {
                float diff = System.Math.Abs(worldY - _centers[i]);
                if (diff >= bestDiff) continue;
                best = i;
                bestDiff = diff;
            }
            return _ranks[best];
        }

        /// <summary>A camera's floor: its owning tile's assigned rank when it has one, else its height.</summary>
        internal static int ResolveCameraRank(bool hasTileRank, int tileRank, float worldY)
        {
            return hasTileRank ? tileRank : ResolveRankForWorldY(worldY);
        }

        /// <summary>
        /// The shared floor rule. Teammates are never hidden: off the selected floor they draw
        /// hollow with the above/below cue. Every other marker off the selected floor is hidden.
        /// </summary>
        internal static RadarFloorClass Classify(RadarMarkerKind kind, int markerRank, int selectedRank)
        {
            if (markerRank == selectedRank) return RadarFloorClass.Same;
            return kind == RadarMarkerKind.Player || kind == RadarMarkerKind.PlayerOtherFloor
                ? RadarFloorClass.OtherFloor : RadarFloorClass.Hidden;
        }

        /// <summary><see cref="Classify(RadarMarkerKind, int, int)"/> against the current selection;
        /// everything is <see cref="RadarFloorClass.Same"/> while no floor filter is active.</summary>
        internal static RadarFloorClass Classify(RadarMarkerKind kind, int markerRank)
        {
            return IsFiltering ? Classify(kind, markerRank, SelectedRank) : RadarFloorClass.Same;
        }

    }
}
