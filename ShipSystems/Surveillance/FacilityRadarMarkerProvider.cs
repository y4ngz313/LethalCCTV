using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCompany.Facility.Security.Drone;
using Y4NGZCompany.Facility.Stash;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// One source of truth for permanent facility fixtures shown on either CCTV radar
    /// implementation. Positions remain live through the retained Transform.
    ///
    /// #1478 K6b: the fixtures come from <see cref="CctvTargetRegistry.Mainframes"/> and
    /// <see cref="CctvTargetRegistry.Stashes"/>, which the network spawn/despawn patches keep
    /// current on every peer, late joiners included. The snapshot is rebuilt only when one of
    /// those sets changes (their Version), when a listed fixture is destroyed or deactivated, or
    /// when a registered fixture becomes eligible; RadarOverlay clears it at level teardown. The
    /// two scene-wide FindObjectsOfType calls it used to repeat once a second are gone.
    /// </summary>
    internal static class FacilityRadarMarkerProvider
    {
        internal enum MarkerKind
        {
            Mainframe,
            CompanyStash,
            DroneBay,
        }

        internal readonly struct MarkerSnapshot
        {
            internal readonly Transform Target;
            internal readonly MarkerKind Kind;
            // The component whose eligibility put this entry in the snapshot.
            internal readonly Behaviour Source;

            internal MarkerSnapshot(Behaviour source, MarkerKind kind) : this(source, kind, source.transform)
            {
            }

            // A marker whose map position is a child anchor rather than the component's own transform.
            internal MarkerSnapshot(Behaviour source, MarkerKind kind, Transform target)
            {
                Source = source;
                Target = target;
                Kind = kind;
            }

            internal Vector3 Position => Target != null ? Target.position : Vector3.zero;
        }

        private static List<MarkerSnapshot> Markers = new List<MarkerSnapshot>(8);
        private static List<MarkerSnapshot> _staging = new List<MarkerSnapshot>(8);
        private static readonly List<MainframeSupport> MainframeSources = new List<MainframeSupport>(8);
        private static readonly List<CompanyStashController> StashSources = new List<CompanyStashController>(8);
        // Bays have no registry Version: the staged list is compared entry by entry against the
        // published one, and SecurityDroneBay.Live already drops a bay on despawn and destroy.
        private static readonly List<SecurityDroneBay> BaySources = new List<SecurityDroneBay>(4);
        private static bool _hasSnapshot;
        private static int _mainframesVersion;
        private static int _stashesVersion;
        private static int _capturedMainframesVersion;
        private static int _capturedStashesVersion;
        private static bool _prewarmRequested;
        private static bool _changed;
        private static int _cursor;
        private static RefreshStage _stage;

        private enum RefreshStage { Idle, PruneMainframes, PruneStashes, Mainframes, Stashes, Bays }

        internal static IReadOnlyList<MarkerSnapshot> CachedMarkers => Markers;

        internal static IReadOnlyList<MarkerSnapshot> GetMarkers()
        {
            if (!_prewarmRequested && _stage == RefreshStage.Idle)
                StepRefresh(long.MaxValue);
            return Markers;
        }

        internal static void PreparePrewarm()
        {
            _prewarmRequested = true;
        }

        internal static void Clear()
        {
            Markers.Clear();
            _staging.Clear();
            MainframeSources.Clear();
            StashSources.Clear();
            BaySources.Clear();
            _hasSnapshot = false;
            _prewarmRequested = false;
            _stage = RefreshStage.Idle;
        }

        private static void BeginRefresh()
        {
            long startedAt = CctvChildTiming.Start();
            _staging.Clear();
            MainframeSources.Clear();
            StashSources.Clear();
            BaySources.Clear();
            var mainframes = CctvTargetRegistry.Mainframes;
            var stashes = CctvTargetRegistry.Stashes;
            _capturedMainframesVersion = mainframes.Version;
            _capturedStashesVersion = stashes.Version;
            // Capture membership without yielding; prune and eligibility work then advance
            // through this finite set even if the live registries change on every frame.
            for (int i = 0; i < mainframes.Count; i++) MainframeSources.Add(mainframes[i]);
            for (int i = 0; i < stashes.Count; i++) StashSources.Add(stashes[i]);
            IReadOnlyList<SecurityDroneBay> bays = SecurityDroneBay.Live;
            for (int i = 0; i < bays.Count; i++) BaySources.Add(bays[i]);
            _changed = !_hasSnapshot || _mainframesVersion != _capturedMainframesVersion
                || _stashesVersion != _capturedStashesVersion;
            _stage = RefreshStage.PruneMainframes;
            _cursor = MainframeSources.Count - 1;
            CctvChildTiming.Record("Radar.Prewarm.FacilityMarkers.Capture", startedAt,
                MainframeSources.Count + StashSources.Count + BaySources.Count);
        }

        /// <summary>Prune and inspect one captured source at a time, publishing this pass before
        /// observing later registry versions on the next refresh. Churn cannot restart or extend
        /// the pass. Eligibility is checked even at unchanged versions; activation is not an event.</summary>
        internal static bool StepRefresh(long deadline)
        {
            var mainframes = CctvTargetRegistry.Mainframes;
            var stashes = CctvTargetRegistry.Stashes;
            while (System.Diagnostics.Stopwatch.GetTimestamp() < deadline)
            {
                if (_stage == RefreshStage.Idle)
                {
                    BeginRefresh();
                    continue;
                }
                long startedAt = CctvChildTiming.Start();
                switch (_stage)
                {
                    case RefreshStage.PruneMainframes:
                        if (_cursor >= 0)
                        {
                            MainframeSupport source = MainframeSources[_cursor--];
                            if (source == null) mainframes.Remove(source);
                            CctvChildTiming.Record("Radar.Prewarm.FacilityMarkers.Mainframes.Prune", startedAt, 1);
                            break;
                        }
                        _stage = RefreshStage.PruneStashes;
                        _cursor = StashSources.Count - 1;
                        break;
                    case RefreshStage.PruneStashes:
                        if (_cursor >= 0)
                        {
                            CompanyStashController source = StashSources[_cursor--];
                            if (source == null) stashes.Remove(source);
                            CctvChildTiming.Record("Radar.Prewarm.FacilityMarkers.Stashes.Prune", startedAt, 1);
                            break;
                        }
                        _stage = RefreshStage.Mainframes;
                        _cursor = 0;
                        break;
                    case RefreshStage.Mainframes:
                        if (_cursor < MainframeSources.Count)
                        {
                            MainframeSupport source = MainframeSources[_cursor++];
                            if (IsEligible(source)) StageMarker(source, MarkerKind.Mainframe);
                            CctvChildTiming.Record("Radar.Prewarm.FacilityMarkers.Mainframes.Enumerate", startedAt, 1);
                            break;
                        }
                        _stage = RefreshStage.Stashes;
                        _cursor = 0;
                        break;
                    case RefreshStage.Stashes:
                        if (_cursor < StashSources.Count)
                        {
                            CompanyStashController source = StashSources[_cursor++];
                            if (IsEligible(source)) StageMarker(source, MarkerKind.CompanyStash);
                            CctvChildTiming.Record("Radar.Prewarm.FacilityMarkers.Stashes.Enumerate", startedAt, 1);
                            break;
                        }
                        _stage = RefreshStage.Bays;
                        _cursor = 0;
                        break;
                    case RefreshStage.Bays:
                        if (_cursor < BaySources.Count)
                        {
                            SecurityDroneBay source = BaySources[_cursor++];
                            if (IsEligible(source)) StageMarker(source, MarkerKind.DroneBay, source.RadarAnchor);
                            CctvChildTiming.Record("Radar.Prewarm.FacilityMarkers.Bays.Enumerate", startedAt, 1);
                            break;
                        }
                        if (_changed || _staging.Count != Markers.Count)
                        {
                            List<MarkerSnapshot> previous = Markers;
                            Markers = _staging;
                            _staging = previous;
                        }
                        _staging.Clear();
                        MainframeSources.Clear();
                        StashSources.Clear();
                        BaySources.Clear();
                        _mainframesVersion = _capturedMainframesVersion;
                        _stashesVersion = _capturedStashesVersion;
                        _hasSnapshot = true;
                        _prewarmRequested = false;
                        _stage = RefreshStage.Idle;
                        return true;
                }
            }
            return false;
        }

        private static void StageMarker(Behaviour source, MarkerKind kind)
        {
            StageMarker(source, kind, source.transform);
        }

        private static void StageMarker(Behaviour source, MarkerKind kind, Transform target)
        {
            int index = _staging.Count;
            if (index < Markers.Count && ReferenceEquals(Markers[index].Source, source) && Markers[index].Kind == kind
                && ReferenceEquals(Markers[index].Target, target))
                _staging.Add(Markers[index]);
            else
            {
                _changed = true;
                _staging.Add(new MarkerSnapshot(source, kind, target));
            }
        }

        // The filters the old includeInactive:false scene search applied, kept identical.
        private static bool IsEligible(MainframeSupport mainframe)
        {
            return mainframe != null && mainframe.isActiveAndEnabled && mainframe.IsPhysicalMainframe;
        }

        // #1741: stash markers stay hidden until the mainframe login reveals them.
        private static bool IsEligible(CompanyStashController stash)
        {
            if (stash == null || !stash.isActiveAndEnabled)
                return false;
            MainframeSupport carrier = MainframeSupport.Active;
            return carrier != null && carrier.IsHacked;
        }

        private static bool IsEligible(SecurityDroneBay bay)
        {
            return bay != null && bay.isActiveAndEnabled;
        }

    }
}
