using System.Text;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>How a marker on some floor rank draws against the selected floor tab.</summary>
    internal enum RadarFloorClass
    {
        /// <summary>On the selected floor, or no floor filter is active: drawn as usual.</summary>
        Same,
        /// <summary>A teammate on another floor: the hollow glyph with the above/below cue.</summary>
        OtherFloor,
        /// <summary>Any other marker on another floor: nothing of it is drawn.</summary>
        Hidden,
    }

    /// <summary>
    /// The interior floor set both radar renderers share. RadarOverlay's prewarm builds
    /// the floor bands and publishes them here; the live map clone and the schematic classify
    /// every marker against the selected tab, and the right monitor shows the tabs. The
    /// selection follows the radar view (the active camera's floor, or the followed player's)
    /// until the operator steps to another tab; a different active camera, focus exit and a
    /// round reset end that override. UnityEngine-free so the rules run in net8 tests.
    /// </summary>
    internal static class RadarFloorTabs
    {
        /// <summary>More floors than any interior has; bands past it are not published.</summary>
        internal const int Capacity = 32;
        private const int LabelCacheSpan = Capacity;
        private const string TabGap = "  ";
        private const string SelectedOpen = "<color=#FFFFFF>[";
        private const string SelectedClose = "]</color>";
        private const string ManualMarker = "  MAN";

        // Band centres ascend; ranks are signed floors from the main-entrance band (rank 0).
        private static readonly float[] _centers = new float[Capacity];
        private static readonly int[] _ranks = new int[Capacity];
        private static readonly string[] _rankLabels = new string[LabelCacheSpan * 2 + 1];
        private static readonly StringBuilder _lineBuilder = new StringBuilder(128);
        private static int _count;
        private static int _bandVersion;
        private static bool _hasFloorSource;
        private static int _followRank;
        private static int _followIdentity;
        private static bool _overrideActive;
        private static int _overrideRank;
        private static string _tabLine;
        private static int _tabLineBandVersion = -1;
        private static int _tabLineRank;
        private static bool _tabLineManual;

        internal static int BandCount => _count;

        /// <summary>True while markers are filtered by floor: an interior view with a floor
        /// source (active camera or followed player) and a published band set.</summary>
        internal static bool IsFiltering => _hasFloorSource && _count > 0;

        internal static bool IsOverrideActive => _overrideActive;

        /// <summary>The operator's tab while an override is active, else the followed floor.</summary>
        internal static int SelectedRank => _overrideActive ? _overrideRank : _followRank;

        /// <summary>Drops the published band set and any override that pointed into it.</summary>
        internal static void ClearBands()
        {
            _count = 0;
            _overrideActive = false;
            _bandVersion++;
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
            _bandVersion++;
            return true;
        }

        /// <summary>
        /// Called by each renderer's view resolve: the floor the radar view follows and the
        /// identity of the active camera (0 for none). A different camera ends the override.
        /// </summary>
        internal static void Follow(bool hasFloorSource, int followRank, int followIdentity)
        {
            if (followIdentity != _followIdentity)
            {
                _followIdentity = followIdentity;
                _overrideActive = false;
            }
            _hasFloorSource = hasFloorSource;
            _followRank = followRank;
        }

        /// <summary>
        /// Moves the selection <paramref name="delta"/> tabs up (positive) or down from the current
        /// one, clamped at the top and bottom tab without wrapping. True when the selection
        /// changed, which turns the operator override on.
        /// </summary>
        internal static bool StepOverride(int delta)
        {
            if (delta == 0 || !IsFiltering) return false;
            int selected = SelectedRank;
            int index = -1;
            int below = 0;
            for (int i = 0; i < _count; i++)
            {
                if (_ranks[i] == selected) index = i;
                else if (_ranks[i] < selected) below++;
            }
            int target;
            if (index >= 0) target = index + delta;
            else
            {
                // The selection sits between tabs (or past an end): the first step lands on the
                // nearest tab in that direction, and there is nothing to land on past an end.
                if (delta > 0 ? below == _count : below == 0) return false;
                target = delta > 0 ? below + delta - 1 : below + delta;
            }
            if (target < 0) target = 0;
            else if (target >= _count) target = _count - 1;
            int rank = _ranks[target];
            if (rank == selected) return false;
            _overrideActive = true;
            _overrideRank = rank;
            return true;
        }

        /// <summary>Returns the selection to the followed floor (focus exit).</summary>
        internal static void ClearOverride()
        {
            _overrideActive = false;
        }

        /// <summary>Round reset and teardown: no bands, no follow source, no override.</summary>
        internal static void Reset()
        {
            _count = 0;
            _bandVersion++;
            _hasFloorSource = false;
            _followRank = 0;
            _followIdentity = 0;
            _overrideActive = false;
            _overrideRank = 0;
            _tabLine = null;
            _tabLineBandVersion = -1;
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

        /// <summary>Tab text for a rank: G for the entrance floor, B1, B2 below it, 1, 2 above it.</summary>
        internal static string FormatTabLabel(int rank)
        {
            int slot = rank + LabelCacheSpan;
            if (slot < 0 || slot >= _rankLabels.Length)
                return BuildTabLabel(rank);
            return _rankLabels[slot] ?? (_rankLabels[slot] = BuildTabLabel(rank));
        }

        private static string BuildTabLabel(int rank)
        {
            if (rank == 0) return "G";
            return rank < 0 ? "B" + (-rank).ToString() : rank.ToString();
        }

        /// <summary>
        /// The tabs in one line, lowest floor first, the selected tab bracketed in white and a
        /// trailing MAN while the operator override is active, for example <c>B1  [G]  1</c>.
        /// Rebuilt only when the band set or the selection changes; empty with no bands.
        /// </summary>
        internal static string TabLine
        {
            get
            {
                if (_count == 0) return string.Empty;
                int selected = SelectedRank;
                if (_tabLine != null && _tabLineBandVersion == _bandVersion &&
                    _tabLineRank == selected && _tabLineManual == _overrideActive)
                    return _tabLine;

                StringBuilder line = _lineBuilder;
                line.Length = 0;
                for (int i = 0; i < _count; i++)
                {
                    if (i != 0) line.Append(TabGap);
                    string label = FormatTabLabel(_ranks[i]);
                    if (_ranks[i] == selected) line.Append(SelectedOpen).Append(label).Append(SelectedClose);
                    else line.Append(label);
                }
                if (_overrideActive) line.Append(ManualMarker);
                _tabLine = line.ToString();
                _tabLineBandVersion = _bandVersion;
                _tabLineRank = selected;
                _tabLineManual = _overrideActive;
                return _tabLine;
            }
        }
    }
}
