using System.Collections.Generic;
using DunGen;
using GameNetcodeStuff;
using Unity.Collections;
using Y4NGZCompany.Facility.Cameras;
using UnityEngine;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static class RadarOverlay
    {
        internal const int MAP_TEXTURE_WIDTH = 2048;
        internal const int MAP_TEXTURE_HEIGHT = 864;
        private const int GRID_SPACING_PX = 96;
        private const float MAP_PADDING_M = 2f;
        private const float MAP_PADDING_RATIO = 0.020f;
        private const float MIN_MAP_SPAN_M = 34f;
        private const float PAGE_REGION_RADIUS_M = 44f;
        private const float RADAR_VIEW_FILL_HEADROOM = 0.96f;
        private const float DYNAMIC_REFRESH_INTERVAL = 1f / 6f;
        private const float FLOOR_BAND_MERGE_M = 7.5f;
        private const float INTERMEDIATE_FLOOR_NOISE_MAX_AREA_RATIO = 0.22f;
        private const int INTERMEDIATE_FLOOR_NOISE_MAX_TILES = 2;
        /// <summary>Per-frame budget for the round-start radar raster; the same 3 ms
        /// slice the interior spawn passes use, so round-start work reads alike in a capture.</summary>
        private const double PREWARM_FRAME_BUDGET_MS = 3.0;
        // 96 of the 864 rows (196,608 pixels) per background-fill unit.
        private const int BACKGROUND_ROWS_PER_UNIT = 96;
        // Rows of the 2048x864 static layer copied per LabelCopy unit (3.29 ms whole).
        private const int LABEL_COPY_ROWS_PER_UNIT = 96;
        // Pixels a resumable line draws between deadline checks.
        private const int LINE_PIXELS_PER_DEADLINE_CHECK = 128;
        // Rows of the static layer copied into the private buffer per publish unit.
        private const int PUBLISH_COPY_ROWS_PER_UNIT = 96;
        private const int PUBLISH_DYNAMIC_UNIT_COUNT = 6;

        private static readonly Color32 COLOR_BG = new Color32(5, 13, 9, 255);
        private static readonly Color32 COLOR_GRID = new Color32(10, 34, 26, 255);
        private static readonly Color32 COLOR_TILE_FILL = new Color32(0, 50, 29, 255);
        private static readonly Color32 COLOR_TILE_FILL_PRIMARY = new Color32(0, 70, 38, 255);
        private static readonly Color32 COLOR_BRIDGE = new Color32(0, 128, 78, 255);
        private static readonly Color32 COLOR_TILE = new Color32(0, 238, 105, 255);
        private static readonly Color32 COLOR_TILE_SECONDARY = new Color32(0, 170, 88, 255);
        private static readonly Color32 COLOR_LABEL = new Color32(255, 184, 46, 255);
        private static readonly RadarMarkerLayout MarkerLayout = new RadarMarkerLayout();
        private static readonly Dictionary<int, string> CameraShortLabels = new Dictionary<int, string>(16);

        private static IReadOnlyList<CCTVCamera> _cameras;
        private static List<TileFootprint> _tileFootprints = new List<TileFootprint>(64);
        private static List<Vector3> _mapPoints = new List<Vector3>(128);
        private static List<FloorBand> _floorBands = new List<FloorBand>(8);
        private static List<TileFootprint> _pendingFootprints = new List<TileFootprint>(64);
        private static List<Vector3> _pendingMapPoints = new List<Vector3>(128);
        private static List<FloorBand> _pendingFloorBands = new List<FloorBand>(8);
        private static readonly List<TileFootprint> SortedFootprints = new List<TileFootprint>(64);
        private static readonly HashSet<Tile> CameraTiles = new HashSet<Tile>();
        private static readonly List<Tile> CameraTileOrder = new List<Tile>(64);
        // Each footprint tile's floor rank, filled when the floor bands are published, so a
        // camera's floor (owning tile first) is one lookup for both radar renderers.
        private static readonly Dictionary<Tile, int> TileFloorRanks = new Dictionary<Tile, int>(64);
        private static Dungeon _footprintDungeon;
        private static IReadOnlyList<Tile> _footprintTiles;
        private static int _footprintCursor;
        private static bool _collectingCameraTiles;
        private static bool _footprintsReady;
        private static readonly HashSet<Tile> _seenTiles = new HashSet<Tile>();
        private static Texture2D _mapTexture;
        private static NativeArray<Color32> _pixels;
        private static NativeArray<Color32> _staticPixels;
        private static MapBounds _cachedBounds;
        private const int EXTERIOR_STATIC_LAYER_INDEX = int.MinValue + 1;
        private static float BlipScale => Mathf.Clamp(
            Y4NGZCompany.Bootstrap.SurveillanceBootstrap.Config?.RadarBlipScale?.Value ?? 1f, 0.5f, 2.5f);
        private static bool _dirty = true;
        // Bumped with every _dirty = true. The prewarm's dynamic layer records the
        // revision it drew from; a commit a frame later that finds a newer one leaves _dirty set,
        // so the next ResolveMapTexture redraws instead of keeping a stale highlight.
        private static int _dirtyRevision;
        private static int _publishDrawnRevision;
        private static bool _staticDirty = true;
        private static int _cachedFloorIndex = -1;
        private static float _nextDynamicRefreshTime;
        // The floor label's last tab line or camera name and the label built from it, so an
        // unchanged label reaches its per-frame readers without a new string.
        private static string _labelTabs;
        private static string _tabFloorLabel;
        private static string _labelCameraName;
        private static string _cameraFloorLabel;

        // Stage durations (Stopwatch ticks) of the last run of each stage, summed over its
        // units; BeginStaticRaster zeroes the static-layer stages and BeginPrewarm all of them, so
        // a stage that did not run during the prewarm reports 0.
        private static long _allocTicks;
        private static long _fillGridTicks;
        private static long _boundsTicks;
        private static long _fillsTicks;
        private static long _bridgesTicks;
        private static long _outlinesTicks;
        private static long _labelCopyTicks;
        private static long _copyDynamicTicks;
        private static long _applyTicks;
        private static long _footprintTicks;
        private static long _contractMarkersTicks;
        private static long _facilityMarkersTicks;

        // The static layer as resumable units, in the order the single-call raster
        // drew it. RebuildStaticMap runs them all in one call; the prewarm steps them per frame.
        private enum StaticRasterStage
        {
            Background,
            Grid,
            Bounds,
            Fills,
            Bridges,
            Outlines,
            LabelCopy,
            Done,
        }

        // The round-start prewarm, stepped once per frame from LateUpdate.
        // The publish tail is three stages: the static layer is copied into the private
        // buffer in row chunks, the dynamic layer is drawn one layer per unit, and only then does
        // the buffer, a live view of the texture's CPU data, go to the GPU in one Apply.
        private enum PrewarmStage
        {
            Idle,
            Footprints,
            Texture,
            StaticBuffer,
            StaticLayer,
            ContractMarkers,
            FacilityMarkers,
            PublishCopy,
            PublishDynamic,
            Publish,
        }

        // The floor index as resumable units: the
        // sort, one band merge per footprint, collapse plus entrance ranks, one floor index per
        // footprint. The pending footprint and band lists swap in only after Done. BeginFootprints
        // and ClearCameras reset it to None.
        private enum FloorIndexStage
        {
            None,
            Sort,
            SortInsert,
            Bands,
            Ranks,
            Assign,
            Done,
        }

        private static readonly long PrewarmBudgetTicks =
            (long)(PREWARM_FRAME_BUDGET_MS * System.Diagnostics.Stopwatch.Frequency / 1000.0);
        private static StaticRasterStage _rasterStage = StaticRasterStage.Done;
        private static int _rasterCursor;
        private static bool _fillInProgress;
        private static TriangleRowCursor _fillFirstTriangle;
        private static TriangleRowCursor _fillSecondTriangle;
        private static Color32 _fillColor;
        private static bool _rasterHasActiveFloor;
        private static int _rasterActiveFloorRank;
        private static int _rasterActiveFloorIndex;
        private static PrewarmStage _prewarmStage = PrewarmStage.Idle;
        private static int _prewarmArmedFrame = -1;
        private static int _prewarmFrames;
        private static long _prewarmWorkTicks;
        private static long _prewarmWorstSliceTicks;
        private static FloorIndexStage _floorStage = FloorIndexStage.None;
        private static int _floorCursor;
        // Rows copied in PublishCopy, then dynamic units drawn in PublishDynamic.
        private static int _publishCursor;
        private static bool _publishIsInterior;
        private static bool _publishHasActiveFloor;
        private static int _publishActiveFloorRank;
        // The Bridges stage's intra-footprint cursor: the doorway being drawn and the
        // thick line in flight, so a 3 ms deadline can stop inside one tile and resume next frame.
        private static int _bridgeDoorway;
        private static ThickLineCursor _bridgeLine;

        // The deadline is only checked between units, so a unit that starts at 2.5 ms ends past it.
        // Each unit kind remembers a smoothed cost; a unit that is expected to end past the
        // deadline waits for the next slice unless it would be the slice's first (no starvation).
        private enum PrewarmUnit
        {
            FootprintTile,
            FloorSort,
            FloorSortInsert,
            FloorBand,
            FloorRanks,
            FloorAssign,
            StaticBackground,
            StaticGrid,
            StaticBounds,
            StaticFills,
            StaticBridges,
            StaticOutlines,
            StaticLabelCopy,
            Count,
        }

        private static readonly long[] _unitCostTicks = new long[(int)PrewarmUnit.Count];
        private static int _sliceUnits;

        private static bool UnitFits(PrewarmUnit kind, long now, long deadline)
        {
            return _sliceUnits == 0 || now + _unitCostTicks[(int)kind] <= deadline;
        }

        private static void NoteUnit(PrewarmUnit kind, long elapsedTicks)
        {
            long previous = _unitCostTicks[(int)kind];
            _unitCostTicks[(int)kind] = previous == 0L ? elapsedTicks : (previous + elapsedTicks) >> 1;
            _sliceUnits++;
        }

        /// <summary>True from <see cref="BeginPrewarm"/> until the sliced raster
        /// publishes or is cancelled; LateUpdate steps the prewarm only while it is set.</summary>
        internal static bool PrewarmPending => _prewarmStage != PrewarmStage.Idle;

        internal static Texture ResolveMapTexture()
        {
            // Do not expose a partial prewarm, or rasterize the static layer for a pulse.
            if (_prewarmStage != PrewarmStage.Idle || !_footprintsReady) return null;
            EnsureTexture();
            float now = Time.unscaledTime;
            if (now >= _nextDynamicRefreshTime) _dirty = true;
            if (_dirty) Redraw();
            return _mapTexture;
        }

        /// <summary>
        /// Arms the first full map raster for the camera set Assign just bound, so the first focus
        /// entry only runs the cheap dynamic redraw. <see cref="StepPrewarm"/> pays the raster
        /// from the next frame on, about PREWARM_FRAME_BUDGET_MS per frame.
        /// </summary>
        internal static void BeginPrewarm()
        {
            if (_cameras == null) return;
            BeginFootprints();
            ContractObjectiveProvider.PreparePrewarm();
            FacilityRadarMarkerProvider.PreparePrewarm();
            _footprintTicks = 0L;
            _allocTicks = 0L;
            _fillGridTicks = 0L;
            _boundsTicks = 0L;
            _fillsTicks = 0L;
            _bridgesTicks = 0L;
            _outlinesTicks = 0L;
            _labelCopyTicks = 0L;
            _contractMarkersTicks = 0L;
            _facilityMarkersTicks = 0L;
            _copyDynamicTicks = 0L;
            _applyTicks = 0L;
            _prewarmFrames = 0;
            _prewarmWorkTicks = 0L;
            _prewarmWorstSliceTicks = 0L;
            System.Array.Clear(_unitCostTicks, 0, _unitCostTicks.Length);
            _prewarmArmedFrame = Time.frameCount;
            _prewarmStage = PrewarmStage.Footprints;
            _publishCursor = 0;
        }

        /// <summary>
        /// One budgeted slice of the armed prewarm. LateUpdate calls it once per frame
        /// while <see cref="PrewarmPending"/>; the arming frame is skipped so Assign's frame
        /// carries none of the raster.
        /// </summary>
        internal static void StepPrewarm()
        {
            if (_prewarmStage == PrewarmStage.Idle || Time.frameCount == _prewarmArmedFrame) return;
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _sliceUnits = 0;
            bool published = false;
            try
            {
                published = RunPrewarmSlice(startedAt + PrewarmBudgetTicks);
            }
            catch (System.Exception ex)
            {
                // Never turn a failed partial footprint/raster into a synchronous focus-entry
                // rebuild. A later SetCameras/BeginPrewarm starts a fresh generation.
                _prewarmStage = PrewarmStage.Idle;
                _footprintsReady = false;
                ContractObjectiveProvider.Clear();
                FacilityRadarMarkerProvider.Clear();
                if (Y4NGZCore.Diagnostics.LogGate.Once("LethalCCTV.RadarOverlay.prewarm", Y4NGZCore.Diagnostics.LogScope.Round))
                {
                    Y4NGZCompany.Bootstrap.SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Radar map prewarm threw; the CCTV radar overlay map is not drawn until the cameras are bound again; check the Debug log for the exception and for mods that change the facility layout.");
                    Y4NGZCompany.Bootstrap.SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Radar map prewarm failed: {ex}");
                }
            }

            long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - startedAt;
            _prewarmFrames++;
            _prewarmWorkTicks += elapsed;
            if (elapsed > _prewarmWorstSliceTicks) _prewarmWorstSliceTicks = elapsed;
            if (published) LogPrewarmCompleted();
        }

        /// <summary>Runs cursor work up to a Stopwatch deadline. Opaque engine/API operations
        /// have separate child timers; their single-call cost cannot be preempted here.</summary>
        private static bool RunPrewarmSlice(long deadline)
        {
            if (ResolveDungeonOrNull() != _footprintDungeon)
            {
                SetCameras(_cameras);
                BeginPrewarm();
                return false;
            }
            switch (_prewarmStage)
            {
                case PrewarmStage.Footprints:
                {
                    long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (StepFootprints(deadline)) _prewarmStage = PrewarmStage.Texture;
                    _footprintTicks += System.Diagnostics.Stopwatch.GetTimestamp() - startedAt;
                    return false;
                }
                case PrewarmStage.Texture:
                    // The texture and the static buffer each get their own slice; the static
                    // raster starts on the one after the buffer. A later round that finds them
                    // allocated goes straight on.
                    if (!HasMapTexture)
                    {
                        CreateMapTexture();
                        _prewarmStage = PrewarmStage.StaticBuffer;
                        return false;
                    }
                    goto case PrewarmStage.StaticBuffer;
                case PrewarmStage.StaticBuffer:
                {
                    bool allocating = !_staticPixels.IsCreated;
                    if (allocating) CreateStaticBuffer();
                    ResolveDynamicView(out bool isInterior, out _, out _);
                    ResolveStaticLayerFloor(isInterior, out bool hasActiveFloor, out int activeFloorRank, out int activeFloorIndex);
                    BeginStaticRaster(hasActiveFloor, activeFloorRank, activeFloorIndex);
                    _prewarmStage = PrewarmStage.StaticLayer;
                    if (!allocating && StepStaticRaster(deadline)) _prewarmStage = PrewarmStage.ContractMarkers;
                    return false;
                }
                case PrewarmStage.StaticLayer:
                    if (StepStaticRaster(deadline)) _prewarmStage = PrewarmStage.ContractMarkers;
                    return false;
                case PrewarmStage.ContractMarkers:
                {
                    long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (ContractObjectiveProvider.StepRefreshMarkers(deadline))
                        _prewarmStage = PrewarmStage.FacilityMarkers;
                    _contractMarkersTicks += System.Diagnostics.Stopwatch.GetTimestamp() - startedAt;
                    return false;
                }
                case PrewarmStage.FacilityMarkers:
                {
                    long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (FacilityRadarMarkerProvider.StepRefresh(deadline))
                    {
                        _publishCursor = 0;
                        _prewarmStage = PrewarmStage.PublishCopy;
                    }
                    _facilityMarkersTicks += System.Diagnostics.Stopwatch.GetTimestamp() - startedAt;
                    return false;
                }
                case PrewarmStage.PublishCopy:
                    if (StaticContextChanged())
                    {
                        RestartStaticLayer();
                        return false;
                    }
                    if (StepPublishCopy(deadline))
                    {
                        _publishCursor = 0;
                        _prewarmStage = PrewarmStage.PublishDynamic;
                    }
                    return false;
                case PrewarmStage.PublishDynamic:
                    if (StaticContextChanged())
                    {
                        RestartStaticLayer();
                        return false;
                    }
                    if (StepPublishDynamic(deadline))
                        _prewarmStage = PrewarmStage.Publish;
                    return false;
                case PrewarmStage.Publish:
                {
                    if (StaticContextChanged())
                    {
                        RestartStaticLayer();
                        return false;
                    }
                    ResolveDynamicView(out bool isInterior, out bool hasFloor, out int floorRank);
                    if (isInterior != _publishIsInterior || hasFloor != _publishHasActiveFloor ||
                        (hasFloor && floorRank != _publishActiveFloorRank))
                    {
                        _publishCursor = 0;
                        _prewarmStage = PrewarmStage.PublishCopy;
                        return false;
                    }
                    bool stale = _publishDrawnRevision != _dirtyRevision;
                    CommitMapPixels();
                    if (stale) _dirty = true;
                    _prewarmStage = PrewarmStage.Idle;
                    return true;
                }
                default:
                    return false;
            }
        }

        private static bool StaticContextChanged()
        {
            ResolveDynamicView(out bool isInterior, out _, out _);
            ResolveStaticLayerFloor(isInterior, out _, out _, out int floorIndex);
            return _staticDirty || floorIndex != _rasterActiveFloorIndex ||
                (!isInterior && !IsWorldInsideBounds(ResolveExteriorFocus(), _cachedBounds, -MAP_PADDING_M));
        }

        private static void RestartStaticLayer()
        {
            ResolveDynamicView(out bool isInterior, out _, out _);
            ResolveStaticLayerFloor(isInterior, out bool hasFloor, out int floorRank, out int floorIndex);
            BeginStaticRaster(hasFloor, floorRank, floorIndex);
            _publishCursor = 0;
            _prewarmStage = PrewarmStage.StaticLayer;
        }

        private static bool StepPublishCopy(long deadline)
        {
            while (_publishCursor < MAP_TEXTURE_HEIGHT)
            {
                long unitStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                if (unitStartedAt >= deadline) return false;
                int endRow = Mathf.Min(MAP_TEXTURE_HEIGHT, _publishCursor + PUBLISH_COPY_ROWS_PER_UNIT);
                int start = _publishCursor * MAP_TEXTURE_WIDTH;
                NativeArray<Color32>.Copy(_staticPixels, start, _pixels, start, (endRow - _publishCursor) * MAP_TEXTURE_WIDTH);
                int rows = endRow - _publishCursor;
                _publishCursor = endRow;
                _copyDynamicTicks += System.Diagnostics.Stopwatch.GetTimestamp() - unitStartedAt;
                CctvChildTiming.Record("Radar.Publish.Copy", unitStartedAt, rows);
            }
            return true;
        }

        // The prewarm publish draws from the cached marker snapshots its marker stages refreshed.
        private static bool StepPublishDynamic(long deadline)
        {
            MapBounds bounds = _cachedBounds;
            if (_publishCursor == 0)
            {
                ResolveDynamicView(out _publishIsInterior, out _publishHasActiveFloor, out _publishActiveFloorRank);
                MarkerLayout.Clear();
                _publishDrawnRevision = _dirtyRevision;
            }
            while (_publishCursor < PUBLISH_DYNAMIC_UNIT_COUNT)
            {
                long unitStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                if (unitStartedAt >= deadline) return false;
                int unit = _publishCursor++;
                string timer;
                switch (unit)
                {
                    case 0:
                        DrawCameraDots(bounds, _publishIsInterior, _publishHasActiveFloor, _publishActiveFloorRank);
                        timer = "Radar.Publish.Dynamic.Cameras";
                        break;
                    case 1:
                        DrawDynamicEntities(bounds, _publishIsInterior, _publishHasActiveFloor, _publishActiveFloorRank);
                        timer = "Radar.Publish.Dynamic.Entities";
                        break;
                    case 2:
                        DrawSupportFixtures(bounds, _publishIsInterior, _publishHasActiveFloor, _publishActiveFloorRank, useCachedMarkers: true);
                        timer = "Radar.Publish.Dynamic.SupportFixtures";
                        break;
                    case 3:
                        DrawContractObjectiveRoom(ContractObjectiveProvider.CachedMarkers, bounds, _publishIsInterior, _publishHasActiveFloor, _publishActiveFloorRank);
                        timer = "Radar.Publish.Dynamic.ContractRoom";
                        break;
                    case 4:
                        DrawEntranceAndShipMarkers(bounds, _publishIsInterior, _publishHasActiveFloor, _publishActiveFloorRank);
                        timer = "Radar.Publish.Dynamic.Entrances";
                        break;
                    default:
                        DrawLooseScrap(bounds, _publishIsInterior, _publishHasActiveFloor, _publishActiveFloorRank);
                        timer = "Radar.Publish.Dynamic.Scrap";
                        break;
                }
                _copyDynamicTicks += System.Diagnostics.Stopwatch.GetTimestamp() - unitStartedAt;
                CctvChildTiming.Record(timer, unitStartedAt);
            }
            return true;
        }

        private static void LogPrewarmCompleted()
        {
            double workMs = TicksToMs(_prewarmWorkTicks);
            double worstSliceMs = TicksToMs(_prewarmWorstSliceTicks);
            // A slice over 20 ms is a real hitch and warns; otherwise the once-per-round
            // receipt rule applies (Info above 20 ms of summed work, else Debug).
            CctvLogTier tier = worstSliceMs > CctvDiagnosticLogPolicy.ReportAboveMilliseconds
                ? CctvLogTier.Warning
                : CctvDiagnosticLogPolicy.RoundReceipt(workMs);
            Y4NGZCompany.Bootstrap.SurveillanceBootstrap.LogAt(
                Y4NGZCompany.Bootstrap.SurveillanceBootstrap.Log,
                tier,
                $"[LethalCCTV.Timing] radar prewarm took {workMs:0.0}ms over {_prewarmFrames} frame(s), " +
                $"worst slice {worstSliceMs:0.0}ms (budget {PREWARM_FRAME_BUDGET_MS:0.0}ms): " +
                $"footprintBuild={TicksToMs(_footprintTicks):0.0}ms " +
                $"alloc={TicksToMs(_allocTicks):0.0}ms fillGrid={TicksToMs(_fillGridTicks):0.0}ms " +
                $"bounds={TicksToMs(_boundsTicks):0.0}ms fills={TicksToMs(_fillsTicks):0.0}ms " +
                $"bridges={TicksToMs(_bridgesTicks):0.0}ms outlines={TicksToMs(_outlinesTicks):0.0}ms " +
                $"label+copy={TicksToMs(_labelCopyTicks):0.0}ms contractMarkers={TicksToMs(_contractMarkersTicks):0.0}ms " +
                $"facilityMarkers={TicksToMs(_facilityMarkersTicks):0.0}ms " +
                $"tail: copy+dynamic={TicksToMs(_copyDynamicTicks):0.0}ms " +
                $"apply={TicksToMs(_applyTicks):0.0}ms; " +
                $"footprints={_tileFootprints.Count} (#1433, #1478)");
        }

        private static double TicksToMs(long ticks)
        {
            return ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        internal static string GetActiveInteriorFloorLabel()
        {
            ResolveDynamicView(out bool isInterior, out bool hasFloor, out _);
            if (!isInterior) return "RADAR MAP  OUTSIDE";
            // The shared floor tabs, whichever renderer is on screen.
            if (hasFloor) return GetFloorTabsLabel();
            // No published floor set yet: the label without tabs. Without bands every rank is 0.
            PlayerControllerB highlighted = RadarMarkerStyle.HighlightedPlayerProvider?.Invoke();
            CCTVCamera active = MonitorFocus.GetActiveCamera();
            if (highlighted == null && active != null)
            {
                string name = active.ResolvedLabel;
                if (!string.Equals(name, _labelCameraName, System.StringComparison.Ordinal))
                {
                    _labelCameraName = name;
                    _cameraFloorLabel = "RADAR MAP  " + name;
                }
                return _cameraFloorLabel;
            }
            return highlighted != null ? "RADAR MAP  FLOOR 1" : "RADAR MAP";
        }

        /// <summary>"RADAR MAP  " and the floor tab line, rebuilt only when the tab line changes.</summary>
        internal static string GetFloorTabsLabel()
        {
            string tabs = RadarFloorTabs.TabLine;
            if (!ReferenceEquals(tabs, _labelTabs))
            {
                _labelTabs = tabs;
                _tabFloorLabel = "RADAR MAP  " + tabs;
            }
            return _tabFloorLabel;
        }

        internal static void SetCameras(IReadOnlyList<CCTVCamera> cameras)
        {
            ClearCameras();
            _cameras = cameras;
            // Block all readers immediately, including those called by SelectCameras before
            // BeginPrewarm arms the first LateUpdate.
            _prewarmStage = cameras != null ? PrewarmStage.Footprints : PrewarmStage.Idle;
            _staticDirty = true;
            _dirty = true;
            _dirtyRevision++;
            _nextDynamicRefreshTime = 0f;
        }

        internal static void ClearCameras()
        {
            _prewarmStage = PrewarmStage.Idle;
            EnterRasterStage(StaticRasterStage.Done);
            _cameras = null;
            _tileFootprints.Clear();
            _mapPoints.Clear();
            _floorBands.Clear();
            TileFloorRanks.Clear();
            RadarFloorTabs.Reset();
            _pendingFootprints.Clear();
            _pendingMapPoints.Clear();
            _pendingFloorBands.Clear();
            SortedFootprints.Clear();
            _floorStage = FloorIndexStage.None;
            _floorCursor = 0;
            CameraTiles.Clear();
            CameraTileOrder.Clear();
            _seenTiles.Clear();
            _footprintDungeon = null;
            _footprintTiles = null;
            _footprintsReady = false;
            ContractObjectiveProvider.Clear();
            _staticDirty = true;
            _dirty = true;
            _dirtyRevision++;
            _nextDynamicRefreshTime = 0f;
            MarkerLayout.Clear();
            CameraShortLabels.Clear();
            FacilityRadarMarkerProvider.Clear();
        }

        internal static void UpdateHighlights()
        {
            _dirty = true;
            _dirtyRevision++;
        }

        internal static void Shutdown()
        {
            ClearCameras();
            if (_mapTexture != null)
            {
                UnityEngine.Object.Destroy(_mapTexture);
                _mapTexture = null;
            }
            _pixels = default;
            if (_staticPixels.IsCreated) _staticPixels.Dispose();
            _staticPixels = default;
            _dirty = true;
            _dirtyRevision++;
            _staticDirty = true;
            _cachedFloorIndex = -1;
            VanillaRadarFeed.Shutdown();
        }

        private static bool HasMapTexture => _mapTexture != null && _pixels.IsCreated;

        private static void EnsureTexture()
        {
            if (!HasMapTexture) CreateMapTexture();
            if (!_staticPixels.IsCreated) CreateStaticBuffer();
        }

        // The pixel buffer is a view of the texture's CPU data, so a write lands in the texture
        // and Apply uploads it. Its first content is never read: the static raster's background
        // fill covers every row before the first copy into the static layer.
        private static void CreateMapTexture()
        {
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _mapTexture = new Texture2D(MAP_TEXTURE_WIDTH, MAP_TEXTURE_HEIGHT, TextureFormat.RGBA32, false)
            {
                name = "LethalCCTV_RadarSchematic",
                filterMode = FilterMode.Point,
                wrapMode = TextureWrapMode.Clamp,
            };
            _pixels = _mapTexture.GetPixelData<Color32>(0);
            _dirty = true;
            _dirtyRevision++;
            _staticDirty = true;
            _allocTicks += System.Diagnostics.Stopwatch.GetTimestamp() - startedAt;
            CctvChildTiming.Record("Radar.Prewarm.Texture", startedAt);
        }

        private static void CreateStaticBuffer()
        {
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _staticPixels = new NativeArray<Color32>(
                MAP_TEXTURE_WIDTH * MAP_TEXTURE_HEIGHT, Allocator.Persistent, NativeArrayOptions.ClearMemory);
            _staticDirty = true;
            _allocTicks += System.Diagnostics.Stopwatch.GetTimestamp() - startedAt;
            CctvChildTiming.Record("Radar.Prewarm.StaticBuffer", startedAt);
        }

        private static void BeginFootprints()
        {
            _pendingFootprints.Clear();
            _pendingMapPoints.Clear();
            _pendingFloorBands.Clear();
            _seenTiles.Clear();
            CameraTiles.Clear();
            CameraTileOrder.Clear();
            _footprintDungeon = ResolveDungeonOrNull();
            _footprintTiles = _footprintDungeon != null ? _footprintDungeon.AllTiles : null;
            _footprintCursor = 0;
            _collectingCameraTiles = true;
            _footprintsReady = false;
            _floorStage = FloorIndexStage.None;
            _floorCursor = 0;
        }

        private static bool StepFootprints(long deadline)
        {
            while (System.Diagnostics.Stopwatch.GetTimestamp() < deadline)
            {
                long startedAt = CctvChildTiming.Start();
                if (_collectingCameraTiles)
                {
                    if (_cameras != null && _footprintCursor < _cameras.Count)
                    {
                        CCTVCamera camera = _cameras[_footprintCursor++];
                        if (camera != null)
                        {
                            _pendingMapPoints.Add(camera.transform.position);
                            if (camera.OwningTile != null && CameraTiles.Add(camera.OwningTile))
                                CameraTileOrder.Add(camera.OwningTile);
                        }
                        CctvChildTiming.Record("Radar.Prewarm.Footprints.Camera", startedAt, 1);
                        continue;
                    }
                    _collectingCameraTiles = false;
                    _footprintCursor = 0;
                    if (_footprintTiles == null || _footprintTiles.Count == 0)
                        _footprintTiles = CameraTileOrder;
                }
                if (_footprintCursor < _footprintTiles.Count)
                {
                    long unitStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (!UnitFits(PrewarmUnit.FootprintTile, unitStartedAt, deadline))
                        return false;
                    Tile tile = _footprintTiles[_footprintCursor++];
                    AddTileFootprint(tile, CameraTiles.Contains(tile));
                    NoteUnit(PrewarmUnit.FootprintTile, System.Diagnostics.Stopwatch.GetTimestamp() - unitStartedAt);
                    CctvChildTiming.Record("Radar.Prewarm.Footprints.Tile", startedAt, 1);
                    continue;
                }

                // Floor grouping consumes the completed set, never a half-built tile list; it runs
                // in its own deadline-checked units and the pending lists swap in only once done.
                if (_floorStage == FloorIndexStage.None)
                    _floorStage = FloorIndexStage.Sort;
                bool floorsDone = StepFloorIndices(_pendingFootprints, _pendingFloorBands, deadline);
                CctvChildTiming.Record("Radar.Prewarm.Footprints.Floors", startedAt, _pendingFootprints.Count);
                if (!floorsDone)
                    return false;
                _floorStage = FloorIndexStage.None;
                List<TileFootprint> oldFootprints = _tileFootprints;
                List<Vector3> oldPoints = _mapPoints;
                List<FloorBand> oldBands = _floorBands;
                _tileFootprints = _pendingFootprints;
                _mapPoints = _pendingMapPoints;
                _floorBands = _pendingFloorBands;
                _pendingFootprints = oldFootprints;
                _pendingMapPoints = oldPoints;
                _pendingFloorBands = oldBands;
                _pendingFootprints.Clear();
                _pendingMapPoints.Clear();
                _pendingFloorBands.Clear();
                SortedFootprints.Clear();
                PublishFloorBands();
                _footprintsReady = true;
                return true;
            }
            return false;
        }

        // The floor set both renderers classify markers against. Runs once per prewarm,
        // on the frame the completed footprint and band lists swap in, whichever radar is shown.
        private static void PublishFloorBands()
        {
            TileFloorRanks.Clear();
            for (int i = 0; i < _tileFootprints.Count; i++)
            {
                Tile tile = _tileFootprints[i].Tile;
                if (tile != null)
                    TileFloorRanks[tile] = _tileFootprints[i].FloorIndex;
            }
            RadarFloorTabs.ClearBands();
            for (int i = 0; i < _floorBands.Count; i++)
                RadarFloorTabs.AddBand(_floorBands[i].CenterY, _floorBands[i].Rank);
        }

        private static void AddTileFootprint(Tile tile, bool primary)
        {
            if (tile == null || _seenTiles.Contains(tile) || tile.Placement == null) return;
            _seenTiles.Add(tile);

            Bounds local = DungeonCameraSpawner.ComputeWorldAabbLocal(tile);
            if (local.size.sqrMagnitude < 1e-6f)
            {
                local = tile.Placement.LocalBounds;
            }
            if (local.size.sqrMagnitude < 1e-6f) return;

            Vector3[] corners = new Vector3[4];
            Vector3 min = local.min;
            Vector3 max = local.max;
            corners[0] = ToWorld(tile, new Vector3(min.x, local.center.y, min.z));
            corners[1] = ToWorld(tile, new Vector3(max.x, local.center.y, min.z));
            corners[2] = ToWorld(tile, new Vector3(max.x, local.center.y, max.z));
            corners[3] = ToWorld(tile, new Vector3(min.x, local.center.y, max.z));
            for (int c = 0; c < corners.Length; c++) _pendingMapPoints.Add(corners[c]);
            DoorwayMarker[] doorways = CollectDoorwayMarkers(tile);
            Vector3 center = ToWorld(tile, local.center);
            float floorY = ResolveTileFloorY(tile, local);
            float area = Mathf.Max(1f, Mathf.Abs(local.size.x * local.size.z));
            _pendingFootprints.Add(new TileFootprint(tile, corners, center, floorY, area, primary, floorIndex: 0, doorways));
        }

        /// <summary>Runs floor-index units while <paramref name="deadline"/> (a Stopwatch
        /// timestamp) has not passed; true once every footprint carries its floor rank.</summary>
        private static bool StepFloorIndices(List<TileFootprint> footprints, List<FloorBand> bands, long deadline)
        {
            while (_floorStage != FloorIndexStage.Done)
            {
                long unitStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                if (unitStartedAt >= deadline) return false;
                PrewarmUnit kind = FloorUnitKind(_floorStage);
                if (!UnitFits(kind, unitStartedAt, deadline)) return false;
                long childStartedAt = CctvChildTiming.Start();
                switch (_floorStage)
                {
                    case FloorIndexStage.Sort:
                        bands.Clear();
                        SortedFootprints.Clear();
                        SortedFootprints.AddRange(footprints);
                        // The insertion pass that follows is hand-written: List.Sort over this struct
                        // JIT-compiles a generic sort on first use (a ~2 ms unit).
                        _floorCursor = 1;
                        if (footprints.Count == 0)
                            _floorStage = FloorIndexStage.Done;
                        else if (footprints.Count == 1)
                        {
                            _floorCursor = 0;
                            _floorStage = FloorIndexStage.Bands;
                        }
                        else
                            _floorStage = FloorIndexStage.SortInsert;
                        CctvChildTiming.Record("Radar.Prewarm.Footprints.Floors.Sort", childStartedAt, footprints.Count);
                        break;
                    case FloorIndexStage.SortInsert:
                    {
                        TileFootprint inserted = SortedFootprints[_floorCursor];
                        int at = _floorCursor - 1;
                        while (at >= 0 && SortedFootprints[at].FloorY > inserted.FloorY)
                        {
                            SortedFootprints[at + 1] = SortedFootprints[at];
                            at--;
                        }
                        SortedFootprints[at + 1] = inserted;
                        _floorCursor++;
                        if (_floorCursor >= SortedFootprints.Count)
                        {
                            _floorCursor = 0;
                            _floorStage = FloorIndexStage.Bands;
                        }
                        break;
                    }
                    case FloorIndexStage.Bands:
                    {
                        TileFootprint footprint = SortedFootprints[_floorCursor++];
                        int bandIndex = FindNearestFloorBandIndex(footprint.FloorY, bands);
                        if (bandIndex < 0 || Mathf.Abs(bands[bandIndex].CenterY - footprint.FloorY) > FLOOR_BAND_MERGE_M)
                        {
                            // Same result as Add + Sort by CenterY, without the generic sort.
                            var band = new FloorBand(footprint.FloorY, footprint.Area);
                            int at = bands.Count;
                            while (at > 0 && bands[at - 1].CenterY > band.CenterY)
                                at--;
                            bands.Insert(at, band);
                        }
                        else
                        {
                            bands[bandIndex].Add(footprint.FloorY, footprint.Area);
                        }
                        if (_floorCursor >= SortedFootprints.Count)
                            _floorStage = FloorIndexStage.Ranks;
                        break;
                    }
                    case FloorIndexStage.Ranks:
                    {
                        CollapseIntermediateFloorNoiseBands(bands);
                        int entranceBand = ResolveMainEntranceFloorBandIndex(footprints, bands);
                        for (int i = 0; i < bands.Count; i++)
                            bands[i].Rank = i - entranceBand;
                        _floorCursor = 0;
                        _floorStage = FloorIndexStage.Assign;
                        CctvChildTiming.Record("Radar.Prewarm.Footprints.Floors.Ranks", childStartedAt, bands.Count);
                        break;
                    }
                    default:
                    {
                        TileFootprint footprint = footprints[_floorCursor];
                        int band = FindNearestFloorBandIndex(footprint.FloorY, bands);
                        int floorRank = band >= 0 ? bands[band].Rank : 0;
                        footprints[_floorCursor] = footprint.WithFloorIndex(floorRank);
                        _floorCursor++;
                        if (_floorCursor >= footprints.Count)
                            _floorStage = FloorIndexStage.Done;
                        break;
                    }
                }
                NoteUnit(kind, System.Diagnostics.Stopwatch.GetTimestamp() - unitStartedAt);
            }
            return true;
        }

        private static PrewarmUnit FloorUnitKind(FloorIndexStage stage)
        {
            switch (stage)
            {
                case FloorIndexStage.Sort: return PrewarmUnit.FloorSort;
                case FloorIndexStage.SortInsert: return PrewarmUnit.FloorSortInsert;
                case FloorIndexStage.Bands: return PrewarmUnit.FloorBand;
                case FloorIndexStage.Ranks: return PrewarmUnit.FloorRanks;
                default: return PrewarmUnit.FloorAssign;
            }
        }

        private static Dungeon ResolveDungeonOrNull()
        {
            RoundManager rm = RoundManager.Instance;
            RuntimeDungeon rtd = rm != null ? rm.dungeonGenerator : null;
            DungeonGenerator gen = rtd != null ? rtd.Generator : null;
            return gen != null ? gen.CurrentDungeon : null;
        }

        private static Vector3 ToWorld(Tile tile, Vector3 local)
        {
            return tile.Placement.Position + tile.Placement.Rotation * local;
        }

        private static float ResolveTileFloorY(Tile tile, Bounds local)
        {
            if (tile == null || tile.Placement == null) return 0f;

            Vector3 basePoint = new Vector3(local.center.x, local.min.y, local.center.z);
            float floorY = ToWorld(tile, basePoint).y;

            if (tile.UsedDoorways != null)
            {
                for (int i = 0; i < tile.UsedDoorways.Count; i++)
                {
                    Doorway doorway = tile.UsedDoorways[i];
                    if (doorway == null) continue;
                    float doorwayY = doorway.transform.position.y;
                    if (Mathf.Abs(doorwayY - floorY) <= FLOOR_BAND_MERGE_M)
                        floorY = Mathf.Min(floorY, doorwayY);
                }
            }

            return floorY;
        }

        private static int ResolveMainEntranceFloorBandIndex(List<TileFootprint> footprints, List<FloorBand> bands)
        {
            if (bands.Count == 0) return 0;
            EntranceTeleport entrance = CctvTargetRegistry.FindInteriorMainEntrance();
            if (entrance == null)
                return FindNearestFloorBandIndex(0f, bands);
            Vector3 entrancePosition = (entrance.entrancePoint != null ? entrance.entrancePoint : entrance.transform).position;

            int bestFootprint = -1;
            float bestScore = float.PositiveInfinity;
            for (int i = 0; i < footprints.Count; i++)
            {
                TileFootprint footprint = footprints[i];
                Vector3 delta = footprint.Center - entrancePosition;
                float vertical = Mathf.Abs(footprint.FloorY - entrancePosition.y);
                float score = delta.x * delta.x + delta.z * delta.z + vertical * vertical * 16f;
                if (score >= bestScore) continue;
                bestFootprint = i;
                bestScore = score;
            }

            if (bestFootprint >= 0)
                return FindNearestFloorBandIndex(footprints[bestFootprint].FloorY, bands);

            return FindNearestFloorBandIndex(entrancePosition.y, bands);
        }

        private static string FormatFloorLabel(int floorRank)
        {
            if (floorRank == 0) return "FLOOR 1";
            if (floorRank > 0) return "FLOOR " + (floorRank + 1).ToString();
            if (floorRank == -1) return "BASEMENT";
            if (floorRank == -2) return "SUB-BASEMENT";
            return "SUB-BASEMENT " + (-floorRank - 1).ToString();
        }

        private static void Redraw(bool useCachedMarkers = false)
        {
            EnsureTexture();

            ResolveDynamicView(out bool isInterior, out bool dynamicHasFloor, out int dynamicFloorRank);
            ResolveStaticLayerFloor(isInterior, out bool hasActiveFloor, out int activeFloorRank, out int activeFloorIndex);
            // The static layer (background, grid, footprints, bridges,
            // labels) does not depend on the current page; page/active camera dots
            // are drawn in the dynamic pass below. Keying the static rebuild on
            // CurrentPage would force the full ~100ms raster on every page change.
            if (!isInterior && !IsWorldInsideBounds(ResolveExteriorFocus(), _cachedBounds, -MAP_PADDING_M))
                _staticDirty = true;
            if (_staticDirty || _cachedFloorIndex != activeFloorIndex)
            {
                RebuildStaticMap(hasActiveFloor, activeFloorRank, activeFloorIndex);
            }

            long tailStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _pixels.CopyFrom(_staticPixels);
            MapBounds bounds = _cachedBounds;
            MarkerLayout.Clear();
            hasActiveFloor = dynamicHasFloor;
            activeFloorRank = dynamicFloorRank;
            DrawCameraDots(bounds, isInterior, hasActiveFloor, activeFloorRank);

            IReadOnlyList<ContractObjectiveProvider.MarkerSnapshot> contractMarkers = useCachedMarkers
                ? ContractObjectiveProvider.CachedMarkers : ContractObjectiveProvider.GetMarkers();
            DrawDynamicEntities(bounds, isInterior, hasActiveFloor, activeFloorRank);
            DrawSupportFixtures(bounds, isInterior, hasActiveFloor, activeFloorRank, useCachedMarkers);
            DrawContractObjectiveRoom(contractMarkers, bounds, isInterior, hasActiveFloor, activeFloorRank);
            DrawEntranceAndShipMarkers(bounds, isInterior, hasActiveFloor, activeFloorRank);
            DrawLooseScrap(bounds, isInterior, hasActiveFloor, activeFloorRank);

            _copyDynamicTicks = System.Diagnostics.Stopwatch.GetTimestamp() - tailStartedAt;
            CctvChildTiming.Record("Radar.Publish.CopyAndDynamic", tailStartedAt);
            CommitMapPixels();
        }

        private static void DrawCameraDots(MapBounds bounds, bool isInterior, bool hasActiveFloor, int activeFloorRank)
        {
            if (_cameras == null) return;
            CCTVCamera active = MonitorFocus.GetActiveCamera();
            for (int i = 0; i < _cameras.Count; i++)
            {
                CCTVCamera camera = _cameras[i];
                bool isActive = ReferenceEquals(camera, active);
                if (!IsCameraMarkerShown(camera, isActive, bounds, isInterior, hasActiveFloor, activeFloorRank)) continue;
                RadarMarkerKind kind = isActive ? RadarMarkerKind.CameraActive : RadarMarkerKind.CameraIdle;
                Vector2Int p = WorldToPixel(camera.transform.position, bounds);
                if (!PlaceMarker(p, kind, out int x, out int y, out float radius)) continue;
                Vector3 forward = camera.transform.forward;
                if (isActive)
                    DrawCameraCone(camera, bounds, new Vector2Int(x, y));
                DrawStyledMarker(x, y, radius, kind, RadarMarkerStyle.GetColor(kind), forward.x, forward.z);
                if (isActive)
                {
                    int index = camera.CameraIndex >= 0 ? camera.CameraIndex : i;
                    if (!CameraShortLabels.TryGetValue(index, out string shortLabel))
                        CameraShortLabels[index] = shortLabel = "C" + (index + 1).ToString("00");
                    DrawMarkerLabel(x, y, radius, shortLabel, 3, RadarMarkerStyle.LabelText);
                }
            }
        }

        // The schematic's camera-marker gate (DrawCameraDots and DrawsCameraMarker).
        private static bool IsCameraMarkerShown(CCTVCamera camera, bool isActive, MapBounds bounds,
            bool isInterior, bool hasActiveFloor, int activeFloorRank)
        {
            if (camera == null) return false;
            // A dynamic feed (drone lens) has no camera marker: the drone already shows as an enemy.
            if (camera.IsDynamicFeed || (camera.OwningTile != null) != isInterior) return false;
            if (!isActive && !IsWorldInsideBounds(camera.transform.position, bounds, 4f)) return false;
            RadarMarkerKind kind = isActive ? RadarMarkerKind.CameraActive : RadarMarkerKind.CameraIdle;
            // A camera on another floor tab is hidden (glyph, cone and label), the active one included.
            return !hasActiveFloor ||
                RadarFloorTabs.Classify(kind, ResolveCameraFloorRank(camera), activeFloorRank) != RadarFloorClass.Hidden;
        }

        /// <summary>
        /// For <see cref="RadarNavigationProjection"/>: true when the schematic draws
        /// <paramref name="camera"/> as a camera marker on the selected floor tab. Cheap; no allocation.
        /// </summary>
        internal static bool DrawsCameraMarker(CCTVCamera camera)
        {
            if (camera == null || _cameras == null || !IsMapPublished) return false;
            bool listed = false;
            for (int i = 0; i < _cameras.Count && !listed; i++)
                listed = ReferenceEquals(_cameras[i], camera);
            if (!listed) return false;
            ResolveDynamicView(out bool isInterior, out bool hasActiveFloor, out int activeFloorRank);
            bool isActive = ReferenceEquals(camera, MonitorFocus.GetActiveCamera());
            return IsCameraMarkerShown(camera, isActive, _cachedBounds, isInterior, hasActiveFloor, activeFloorRank);
        }

        /// <summary>
        /// The schematic's marker projection (<see cref="WorldToPixel"/>, before layout
        /// displacement) in map-texture pixels with y up as displayed. False until the map is
        /// published.
        /// </summary>
        internal static bool TryProjectToMap(Vector3 world, out Vector2 pixels)
        {
            pixels = Vector2.zero;
            if (!IsMapPublished) return false;
            // The buffer row is already the displayed y-up coordinate: the texture's CPU data
            // stores row 0 at its bottom, and both RawImages show the map unflipped.
            Vector2Int pixel = WorldToPixel(world, _cachedBounds);
            pixels = new Vector2(pixel.x, pixel.y);
            return true;
        }

        // Matches ResolveMapTexture's gate, without its redraw.
        private static bool IsMapPublished =>
            _prewarmStage == PrewarmStage.Idle && _footprintsReady && _mapTexture != null;

        private static void CommitMapPixels()
        {
            long applyStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _mapTexture.Apply(updateMipmaps: false, makeNoLongerReadable: false);
            _applyTicks = System.Diagnostics.Stopwatch.GetTimestamp() - applyStartedAt;
            CctvChildTiming.Record("Radar.Publish.Apply", applyStartedAt);
            _dirty = false;
            _nextDynamicRefreshTime = Time.unscaledTime + DYNAMIC_REFRESH_INTERVAL;
        }

        private static void RebuildStaticMap(bool hasActiveFloor, int activeFloorRank, int activeFloorIndex)
        {
            BeginStaticRaster(hasActiveFloor, activeFloorRank, activeFloorIndex);
            StepStaticRaster(long.MaxValue);
        }

        // Interior static geometry stays independent of camera page/floor. Switching to
        // outdoor context changes the background bounds but keeps the same fixed compass/cadence.
        private static void ResolveStaticLayerFloor(bool isInterior,
            out bool hasActiveFloor, out int activeFloorRank, out int activeFloorIndex)
        {
            hasActiveFloor = false;
            activeFloorRank = 0;
            activeFloorIndex = isInterior ? int.MinValue : EXTERIOR_STATIC_LAYER_INDEX;
        }

        private static void BeginStaticRaster(bool hasActiveFloor, int activeFloorRank, int activeFloorIndex)
        {
            _rasterHasActiveFloor = hasActiveFloor;
            _rasterActiveFloorRank = activeFloorRank;
            _rasterActiveFloorIndex = activeFloorIndex;
            _fillGridTicks = 0L;
            _boundsTicks = 0L;
            _fillsTicks = 0L;
            _bridgesTicks = 0L;
            _outlinesTicks = 0L;
            _labelCopyTicks = 0L;
            EnterRasterStage(StaticRasterStage.Background);
        }

        /// <summary>Runs static-layer units while <paramref name="deadline"/> (a
        /// Stopwatch timestamp) has not passed. Returns true once the layer is complete.</summary>
        private static bool StepStaticRaster(long deadline)
        {
            while (_rasterStage != StaticRasterStage.Done)
            {
                long unitStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                if (unitStartedAt >= deadline) return false;

                StaticRasterStage stage = _rasterStage;
                if (stage == StaticRasterStage.Fills)
                {
                    long rowsStartedAt = CctvChildTiming.Start();
                    int rows = 0;
                    // Even a single large tile must yield between scanlines.
                    while (_rasterStage == StaticRasterStage.Fills &&
                        System.Diagnostics.Stopwatch.GetTimestamp() < deadline)
                    {
                        if (DrawFootprintFillRow()) rows++;
                    }
                    _fillsTicks += System.Diagnostics.Stopwatch.GetTimestamp() - unitStartedAt;
                    CctvChildTiming.Record("Radar.Prewarm.Static.FillTile.Rows", rowsStartedAt, rows);
                    continue;
                }

                PrewarmUnit unitKind = PrewarmUnit.StaticBackground + (int)stage;
                if (!UnitFits(unitKind, unitStartedAt, deadline)) return false;

                RunStaticRasterUnit(deadline);
                long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - unitStartedAt;
                NoteUnit(unitKind, elapsed);
                switch (stage)
                {
                    case StaticRasterStage.Background:
                    case StaticRasterStage.Grid: _fillGridTicks += elapsed; break;
                    case StaticRasterStage.Bounds: _boundsTicks += elapsed; break;
                    case StaticRasterStage.Bridges: _bridgesTicks += elapsed; break;
                    case StaticRasterStage.Outlines: _outlinesTicks += elapsed; break;
                    default: _labelCopyTicks += elapsed; break;
                }
                CctvChildTiming.Record(stage switch
                {
                    StaticRasterStage.Background => "Radar.Prewarm.Static.Background",
                    StaticRasterStage.Grid => "Radar.Prewarm.Static.Grid",
                    StaticRasterStage.Bounds => "Radar.Prewarm.Static.Bounds",
                    StaticRasterStage.Bridges => "Radar.Prewarm.Static.BridgeTile",
                    StaticRasterStage.Outlines => "Radar.Prewarm.Static.OutlineTile",
                    _ => "Radar.Prewarm.Static.LabelCopy",
                }, unitStartedAt, 1);
            }
            return true;
        }

        private static void RunStaticRasterUnit(long deadline)
        {
            switch (_rasterStage)
            {
                case StaticRasterStage.Background:
                {
                    int endRow = Mathf.Min(MAP_TEXTURE_HEIGHT, _rasterCursor + BACKGROUND_ROWS_PER_UNIT);
                    FillRows(COLOR_BG, _rasterCursor, endRow);
                    _rasterCursor = endRow;
                    if (endRow >= MAP_TEXTURE_HEIGHT) EnterRasterStage(StaticRasterStage.Grid);
                    return;
                }
                case StaticRasterStage.Grid:
                    DrawGrid();
                    EnterRasterStage(StaticRasterStage.Bounds);
                    return;
                case StaticRasterStage.Bounds:
                    _cachedBounds = _rasterActiveFloorIndex == EXTERIOR_STATIC_LAYER_INDEX
                        ? ComputeExteriorBounds() : ComputeMapBounds(_rasterHasActiveFloor, _rasterActiveFloorRank);
                    EnterRasterStage(StaticRasterStage.Fills);
                    return;
                case StaticRasterStage.Bridges:
                case StaticRasterStage.Outlines:
                    DrawFootprintUnit(deadline);
                    return;
                case StaticRasterStage.LabelCopy:
                {
                    // The 2048x864 copy runs in row batches; the label is idempotent.
                    if (_rasterCursor == 0)
                        DrawFloorLabel(_cachedBounds, _rasterHasActiveFloor, _rasterActiveFloorRank);
                    int endRow = Mathf.Min(MAP_TEXTURE_HEIGHT, _rasterCursor + LABEL_COPY_ROWS_PER_UNIT);
                    int start = _rasterCursor * MAP_TEXTURE_WIDTH;
                    NativeArray<Color32>.Copy(_pixels, start, _staticPixels, start, (endRow - _rasterCursor) * MAP_TEXTURE_WIDTH);
                    _rasterCursor = endRow;
                    if (endRow < MAP_TEXTURE_HEIGHT) return;
                    _cachedFloorIndex = _rasterActiveFloorIndex;
                    _staticDirty = false;
                    EnterRasterStage(StaticRasterStage.Done);
                    return;
                }
            }
        }

        // Bridges and outlines run one footprint per unit, after every fill completes. The
        // bridges unit keeps its own doorway/line cursor, so it can yield mid-tile and
        // the footprint only counts as drawn once its last doorway line is complete.
        private static void DrawFootprintUnit(long deadline)
        {
            if (_rasterActiveFloorIndex == EXTERIOR_STATIC_LAYER_INDEX)
            {
                EnterRasterStage(_rasterStage == StaticRasterStage.Bridges
                    ? StaticRasterStage.Outlines : StaticRasterStage.LabelCopy);
                return;
            }
            if (_rasterCursor < _tileFootprints.Count)
            {
                TileFootprint footprint = _tileFootprints[_rasterCursor];
                if (_rasterStage == StaticRasterStage.Bridges)
                {
                    if (!StepFootprintBridges(footprint, _cachedBounds, _rasterHasActiveFloor, _rasterActiveFloorRank, deadline))
                        return;
                    _bridgeDoorway = 0;
                    _bridgeLine = default;
                }
                else if (ShouldDrawFootprint(footprint, _cachedBounds, _rasterHasActiveFloor, _rasterActiveFloorRank))
                {
                    DrawFootprintOutline(footprint, _cachedBounds);
                }
                _rasterCursor++;
            }

            if (_rasterCursor < _tileFootprints.Count) return;
            if (_rasterStage == StaticRasterStage.Bridges) EnterRasterStage(StaticRasterStage.Outlines);
            else EnterRasterStage(StaticRasterStage.LabelCopy);
        }

        private static void EnterRasterStage(StaticRasterStage stage)
        {
            _rasterStage = stage;
            _rasterCursor = 0;
            _fillInProgress = false;
            _fillFirstTriangle = default;
            _fillSecondTriangle = default;
            _fillColor = default;
            _bridgeDoorway = 0;
            _bridgeLine = default;
        }

        private static Color32 ToPixelColor(RadarColor color) => new Color32(color.R, color.G, color.B, color.A);

        // A required marker (a teammate) that the layout cannot fit is drawn at its projected point
        // instead of being dropped, so crew glyphs and name pills never disappear in a crowd.
        private static bool PlaceMarker(Vector2Int point, RadarMarkerKind kind,
            out int x, out int y, out float radius, float radiusScale = 1f, bool required = false)
        {
            radius = RadarMarkerStyle.ResolveRadiusPixels(kind, MAP_TEXTURE_WIDTH, MAP_TEXTURE_HEIGHT, BlipScale)
                * radiusScale;
            bool placed = MarkerLayout.Place(point.x, point.y, radius, MAP_TEXTURE_WIDTH, MAP_TEXTURE_HEIGHT,
                out float px, out float py);
            if (!placed && required)
            {
                x = point.x;
                y = point.y;
                return true;
            }
            x = Mathf.RoundToInt(px);
            y = Mathf.RoundToInt(py);
            return placed;
        }

        private static void DrawStyledMarker(int x, int y, float radius, RadarMarkerKind kind)
        {
            DrawStyledMarker(x, y, radius, kind, RadarMarkerStyle.GetColor(kind));
        }

        private static void DrawStyledMarker(int x, int y, float radius, RadarMarkerKind kind,
            RadarColor color, float facingX = 0f, float facingY = 1f)
        {
            RadarContour[] contours = RadarMarkerStyle.GetContours(kind);
            Color32 ink = ToPixelColor(color);
            Color32 outline = ToPixelColor(RadarMarkerStyle.Outline);
            for (int i = 0; i < contours.Length; i++)
            {
                RadarContour contour = contours[i];
                if (contour.Mode == RadarContourMode.Fill)
                    DrawFilledContour(contour.Points, x, y, radius, ink, facingX, facingY,
                        RadarMarkerStyle.OutlinePixels);
                else
                {
                    DrawContourStroke(contour, x, y, radius, outline,
                        RadarMarkerStyle.StrokePixels + 2f * RadarMarkerStyle.OutlinePixels, facingX, facingY);
                    DrawContourStroke(contour, x, y, radius, ink, RadarMarkerStyle.StrokePixels, facingX, facingY);
                }
            }
        }

        // Stroke contours turn with the facing like fills do (the hollow idle-camera chevron).
        private static void DrawContourStroke(RadarContour contour, int cx, int cy, float radius,
            Color32 color, float width, float facingX = 0f, float facingY = 1f)
        {
            RadarPoint[] points = contour.Points;
            if (points.Length < 2) return;
            float facingLength = Mathf.Sqrt(facingX * facingX + facingY * facingY);
            if (facingLength < 0.001f) { facingX = 0f; facingY = 1f; }
            else { facingX /= facingLength; facingY /= facingLength; }
            float halfWidth = width * 0.5f;
            float coveredHalf = halfWidth + 0.5f, coveredSquared = coveredHalf * coveredHalf;
            float minX = float.MaxValue, maxX = float.MinValue;
            float minY = float.MaxValue, maxY = float.MinValue;
            for (int i = 0; i < points.Length; i++)
            {
                float px = cx + (points[i].X * facingY + points[i].Y * facingX) * radius;
                float py = cy - (points[i].Y * facingY - points[i].X * facingX) * radius;
                minX = Mathf.Min(minX, px);
                maxX = Mathf.Max(maxX, px);
                minY = Mathf.Min(minY, py);
                maxY = Mathf.Max(maxY, py);
            }
            int xMin = Mathf.Max(0, Mathf.CeilToInt(minX - coveredHalf));
            int xMax = Mathf.Min(MAP_TEXTURE_WIDTH - 1, Mathf.FloorToInt(maxX + coveredHalf));
            int yMin = Mathf.Max(0, Mathf.CeilToInt(minY - coveredHalf));
            int yMax = Mathf.Min(MAP_TEXTURE_HEIGHT - 1, Mathf.FloorToInt(maxY + coveredHalf));
            int segments = contour.Closed ? points.Length : points.Length - 1;
            for (int y = yMin; y <= yMax; y++)
                for (int x = xMin; x <= xMax; x++)
                {
                    float nearestSquared = float.MaxValue;
                    for (int i = 0; i < segments; i++)
                    {
                        RadarPoint a = points[i], b = points[(i + 1) % points.Length];
                        float ax = cx + (a.X * facingY + a.Y * facingX) * radius;
                        float ay = cy - (a.Y * facingY - a.X * facingX) * radius;
                        float dx = cx + (b.X * facingY + b.Y * facingX) * radius - ax;
                        float dy = cy - (b.Y * facingY - b.X * facingX) * radius - ay;
                        float lengthSquared = dx * dx + dy * dy;
                        float t = lengthSquared > 0f
                            ? Mathf.Clamp01(((x - ax) * dx + (y - ay) * dy) / lengthSquared) : 0f;
                        float px = x - ax - t * dx, py = y - ay - t * dy;
                        nearestSquared = Mathf.Min(nearestSquared, px * px + py * py);
                    }
                    if (nearestSquared < coveredSquared)
                        SetMarkerPixel(x, y, color, Mathf.Clamp01(coveredHalf - Mathf.Sqrt(nearestSquared)));
                }
        }

        private static void DrawFilledContour(RadarPoint[] points, int cx, int cy, float radius,
            Color32 color, float facingX = 0f, float facingY = 1f, float outlinePixels = 0f)
        {
            float length = Mathf.Sqrt(facingX * facingX + facingY * facingY);
            if (length < 0.001f) { facingX = 0f; facingY = 1f; }
            else { facingX /= length; facingY /= length; }
            int extent = Mathf.CeilToInt(radius * 1.65f + outlinePixels + 0.5f);
            int xMin = Mathf.Max(0, cx - extent), xMax = Mathf.Min(MAP_TEXTURE_WIDTH - 1, cx + extent);
            int yMin = Mathf.Max(0, cy - extent), yMax = Mathf.Min(MAP_TEXTURE_HEIGHT - 1, cy + extent);
            Color32 outline = ToPixelColor(RadarMarkerStyle.Outline);
            for (int y = yMin; y <= yMax; y++)
            {
                float py = (cy - y) / radius;
                for (int x = xMin; x <= xMax; x++)
                {
                    float px = (x - cx) / radius;
                    float u = px * facingY - py * facingX;
                    float v = px * facingX + py * facingY;
                    bool inside = false;
                    float nearestSquared = float.MaxValue;
                    for (int j = points.Length - 1, i = 0; i < points.Length; j = i++)
                    {
                        RadarPoint a = points[i], b = points[j];
                        if ((a.Y > v) != (b.Y > v) &&
                            u < (b.X - a.X) * (v - a.Y) / (b.Y - a.Y) + a.X)
                            inside = !inside;
                        if (outlinePixels <= 0f) continue;
                        float dx = (b.X - a.X) * radius, dy = (b.Y - a.Y) * radius;
                        float ax = a.X * radius, ay = a.Y * radius;
                        float segmentLengthSquared = dx * dx + dy * dy;
                        float t = segmentLengthSquared > 0f
                            ? Mathf.Clamp01(((u * radius - ax) * dx + (v * radius - ay) * dy) /
                                segmentLengthSquared) : 0f;
                        float ex = u * radius - ax - t * dx, ey = v * radius - ay - t * dy;
                        nearestSquared = Mathf.Min(nearestSquared, ex * ex + ey * ey);
                    }
                    if (outlinePixels <= 0f)
                    {
                        if (inside) SetMarkerPixel(x, y, color);
                        continue;
                    }
                    float distance = Mathf.Sqrt(nearestSquared);
                    if (inside && distance >= 0.5f)
                    {
                        SetMarkerPixel(x, y, color);
                        continue;
                    }
                    float signedDistance = inside ? distance : -distance;
                    float outerCoverage = Mathf.Clamp01(outlinePixels + 0.5f + signedDistance);
                    if (outerCoverage > 0f) SetMarkerPixel(x, y, outline, outerCoverage);
                    float inkCoverage = Mathf.Clamp01(0.5f + signedDistance);
                    if (inkCoverage > 0f) SetMarkerPixel(x, y, color, inkCoverage);
                }
            }
        }

        private static void DrawStyledRing(int cx, int cy, float radius, Color32 ink)
        {
            float inkHalf = RadarMarkerStyle.StrokePixels * 0.5f;
            float outlineHalf = inkHalf + RadarMarkerStyle.OutlinePixels;
            int extent = Mathf.CeilToInt(radius + outlineHalf + 0.5f);
            Color32 outline = ToPixelColor(RadarMarkerStyle.Outline);
            for (int y = Mathf.Max(0, cy - extent); y <= Mathf.Min(MAP_TEXTURE_HEIGHT - 1, cy + extent); y++)
                for (int x = Mathf.Max(0, cx - extent); x <= Mathf.Min(MAP_TEXTURE_WIDTH - 1, cx + extent); x++)
                {
                    float dx = x - cx, dy = y - cy;
                    float distance = Mathf.Abs(Mathf.Sqrt(dx * dx + dy * dy) - radius);
                    float outlineCoverage = Mathf.Clamp01(outlineHalf + 0.5f - distance);
                    if (outlineCoverage > 0f) SetMarkerPixel(x, y, outline, outlineCoverage);
                    float inkCoverage = Mathf.Clamp01(inkHalf + 0.5f - distance);
                    if (inkCoverage > 0f) SetMarkerPixel(x, y, ink, inkCoverage);
                }
        }

        private static void DrawFloorCue(int x, int y, float radius, bool above)
        {
            RadarPoint[] cue = RadarMarkerStyle.FloorChevron;
            float direction = above ? 1f : -1f;
            for (int pass = 0; pass < 2; pass++)
            {
                Color32 color = ToPixelColor(pass == 0 ? RadarMarkerStyle.Outline : RadarMarkerStyle.OtherFloor);
                float width = RadarMarkerStyle.StrokePixels +
                    (pass == 0 ? 2f * RadarMarkerStyle.OutlinePixels : 0f);
                for (int i = 1; i < cue.Length; i++)
                {
                    float x0 = x + cue[i - 1].X * radius, y0 = y - cue[i - 1].Y * radius * direction;
                    float x1 = x + cue[i].X * radius, y1 = y - cue[i].Y * radius * direction;
                    DrawMarkerSegment(x0, y0, x1, y1, color, width);
                }
            }
        }

        private static void DrawMarkerSegment(float x0, float y0, float x1, float y1,
            Color32 color, float width)
        {
            float coveredHalf = width * 0.5f + 0.5f;
            int xMin = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(x0, x1) - coveredHalf));
            int xMax = Mathf.Min(MAP_TEXTURE_WIDTH - 1, Mathf.FloorToInt(Mathf.Max(x0, x1) + coveredHalf));
            int yMin = Mathf.Max(0, Mathf.CeilToInt(Mathf.Min(y0, y1) - coveredHalf));
            int yMax = Mathf.Min(MAP_TEXTURE_HEIGHT - 1, Mathf.FloorToInt(Mathf.Max(y0, y1) + coveredHalf));
            float dx = x1 - x0, dy = y1 - y0, lengthSquared = dx * dx + dy * dy;
            for (int py = yMin; py <= yMax; py++)
                for (int px = xMin; px <= xMax; px++)
                {
                    float t = lengthSquared > 0f
                        ? Mathf.Clamp01(((px - x0) * dx + (py - y0) * dy) / lengthSquared) : 0f;
                    float ox = px - x0 - t * dx, oy = py - y0 - t * dy;
                    float distanceSquared = ox * ox + oy * oy;
                    if (distanceSquared < coveredHalf * coveredHalf)
                        SetMarkerPixel(px, py, color, Mathf.Clamp01(coveredHalf - Mathf.Sqrt(distanceSquared)));
                }
        }

        private static void DrawMarkerLabel(int x, int y, float radius, string text, int maxChars, RadarColor ink)
        {
            if (string.IsNullOrEmpty(text)) return;
            int count = Mathf.Min(maxChars, text.Length);
            int offset = Mathf.CeilToInt(RadarMarkerStyle.LabelOffsetPixels(radius));
            int width = count * 6 + Mathf.CeilToInt(RadarMarkerStyle.PillPaddingPixels) * 2;
            int left = x + offset;
            if (left + width > MAP_TEXTURE_WIDTH)
                left = x - offset - width;
            int top = Mathf.Clamp(y - 5, 2, MAP_TEXTURE_HEIGHT - 7);
            RadarColor pill = RadarMarkerStyle.LabelPill;
            for (int py = top - 2; py < top + 7; py++)
                for (int px = left; px < left + width; px++)
                {
                    if ((px == left || px == left + width - 1) && (py == top - 2 || py == top + 6))
                        continue;
                    BlendPixel(px, py, pill);
                }
            Color32 textColor = ToPixelColor(ink);
            for (int i = 0; i < count; i++)
                DrawTinyChar(left + 3 + i * 6, top, text[i], textColor);
        }

        private static void SetMarkerPixel(int x, int y, Color32 color, float coverage = 1f)
        {
            if (coverage >= 1f && color.a == 255) SetPixel(x, y, color);
            else
            {
                byte alpha = (byte)Mathf.RoundToInt(color.a * coverage);
                if (alpha != 0) BlendPixel(x, y, new Color32(color.r, color.g, color.b, alpha));
            }
        }

        private static void BlendPixel(int x, int y, RadarColor color) => BlendPixel(x, y, ToPixelColor(color));

        private static void BlendPixel(int x, int y, Color32 color)
        {
            if (x < 0 || x >= MAP_TEXTURE_WIDTH || y < 0 || y >= MAP_TEXTURE_HEIGHT) return;
            int index = y * MAP_TEXTURE_WIDTH + x;
            Color32 under = _pixels[index];
            int inverse = 255 - color.a;
            _pixels[index] = new Color32(
                (byte)((color.r * color.a + under.r * inverse) / 255),
                (byte)((color.g * color.a + under.g * inverse) / 255),
                (byte)((color.b * color.a + under.b * inverse) / 255), 255);
        }

        private static void DrawDynamicEntities(MapBounds bounds, bool isInterior,
            bool hasActiveFloor, int activeFloorRank)
        {
            StartOfRound sor = StartOfRound.Instance;
            PlayerControllerB highlighted = RadarMarkerStyle.HighlightedPlayerProvider?.Invoke();
            int markedPlayer = Y4NGZCompany.Facility.Security.SecurityMarkService.MarkedPlayerIndexNow;
            if (sor != null && sor.allPlayerScripts != null)
            {
                for (int i = 0; i < sor.allPlayerScripts.Length; i++)
                {
                    PlayerControllerB player = sor.allPlayerScripts[i];
                    if (player == null || !player.isPlayerControlled || player.isPlayerDead ||
                        player.isInsideFactory != isInterior)
                        continue;
                    Vector3 position = player.transform.position;
                    if (!IsWorldInsideBounds(position, bounds, 2f)) continue;
                    // Teammates are never hidden; off the selected tab they draw hollow.
                    bool onFloor = ResolveMarkerFloorClass(RadarMarkerKind.Player, position.y,
                        hasActiveFloor, activeFloorRank) == RadarFloorClass.Same;
                    RadarMarkerKind kind = onFloor ? RadarMarkerKind.Player : RadarMarkerKind.PlayerOtherFloor;
                    // A marked player's core is red and pulses; the yellow body keeps its size.
                    bool marked = (int)player.playerClientId == markedPlayer;
                    float markPulse = marked ? Y4NGZCompany.Facility.Security.SecurityMarkService.RadarPulse(Time.unscaledTime) : 1f;
                    PlaceMarker(WorldToPixel(position, bounds), kind, out int x, out int y, out float radius, required: true);
                    DrawStyledMarker(x, y, radius, kind);
                    if (RadarMarkerStyle.HasPlayerCore(!onFloor, marked))
                        DrawStyledMarker(x, y, RadarMarkerStyle.ResolvePlayerCoreRadius(radius, markPulse),
                            RadarMarkerKind.Player, RadarMarkerStyle.ResolvePlayerCoreColor(player.health, marked));
                    if (onFloor)
                    {
                        Vector3 forward = player.transform.forward;
                        DrawFilledContour(RadarMarkerStyle.FacingWedge, x, y, radius,
                            ToPixelColor(RadarMarkerStyle.Facing), forward.x, forward.z);
                    }
                    else
                    {
                        DrawFloorCue(x + Mathf.CeilToInt(radius * 1.7f), y, radius * 0.6f,
                            RadarFloorTabs.ResolveRankForWorldY(position.y) > activeFloorRank);
                    }
                    if (ReferenceEquals(player, highlighted))
                        DrawStyledRing(x, y, radius + 2f, ToPixelColor(RadarMarkerStyle.Highlight));
                    DrawMarkerLabel(x, y, onFloor ? radius * 1.55f : radius * 2f,
                        player.playerUsername, RadarMarkerStyle.LabelMaxChars, RadarMarkerStyle.LabelText);
                }
            }

            RoundManager round = RoundManager.Instance;
            if (round == null || round.SpawnedEnemies == null) return;
            float enemyPulse = RadarMarkerStyle.ResolveEnemyPulse(Time.unscaledTime);
            for (int i = 0; i < round.SpawnedEnemies.Count; i++)
            {
                EnemyAI enemy = round.SpawnedEnemies[i];
                if (enemy == null || enemy.isEnemyDead || enemy.isOutside == isInterior ||
                    (isInterior && enemy.isInsidePlayerShip)) continue;
                Vector3 position = enemy.transform.position;
                if (!IsMarkerOnShownFloor(RadarMarkerKind.Enemy, position.y, hasActiveFloor, activeFloorRank) ||
                    !IsWorldInsideBounds(position, bounds, 2f)) continue;
                RadarMarkerKind kind = RadarMarkerKind.Enemy;
                if (!PlaceMarker(WorldToPixel(position, bounds), kind, out int x, out int y,
                        out float radius, enemyPulse))
                    continue;
                DrawStyledMarker(x, y, radius, kind);
            }
        }

        private static void DrawContractObjectiveRoom(
            IReadOnlyList<ContractObjectiveProvider.MarkerSnapshot> markers,
            MapBounds bounds,
            bool isInterior,
            bool hasActiveFloor,
            int activeFloorRank)
        {
            if (markers == null || !isInterior) return;
            for (int i = 0; i < markers.Count; i++)
            {
                ContractObjectiveProvider.MarkerSnapshot marker = markers[i];
                if (marker.IsComplete ||
                    !IsMarkerOnShownFloor(RadarMarkerKind.Objective, marker.Position.y, hasActiveFloor, activeFloorRank) ||
                    !IsWorldInsideBounds(marker.Position, bounds, 2f)) continue;
                const RadarMarkerKind kind = RadarMarkerKind.Objective;
                if (!PlaceMarker(WorldToPixel(marker.Position, bounds), kind, out int x, out int y, out float radius))
                    continue;
                RadarColor color = RadarMarkerStyle.ResolveObjectiveColor(marker.ColorKind == 1);
                DrawStyledMarker(x, y, radius, kind, color);
                DrawMarkerLabel(x, y, radius, marker.Label, RadarMarkerStyle.LabelMaxChars,
                    RadarMarkerStyle.LabelText);
            }
        }

        private static void DrawCameraCone(CCTVCamera camera, MapBounds bounds, Vector2Int origin)
        {
            Vector3 fwd = camera.transform.forward;
            fwd.y = 0f;
            if (fwd.sqrMagnitude < 1e-6f) return;
            fwd.Normalize();

            Vector3 right = Vector3.Cross(Vector3.up, fwd).normalized;
            Vector3 basePos = camera.transform.position;
            Vector2Int center = WorldToPixel(basePos + fwd * 11f, bounds);
            Vector2Int left = WorldToPixel(basePos + fwd * 10f - right * 4.8f, bounds);
            Vector2Int rightPx = WorldToPixel(basePos + fwd * 10f + right * 4.8f, bounds);

            Color32 forwardColor = ToPixelColor(RadarMarkerStyle.Facing);
            DrawThickLine(origin.x, origin.y, center.x, center.y, forwardColor, radius: 2);
            DrawThickLine(origin.x, origin.y, left.x, left.y, forwardColor, radius: 1);
            DrawThickLine(origin.x, origin.y, rightPx.x, rightPx.y, forwardColor, radius: 1);
            DrawThickLine(left.x, left.y, rightPx.x, rightPx.y, COLOR_BRIDGE, radius: 1);
        }

        private static unsafe void FillRows(Color32 color, int startRow, int endRow)
        {
            int pixelCount = (endRow - startRow) * MAP_TEXTURE_WIDTH;
            if (pixelCount <= 0) return;
            var first = (Color32*)Unity.Collections.LowLevel.Unsafe.NativeArrayUnsafeUtility.GetUnsafePtr(_pixels) + startRow * MAP_TEXTURE_WIDTH;
            Unity.Collections.LowLevel.Unsafe.UnsafeUtility.MemCpyReplicate(first, &color, sizeof(Color32), pixelCount);
        }

        private static void DrawGrid()
        {
            for (int x = 0; x < MAP_TEXTURE_WIDTH; x += GRID_SPACING_PX)
            {
                DrawLine(x, 0, x, MAP_TEXTURE_HEIGHT - 1, COLOR_GRID);
            }
            for (int y = 0; y < MAP_TEXTURE_HEIGHT; y += GRID_SPACING_PX)
            {
                DrawLine(0, y, MAP_TEXTURE_WIDTH - 1, y, COLOR_GRID);
            }
        }

        private static bool DrawFootprintFillRow()
        {
            if (_rasterActiveFloorIndex == EXTERIOR_STATIC_LAYER_INDEX)
            {
                EnterRasterStage(StaticRasterStage.Bridges);
                return false;
            }
            if (_rasterCursor >= _tileFootprints.Count)
            {
                EnterRasterStage(StaticRasterStage.Bridges);
                return false;
            }

            if (!_fillInProgress)
            {
                TileFootprint footprint = _tileFootprints[_rasterCursor];
                if (footprint.Corners == null || footprint.Corners.Length != 4 ||
                    !ShouldDrawFootprint(footprint, _cachedBounds, _rasterHasActiveFloor, _rasterActiveFloorRank))
                {
                    _rasterCursor++;
                    return false;
                }

                Vector2Int a = WorldToPixel(footprint.Corners[0], _cachedBounds);
                Vector2Int b = WorldToPixel(footprint.Corners[1], _cachedBounds);
                Vector2Int c = WorldToPixel(footprint.Corners[2], _cachedBounds);
                Vector2Int d = WorldToPixel(footprint.Corners[3], _cachedBounds);
                _fillFirstTriangle = new TriangleRowCursor(a, b, c);
                _fillSecondTriangle = new TriangleRowCursor(a, c, d);
                _fillColor = footprint.Primary ? COLOR_TILE_FILL_PRIMARY : COLOR_TILE_FILL;
                _fillInProgress = true;
            }

            bool drewRow = false;
            if (_fillFirstTriangle.HasRows)
            {
                _fillFirstTriangle.DrawRow(_fillColor);
                drewRow = true;
            }
            else if (_fillSecondTriangle.HasRows)
            {
                _fillSecondTriangle.DrawRow(_fillColor);
                drewRow = true;
            }

            if (!_fillFirstTriangle.HasRows && !_fillSecondTriangle.HasRows)
            {
                _fillInProgress = false;
                _rasterCursor++;
                if (_rasterCursor >= _tileFootprints.Count)
                    EnterRasterStage(StaticRasterStage.Bridges);
            }
            return drewRow;
        }

        private static void DrawFootprintOutline(TileFootprint footprint, MapBounds bounds)
        {
            if (footprint.Corners == null || footprint.Corners.Length != 4) return;
            Color32 tileColor = footprint.Primary ? COLOR_TILE : COLOR_TILE_SECONDARY;

            Vector2Int a = WorldToPixel(footprint.Corners[0], bounds);
            Vector2Int b = WorldToPixel(footprint.Corners[1], bounds);
            Vector2Int c = WorldToPixel(footprint.Corners[2], bounds);
            Vector2Int d = WorldToPixel(footprint.Corners[3], bounds);

            DoorwayPixel[] doorPx = null;
            if (footprint.Doorways != null && footprint.Doorways.Length > 0)
            {
                doorPx = new DoorwayPixel[footprint.Doorways.Length];
                for (int i = 0; i < footprint.Doorways.Length; i++)
                    doorPx[i] = new DoorwayPixel(WorldToPixel(footprint.Doorways[i].Position, bounds), footprint.Doorways[i]);
            }

            DrawWallEdge(a, b, doorPx, tileColor);
            DrawWallEdge(b, c, doorPx, tileColor);
            DrawWallEdge(c, d, doorPx, tileColor);
            DrawWallEdge(d, a, doorPx, tileColor);
        }

        /// <summary>
        /// One footprint's bridge lines, resumable per doorway and per line pixel. Returns true once
        /// every doorway line is complete; false when <paramref name="deadline"/> stopped it, with
        /// <see cref="_bridgeDoorway"/> / <see cref="_bridgeLine"/> holding the exact resume point.
        /// </summary>
        private static bool StepFootprintBridges(TileFootprint footprint, MapBounds bounds, bool hasActiveFloor, int activeFloorRank, long deadline)
        {
            // The footprint-level filters only run on entry; a resume already passed them.
            if (_bridgeDoorway == 0 && !_bridgeLine.Active)
            {
                if (!IsFootprintOnActiveFloor(footprint, hasActiveFloor, activeFloorRank)) return true;
                if (!FootprintIntersectsBounds(footprint, bounds, 2f)) return true;
            }
            if (footprint.Doorways == null) return true;

            bool progressed = false;
            while (true)
            {
                if (_bridgeLine.Active)
                {
                    long pixelsStartedAt = CctvChildTiming.Start();
                    bool lineDone = _bridgeLine.Step(COLOR_BRIDGE, deadline, out int pixels);
                    CctvChildTiming.Record("Radar.Prewarm.Static.BridgePixels", pixelsStartedAt, pixels);
                    progressed = true;
                    if (!lineDone) return false;
                    _bridgeDoorway++;
                    continue;
                }

                if (_bridgeDoorway >= footprint.Doorways.Length) return true;
                if (progressed && System.Diagnostics.Stopwatch.GetTimestamp() >= deadline) return false;

                long doorwayStartedAt = CctvChildTiming.Start();
                DoorwayMarker marker = footprint.Doorways[_bridgeDoorway];
                if (marker.ConnectedTile == null ||
                    !IsTileOnActiveFloor(marker.ConnectedTile, hasActiveFloor, activeFloorRank) ||
                    !ShouldDrawConnectionFrom(footprint.Tile, marker.ConnectedTile) ||
                    !SegmentIntersectsBounds(marker.Position, marker.ConnectedPosition, bounds, 2f))
                {
                    _bridgeDoorway++;
                    continue;
                }

                Vector2Int from = WorldToPixel(marker.Position, bounds);
                Vector2Int to = WorldToPixel(marker.ConnectedPosition, bounds);
                _bridgeLine.Begin(from.x, from.y, to.x, to.y, radius: 1);
                CctvChildTiming.Record("Radar.Prewarm.Static.BridgeDoorway", doorwayStartedAt, 1);
            }
        }

        // Draws a wall segment between two corner pixels, 2px thick,
        // with a gap at each doorway that projects close to the edge.
        private static void DrawWallEdge(Vector2Int from, Vector2Int to, DoorwayPixel[] doorPx, Color32 color)
        {
            const int GAP_HALF = 5;
            const float PERP_SNAP = 12f;

            float dx = to.x - from.x;
            float dy = to.y - from.y;
            float len = Mathf.Sqrt(dx * dx + dy * dy);
            if (len < 0.5f) return;
            if (len < 9f && (doorPx == null || doorPx.Length == 0)) return;

            float ux = dx / len;
            float uy = dy / len;
            // Perpendicular offset for a readable CRT-width wall stroke.
            int ox = Mathf.RoundToInt(-uy);
            int oy = Mathf.RoundToInt(ux);

            // Project each doorway onto this edge; collect only the ones that lie on it.
            int gapCount = 0;
            float[] gapMids = null;
            if (doorPx != null && doorPx.Length > 0)
            {
                gapMids = new float[doorPx.Length];
                for (int i = 0; i < doorPx.Length; i++)
                {
                    float tdx = doorPx[i].Pixel.x - from.x;
                    float tdy = doorPx[i].Pixel.y - from.y;
                    float along = tdx * ux + tdy * uy;
                    if (along < -GAP_HALF || along > len + GAP_HALF) continue;
                    float perp = Mathf.Abs(tdx * (-uy) + tdy * ux);
                    if (perp > PERP_SNAP) continue;
                    gapMids[gapCount] = along;
                    gapCount++;
                }
            }

            int steps = Mathf.CeilToInt(len);
            for (int s = 0; s <= steps; s++)
            {
                float t = s;
                bool skip = false;
                for (int g = 0; g < gapCount; g++)
                {
                    if (t >= gapMids[g] - GAP_HALF && t <= gapMids[g] + GAP_HALF) { skip = true; break; }
                }
                if (skip) continue;

                int wx = Mathf.RoundToInt(from.x + t * ux);
                int wy = Mathf.RoundToInt(from.y + t * uy);
                SetPixel(wx, wy, color);
                SetPixel(wx + ox, wy + oy, color);
                SetPixel(wx - ox, wy - oy, color);
            }

            // Door gaps remain in the wall outlines, but per-door yellow glyphs
            // are intentionally suppressed to keep radar generation lighter and
            // reduce visual clutter in CCTV focus.
        }

        private static DoorwayMarker[] CollectDoorwayMarkers(Tile tile)
        {
            if (tile?.UsedDoorways == null || tile.UsedDoorways.Count == 0)
                return System.Array.Empty<DoorwayMarker>();
            var list = new List<DoorwayMarker>(tile.UsedDoorways.Count);
            foreach (Doorway dw in tile.UsedDoorways)
            {
                if (dw == null) continue;
                Doorway connected = dw.ConnectedDoorway;
                Tile connectedTile = connected != null ? connected.Tile : null;
                Vector3 connectedPosition = connected != null ? connected.transform.position : dw.transform.position;
                list.Add(new DoorwayMarker(
                    dw.transform.position,
                    connectedTile,
                    connectedPosition));
            }
            return list.ToArray();
        }

        // The floor both radars follow: the highlighted player's when the view follows one, else
        // the active camera's. Reports it to RadarFloorTabs, which applies any operator override,
        // and returns the selected tab. hasActiveFloor is false without a published floor set.
        // VanillaRadarFeed resolves its view here too, so both renderers share one selection.
        internal static void ResolveDynamicView(out bool isInterior, out bool hasActiveFloor, out int floorRank)
        {
            CCTVCamera active = MonitorFocus.GetActiveCamera();
            PlayerControllerB highlighted = RadarMarkerStyle.HighlightedPlayerProvider?.Invoke();
            RadarViewContext context = RadarMarkerStyle.ResolveViewContext(
                active == null || active.IsInteriorFeed,
                active != null ? active.transform.position.y : 0f, highlighted);
            isInterior = context.IsInterior;
            bool hasSource = isInterior && (highlighted != null || active != null);
            int followRank = !hasSource ? 0
                : highlighted != null ? RadarFloorTabs.ResolveRankForWorldY(context.FloorY) : ResolveCameraFloorRank(active);
            RadarFloorTabs.Follow(hasSource, followRank, active != null ? active.GetInstanceID() : 0);
            hasActiveFloor = RadarFloorTabs.IsFiltering;
            floorRank = RadarFloorTabs.SelectedRank;
        }

        /// <summary>A camera's floor rank: its owning tile's band, else the band nearest its height.</summary>
        internal static int ResolveCameraFloorRank(CCTVCamera camera)
        {
            if (camera == null) return 0;
            Tile tile = camera.OwningTile;
            int tileRank = 0;
            bool hasTileRank = tile != null && TileFloorRanks.TryGetValue(tile, out tileRank);
            return RadarFloorTabs.ResolveCameraRank(hasTileRank, tileRank, camera.transform.position.y);
        }

        private static bool IsWorldOnActiveFloor(float worldY, bool hasActiveFloor, int activeFloorRank)
        {
            return !hasActiveFloor || RadarFloorTabs.ResolveRankForWorldY(worldY) == activeFloorRank;
        }

        // The shared floor rule for a marker at a world height: hidden, other floor (teammates
        // only) or shown. Nothing is filtered without a published floor set.
        private static RadarFloorClass ResolveMarkerFloorClass(RadarMarkerKind kind, float worldY,
            bool hasActiveFloor, int activeFloorRank)
        {
            return hasActiveFloor
                ? RadarFloorTabs.Classify(kind, RadarFloorTabs.ResolveRankForWorldY(worldY), activeFloorRank)
                : RadarFloorClass.Same;
        }

        private static bool IsMarkerOnShownFloor(RadarMarkerKind kind, float worldY, bool hasActiveFloor, int activeFloorRank)
        {
            return ResolveMarkerFloorClass(kind, worldY, hasActiveFloor, activeFloorRank) != RadarFloorClass.Hidden;
        }

        private static bool IsFootprintOnActiveFloor(TileFootprint footprint, bool hasActiveFloor, int activeFloorRank)
        {
            return !hasActiveFloor || footprint.FloorIndex == activeFloorRank;
        }

        private static bool IsTileOnActiveFloor(Tile tile, bool hasActiveFloor, int activeFloorRank)
        {
            if (tile == null) return false;
            for (int i = 0; i < _tileFootprints.Count; i++)
            {
                TileFootprint footprint = _tileFootprints[i];
                if (!ReferenceEquals(footprint.Tile, tile)) continue;
                return IsFootprintOnActiveFloor(footprint, hasActiveFloor, activeFloorRank);
            }
            return false;
        }

        private static bool ShouldDrawConnectionFrom(Tile a, Tile b)
        {
            if (a == null || b == null) return false;
            return true;
        }

        private static int FindNearestFloorBandIndex(float worldY, List<FloorBand> bands)
        {
            if (bands.Count == 0) return -1;
            int best = 0;
            float bestDiff = Mathf.Abs(worldY - bands[0].CenterY);
            for (int i = 1; i < bands.Count; i++)
            {
                float diff = Mathf.Abs(worldY - bands[i].CenterY);
                if (diff >= bestDiff) continue;
                best = i;
                bestDiff = diff;
            }
            return best;
        }

        private static void CollapseIntermediateFloorNoiseBands(List<FloorBand> bands)
        {
            if (bands.Count < 3) return;
            float strongestArea = 0f;
            for (int i = 0; i < bands.Count; i++)
                strongestArea = Mathf.Max(strongestArea, bands[i].Weight);
            if (strongestArea <= 0f) return;

            for (int i = 1; i < bands.Count - 1; i++)
            {
                FloorBand band = bands[i];
                if (band.TileCount > INTERMEDIATE_FLOOR_NOISE_MAX_TILES) continue;
                if (band.Weight > strongestArea * INTERMEDIATE_FLOOR_NOISE_MAX_AREA_RATIO) continue;
                FloorBand lower = bands[i - 1];
                FloorBand upper = bands[i + 1];
                float lowerGap = Mathf.Abs(band.CenterY - lower.CenterY);
                float upperGap = Mathf.Abs(upper.CenterY - band.CenterY);
                int target = lowerGap <= upperGap ? i - 1 : i + 1;
                bands[target].Add(band.CenterY, band.Weight, band.TileCount);
                bands.RemoveAt(i);
                i--;
            }
        }

        private static void DrawSupportFixtures(
            MapBounds bounds,
            bool isInterior,
            bool hasActiveFloor,
            int activeFloorRank,
            bool useCachedMarkers = false)
        {
            if (!isInterior) return;
            IReadOnlyList<FacilityRadarMarkerProvider.MarkerSnapshot> markers = useCachedMarkers
                ? FacilityRadarMarkerProvider.CachedMarkers : FacilityRadarMarkerProvider.GetMarkers();
            for (int i = 0; i < markers.Count; i++)
            {
                FacilityRadarMarkerProvider.MarkerSnapshot marker = markers[i];
                if (marker.Target == null) continue;
                RadarMarkerKind kind = marker.Kind == FacilityRadarMarkerProvider.MarkerKind.Mainframe
                    ? RadarMarkerKind.Mainframe
                    : marker.Kind == FacilityRadarMarkerProvider.MarkerKind.DroneBay
                        ? RadarMarkerKind.DroneBay : RadarMarkerKind.Stash;
                if (!IsMarkerOnShownFloor(kind, marker.Position.y, hasActiveFloor, activeFloorRank) ||
                    !IsWorldInsideBounds(marker.Position, bounds, 2f)) continue;
                if (!PlaceMarker(WorldToPixel(marker.Position, bounds), kind, out int x, out int y, out float radius))
                    continue;
                DrawStyledMarker(x, y, radius, kind);
                DrawMarkerLabel(x, y, radius,
                    kind == RadarMarkerKind.Mainframe ? "MF" : kind == RadarMarkerKind.DroneBay ? "BAY" : "ST",
                    2, RadarMarkerStyle.LabelText);
            }
        }

        private static List<Vector3> CollectSupportFixturePositions()
        {
            var positions = new List<Vector3>(8);
            IReadOnlyList<FacilityRadarMarkerProvider.MarkerSnapshot> markers = FacilityRadarMarkerProvider.GetMarkers();
            for (int i = 0; i < markers.Count; i++)
            {
                if (markers[i].Target != null)
                    positions.Add(markers[i].Position);
            }
            return positions;
        }

        private static void DrawEntranceAndShipMarkers(MapBounds bounds, bool isInterior,
            bool hasActiveFloor, int activeFloorRank)
        {
            if (!CctvTargetRegistry.IsSeeded) CctvTargetRegistry.SeedExisting();
            if (!isInterior)
            {
                StartOfRound sor = StartOfRound.Instance;
                if (sor != null && sor.elevatorTransform != null)
                {
                    Vector3 ship = sor.elevatorTransform.position;
                    const RadarMarkerKind kind = RadarMarkerKind.Ship;
                    if (PlaceMarker(WorldToPixel(ship, bounds), kind, out int x, out int y, out float radius))
                        DrawStyledMarker(x, y, radius, kind);
                }
                return;
            }

            CctvTargetRegistry.Entrances.Prune();
            for (int i = 0; i < CctvTargetRegistry.Entrances.Count; i++)
            {
                EntranceTeleport entrance = CctvTargetRegistry.Entrances[i];
                if (entrance == null || !entrance.gameObject.activeInHierarchy || entrance.isEntranceToBuilding) continue;
                Vector3 position = entrance.entrancePoint != null
                    ? entrance.entrancePoint.position : entrance.transform.position;
                RadarMarkerKind kind = entrance.entranceId == 0
                    ? RadarMarkerKind.MainEntrance : RadarMarkerKind.FireExit;
                if (!IsMarkerOnShownFloor(kind, position.y, hasActiveFloor, activeFloorRank) ||
                    !IsWorldInsideBounds(position, bounds, 2f)) continue;
                if (!PlaceMarker(WorldToPixel(position, bounds), kind, out int x, out int y, out float radius))
                    continue;
                DrawStyledMarker(x, y, radius, kind);
                DrawMarkerLabel(x, y, radius, kind == RadarMarkerKind.MainEntrance ? "IN" : "FE",
                    2, RadarMarkerStyle.LabelText);
            }
        }

        private static void DrawLooseScrap(MapBounds bounds, bool isInterior,
            bool hasActiveFloor, int activeFloorRank)
        {
            if (Y4NGZCompany.Bootstrap.SurveillanceBootstrap.Config?.ShowRadarItemBlips?.Value == false) return;
            if (!CctvTargetRegistry.IsSeeded) CctvTargetRegistry.SeedExisting();
            CctvTargetRegistry.Items.Prune();
            for (int i = 0; i < CctvTargetRegistry.Items.Count; i++)
            {
                GrabbableObject item = CctvTargetRegistry.Items[i];
                if (item == null || !item.gameObject.activeInHierarchy || item.itemProperties == null ||
                    !item.itemProperties.isScrap || item.isInFactory != isInterior ||
                    item.isInShipRoom || item.isInElevator ||
                    item.isHeld || item.isPocketed || item.isHeldByEnemy || RadarIconHidden(item)) continue;
                Vector3 position = item.transform.position;
                const RadarMarkerKind kind = RadarMarkerKind.Scrap;
                if (!IsMarkerOnShownFloor(kind, position.y, hasActiveFloor, activeFloorRank) ||
                    !IsWorldInsideBounds(position, bounds, 2f)) continue;
                if (!PlaceMarker(WorldToPixel(position, bounds), kind, out int x, out int y, out float radius))
                    continue;
                DrawStyledMarker(x, y, radius, kind);
            }
        }

        // The CCTV loose-scrap dot follows the vanilla radar icon's visibility: an item whose icon another
        // mod has deactivated gets no dot. An item with no icon - not scrap, or the icon destroyed - keeps its dot.
        internal static bool RadarIconHidden(GrabbableObject item)
        {
            Transform icon = item.radarIcon;
            return icon != null && !icon.gameObject.activeSelf;
        }

        private static Vector3 ResolveExteriorFocus()
        {
            PlayerControllerB highlighted = RadarMarkerStyle.HighlightedPlayerProvider?.Invoke();
            CCTVCamera active = MonitorFocus.GetActiveCamera();
            return highlighted != null && !highlighted.isInsideFactory
                ? highlighted.transform.position
                : active != null ? active.transform.position : Vector3.zero;
        }

        private static MapBounds ComputeExteriorBounds()
        {
            Vector3 focus = ResolveExteriorFocus();
            StartOfRound sor = StartOfRound.Instance;
            Vector3 ship = sor != null && sor.elevatorTransform != null
                ? sor.elevatorTransform.position : focus;
            MapBounds padded = ComputePaddedBounds(
                Mathf.Min(focus.x, ship.x), Mathf.Max(focus.x, ship.x),
                Mathf.Min(focus.z, ship.z), Mathf.Max(focus.z, ship.z));
            float centerX = (padded.MinX + padded.MaxX) * 0.5f;
            float centerZ = (padded.MinZ + padded.MaxZ) * 0.5f;
            float halfWidth = (padded.MaxX - padded.MinX) * 0.5f;
            float halfHeight = (padded.MaxZ - padded.MinZ) * 0.5f;
            // Preserve the padded aspect while ensuring the resulting bounds contain
            // the focus beyond the reuse check's inset, even on wide exterior spans.
            float scale = Mathf.Max(1f,
                Mathf.Max((Mathf.Abs(focus.x - centerX) + 2f * MAP_PADDING_M) / halfWidth,
                    (Mathf.Abs(focus.z - centerZ) + 2f * MAP_PADDING_M) / halfHeight));
            return scale == 1f ? padded : new MapBounds(
                centerX - halfWidth * scale, centerX + halfWidth * scale,
                centerZ - halfHeight * scale, centerZ + halfHeight * scale);
        }

        private static MapBounds ComputeMapBounds(bool hasActiveFloor, int activeFloorRank)
        {
            List<Vector3> points = CollectInteriorPageRegionBoundsPoints();
            bool usingInteriorFootprint = points.Count > 0;
            // The marker snapshots only frame a map with no interior points, so they are
            // read (a refresh once a throttle lapses or a fixture registers) only then; the dynamic
            // pass reads them for drawing either way.
            IReadOnlyList<ContractObjectiveProvider.MarkerSnapshot> contractMarkers = null;
            List<Vector3> supportPositions = null;
            if (!usingInteriorFootprint)
            {
                contractMarkers = ContractObjectiveProvider.GetMarkers();
                supportPositions = CollectSupportFixturePositions();
                if (!HasVisibleMarkers(contractMarkers, hasActiveFloor, activeFloorRank) && !HasVisiblePositions(supportPositions, hasActiveFloor, activeFloorRank))
                {
                    return new MapBounds(-MIN_MAP_SPAN_M, MIN_MAP_SPAN_M, -MIN_MAP_SPAN_M, MIN_MAP_SPAN_M);
                }
            }

            Vector3 first = ResolveFirstBoundsPoint(points, contractMarkers, supportPositions, hasActiveFloor, activeFloorRank);
            float minX = first.x;
            float maxX = first.x;
            float minZ = first.z;
            float maxZ = first.z;
            for (int i = 0; i < points.Count; i++)
            {
                Vector3 p = points[i];
                if (p.x < minX) minX = p.x;
                if (p.x > maxX) maxX = p.x;
                if (p.z < minZ) minZ = p.z;
                if (p.z > maxZ) maxZ = p.z;
            }
            if (!usingInteriorFootprint && contractMarkers != null)
            {
                for (int i = 0; i < contractMarkers.Count; i++)
                {
                    Vector3 p = contractMarkers[i].Position;
                    if (!IsWorldOnActiveFloor(p.y, hasActiveFloor, activeFloorRank)) continue;
                    if (p.x < minX) minX = p.x;
                    if (p.x > maxX) maxX = p.x;
                    if (p.z < minZ) minZ = p.z;
                    if (p.z > maxZ) maxZ = p.z;
                }
            }
            if (!usingInteriorFootprint && supportPositions != null)
            {
                for (int i = 0; i < supportPositions.Count; i++)
                {
                    Vector3 p = supportPositions[i];
                    if (!IsWorldOnActiveFloor(p.y, hasActiveFloor, activeFloorRank)) continue;
                    if (p.x < minX) minX = p.x;
                    if (p.x > maxX) maxX = p.x;
                    if (p.z < minZ) minZ = p.z;
                    if (p.z > maxZ) maxZ = p.z;
                }
            }
            return ComputePaddedBounds(minX, maxX, minZ, maxZ);
        }

        private static MapBounds ComputePaddedBounds(float minX, float maxX, float minZ, float maxZ)
        {
            float width = Mathf.Max(maxX - minX, MIN_MAP_SPAN_M);
            float height = Mathf.Max(maxZ - minZ, MIN_MAP_SPAN_M);
            float centerX = (minX + maxX) * 0.5f;
            float centerZ = (minZ + maxZ) * 0.5f;
            float aspect = MAP_TEXTURE_WIDTH / (float)MAP_TEXTURE_HEIGHT;
            if (width / height > aspect)
            {
                height = width / aspect;
            }
            else
            {
                width = height * aspect;
            }

            float padding = Mathf.Max(MAP_PADDING_M, Mathf.Max(width, height) * MAP_PADDING_RATIO);
            width += padding * 2f;
            height += padding * 2f;
            width *= RADAR_VIEW_FILL_HEADROOM;
            height *= RADAR_VIEW_FILL_HEADROOM;
            return new MapBounds(
                centerX - width * 0.5f,
                centerX + width * 0.5f,
                centerZ - height * 0.5f,
                centerZ + height * 0.5f);
        }

        private static List<Vector3> CollectInteriorBoundsPoints(bool hasActiveFloor, int activeFloorRank)
        {
            var points = new List<Vector3>(_mapPoints.Count);
            for (int i = 0; i < _tileFootprints.Count; i++)
            {
                TileFootprint footprint = _tileFootprints[i];
                if (!IsFootprintOnActiveFloor(footprint, hasActiveFloor, activeFloorRank)) continue;
                if (footprint.Corners == null) continue;
                for (int c = 0; c < footprint.Corners.Length; c++)
                    points.Add(footprint.Corners[c]);
            }

            if (points.Count == 0 && _mapPoints.Count > 0)
            {
                for (int i = 0; i < _mapPoints.Count; i++)
                    points.Add(_mapPoints[i]);
            }

            if (_cameras != null)
            {
                for (int i = 0; i < _cameras.Count; i++)
                {
                    CCTVCamera camera = _cameras[i];
                    if (camera == null) continue;
                    if (hasActiveFloor && ResolveCameraFloorRank(camera) != activeFloorRank) continue;
                    points.Add(camera.transform.position);
                }
            }

            return points;
        }

        private static List<Vector3> CollectInteriorPageRegionBoundsPoints()
        {
            var anchors = new List<CCTVCamera>(4);
            for (int slot = 0; slot < 4; slot++)
            {
                CCTVCamera camera = QuadCameraAssignment.GetBoundCamera(slot);
                if (camera == null) continue;
                anchors.Add(camera);
            }

            if (anchors.Count == 0)
                return CollectInteriorBoundsPoints(false, 0);

            float radiusSq = PAGE_REGION_RADIUS_M * PAGE_REGION_RADIUS_M;
            var points = new List<Vector3>(128);
            for (int i = 0; i < anchors.Count; i++)
                points.Add(anchors[i].transform.position);

            for (int i = 0; i < _tileFootprints.Count; i++)
            {
                TileFootprint footprint = _tileFootprints[i];
                if (footprint.Corners == null) continue;
                if (!IsFootprintNearAnyAnchor(footprint, anchors, radiusSq)) continue;
                for (int c = 0; c < footprint.Corners.Length; c++)
                    points.Add(footprint.Corners[c]);
            }

            if (points.Count < anchors.Count + 4)
                return CollectInteriorBoundsPoints(false, 0);

            return points;
        }

        private static bool IsFootprintNearAnyAnchor(TileFootprint footprint, List<CCTVCamera> anchors, float radiusSq)
        {
            if (anchors == null || footprint.Corners == null)
                return false;

            for (int i = 0; i < anchors.Count; i++)
            {
                CCTVCamera camera = anchors[i];
                if (camera == null) continue;
                if (ResolveCameraFloorRank(camera) != footprint.FloorIndex) continue;

                Vector3 delta = footprint.Center - camera.transform.position;
                if (delta.x * delta.x + delta.z * delta.z <= radiusSq)
                    return true;
            }

            return false;
        }

        private static bool ShouldDrawFootprint(TileFootprint footprint, MapBounds bounds, bool hasActiveFloor, int activeFloorRank)
        {
            return IsFootprintOnActiveFloor(footprint, hasActiveFloor, activeFloorRank)
                   && FootprintIntersectsBounds(footprint, bounds, 2f);
        }

        private static bool FootprintIntersectsBounds(TileFootprint footprint, MapBounds bounds, float margin)
        {
            if (footprint.Corners == null || footprint.Corners.Length == 0)
                return false;

            float minX = footprint.Corners[0].x;
            float maxX = footprint.Corners[0].x;
            float minZ = footprint.Corners[0].z;
            float maxZ = footprint.Corners[0].z;
            for (int i = 1; i < footprint.Corners.Length; i++)
            {
                Vector3 p = footprint.Corners[i];
                if (p.x < minX) minX = p.x;
                if (p.x > maxX) maxX = p.x;
                if (p.z < minZ) minZ = p.z;
                if (p.z > maxZ) maxZ = p.z;
            }

            return maxX >= bounds.MinX - margin
                   && minX <= bounds.MaxX + margin
                   && maxZ >= bounds.MinZ - margin
                   && minZ <= bounds.MaxZ + margin;
        }

        private static bool SegmentIntersectsBounds(Vector3 a, Vector3 b, MapBounds bounds, float margin)
        {
            float minX = Mathf.Min(a.x, b.x);
            float maxX = Mathf.Max(a.x, b.x);
            float minZ = Mathf.Min(a.z, b.z);
            float maxZ = Mathf.Max(a.z, b.z);
            return maxX >= bounds.MinX - margin
                   && minX <= bounds.MaxX + margin
                   && maxZ >= bounds.MinZ - margin
                   && minZ <= bounds.MaxZ + margin;
        }

        private static bool IsWorldInsideBounds(Vector3 world, MapBounds bounds, float margin)
        {
            return world.x >= bounds.MinX - margin
                   && world.x <= bounds.MaxX + margin
                   && world.z >= bounds.MinZ - margin
                   && world.z <= bounds.MaxZ + margin;
        }

        private static bool HasVisibleMarkers(IReadOnlyList<ContractObjectiveProvider.MarkerSnapshot> markers, bool hasActiveFloor, int activeFloorRank)
        {
            if (markers == null) return false;
            for (int i = 0; i < markers.Count; i++)
            {
                if (IsWorldOnActiveFloor(markers[i].Position.y, hasActiveFloor, activeFloorRank))
                    return true;
            }
            return false;
        }

        private static bool HasVisiblePositions(List<Vector3> positions, bool hasActiveFloor, int activeFloorRank)
        {
            if (positions == null) return false;
            for (int i = 0; i < positions.Count; i++)
            {
                if (IsWorldOnActiveFloor(positions[i].y, hasActiveFloor, activeFloorRank))
                    return true;
            }
            return false;
        }

        private static Vector3 ResolveFirstBoundsPoint(
            List<Vector3> points,
            IReadOnlyList<ContractObjectiveProvider.MarkerSnapshot> contractMarkers,
            List<Vector3> supportPositions,
            bool hasActiveFloor,
            int activeFloorRank)
        {
            if (points != null && points.Count > 0) return points[0];
            if (contractMarkers != null)
            {
                for (int i = 0; i < contractMarkers.Count; i++)
                {
                    if (IsWorldOnActiveFloor(contractMarkers[i].Position.y, hasActiveFloor, activeFloorRank))
                        return contractMarkers[i].Position;
                }
            }
            if (supportPositions != null)
            {
                for (int i = 0; i < supportPositions.Count; i++)
                {
                    if (IsWorldOnActiveFloor(supportPositions[i].y, hasActiveFloor, activeFloorRank))
                        return supportPositions[i];
                }
            }
            return Vector3.zero;
        }

        private static Vector2Int WorldToPixel(Vector3 world, MapBounds bounds)
        {
            float u = Mathf.InverseLerp(bounds.MinX, bounds.MaxX, world.x);
            float v = Mathf.InverseLerp(bounds.MinZ, bounds.MaxZ, world.z);
            int x = Mathf.Clamp(Mathf.RoundToInt(u * (MAP_TEXTURE_WIDTH - 1)), 0, MAP_TEXTURE_WIDTH - 1);
            int y = Mathf.Clamp(Mathf.RoundToInt((1f - v) * (MAP_TEXTURE_HEIGHT - 1)), 0, MAP_TEXTURE_HEIGHT - 1);
            return new Vector2Int(x, y);
        }

        // Projected corners are bounded texture coordinates, so integer edge increments
        // preserve the triangle coverage without rebuilding three edges for every pixel.
        private struct TriangleRowCursor
        {
            private readonly int _minX;
            private readonly int _maxX;
            private readonly int _stepX0;
            private readonly int _stepX1;
            private readonly int _stepX2;
            private readonly int _stepY0;
            private readonly int _stepY1;
            private readonly int _stepY2;
            private int _edge0;
            private int _edge1;
            private int _edge2;
            private int _rowOffset;
            private int _rowsRemaining;

            internal bool HasRows => _rowsRemaining > 0;

            internal TriangleRowCursor(Vector2Int a, Vector2Int b, Vector2Int c)
            {
                _minX = Mathf.Max(0, Mathf.Min(a.x, Mathf.Min(b.x, c.x)));
                _maxX = Mathf.Min(MAP_TEXTURE_WIDTH - 1, Mathf.Max(a.x, Mathf.Max(b.x, c.x)));
                int minY = Mathf.Max(0, Mathf.Min(a.y, Mathf.Min(b.y, c.y)));
                int maxY = Mathf.Min(MAP_TEXTURE_HEIGHT - 1, Mathf.Max(a.y, Mathf.Max(b.y, c.y)));
                _stepX0 = c.y - b.y;
                _stepX1 = a.y - c.y;
                _stepX2 = b.y - a.y;
                _stepY0 = b.x - c.x;
                _stepY1 = c.x - a.x;
                _stepY2 = a.x - b.x;
                var start = new Vector2Int(_minX, minY);
                _edge0 = Edge(b, c, start);
                _edge1 = Edge(c, a, start);
                _edge2 = Edge(a, b, start);
                _rowOffset = minY * MAP_TEXTURE_WIDTH + _minX;
                _rowsRemaining = Edge(a, b, c) == 0 || _minX > _maxX
                    ? 0 : Mathf.Max(0, maxY - minY + 1);
            }

            internal void DrawRow(Color32 color)
            {
                int w0 = _edge0;
                int w1 = _edge1;
                int w2 = _edge2;
                int offset = _rowOffset;
                for (int x = _minX; x <= _maxX; x++, offset++)
                {
                    if ((w0 >= 0 && w1 >= 0 && w2 >= 0) ||
                        (w0 <= 0 && w1 <= 0 && w2 <= 0))
                        _pixels[offset] = color;
                    w0 += _stepX0;
                    w1 += _stepX1;
                    w2 += _stepX2;
                }
                _edge0 += _stepY0;
                _edge1 += _stepY1;
                _edge2 += _stepY2;
                _rowOffset += MAP_TEXTURE_WIDTH;
                _rowsRemaining--;
            }

            private static int Edge(Vector2Int a, Vector2Int b, Vector2Int c)
            {
                return (c.x - a.x) * (b.y - a.y) - (c.y - a.y) * (b.x - a.x);
            }
        }

        private static void DrawFloorLabel(MapBounds bounds, bool hasActiveFloor, int activeFloorRank)
        {
            if (!hasActiveFloor) return;
            DrawTinyText(20, 18, FormatFloorLabel(activeFloorRank), COLOR_LABEL);
        }

        private static void DrawTinyText(int x, int y, string text, Color32 color)
        {
            if (string.IsNullOrEmpty(text)) return;
            int cursor = x;
            for (int i = 0; i < text.Length; i++)
            {
                DrawTinyChar(cursor, y, text[i], color);
                cursor += 6;
            }
        }

        private static void DrawTinyChar(int x, int y, char ch, Color32 color)
        {
            string glyph = TinyGlyph(ch);
            for (int row = 0; row < 5; row++)
                for (int col = 0; col < 4; col++)
                    if (glyph[row * 4 + col] != ' ')
                        SetPixel(x + col, y + row, color);
        }

        // Compile-time literals are interned; unlike arrays of rows these never allocate
        // when crew names and provider labels are redrawn on each radar cadence.
        private static string TinyGlyph(char ch)
        {
            switch (char.ToUpperInvariant(ch))
            {
                case 'A': return " ## " + "#  #" + "####" + "#  #" + "#  #";
                case 'B': return "### " + "#  #" + "### " + "#  #" + "### ";
                case 'C': return " ###" + "#   " + "#   " + "#   " + " ###";
                case 'D': return "### " + "#  #" + "#  #" + "#  #" + "### ";
                case 'E': return "####" + "#   " + "### " + "#   " + "####";
                case 'F': return "####" + "#   " + "### " + "#   " + "#   ";
                case 'G': return " ###" + "#   " + "# ##" + "#  #" + " ###";
                case 'H': return "#  #" + "#  #" + "####" + "#  #" + "#  #";
                case 'I': return "####" + " ## " + " ## " + " ## " + "####";
                case 'J': return "  ##" + "   #" + "   #" + "#  #" + " ## ";
                case 'K': return "#  #" + "# # " + "##  " + "# # " + "#  #";
                case 'L': return "#   " + "#   " + "#   " + "#   " + "####";
                case 'M': return "#  #" + "####" + "####" + "#  #" + "#  #";
                case 'N': return "#  #" + "## #" + "# ##" + "#  #" + "#  #";
                case 'O': return " ## " + "#  #" + "#  #" + "#  #" + " ## ";
                case 'P': return "### " + "#  #" + "### " + "#   " + "#   ";
                case 'Q': return " ## " + "#  #" + "#  #" + "# ##" + " ###";
                case 'R': return "### " + "#  #" + "### " + "# # " + "#  #";
                case 'S': return " ###" + "#   " + " ## " + "   #" + "### ";
                case 'T': return "####" + " ## " + " ## " + " ## " + " ## ";
                case 'U': return "#  #" + "#  #" + "#  #" + "#  #" + " ## ";
                case 'V': return "#  #" + "#  #" + "#  #" + " ## " + " ## ";
                case 'W': return "#  #" + "#  #" + "####" + "####" + "#  #";
                case 'X': return "#  #" + " ## " + " ## " + " ## " + "#  #";
                case 'Y': return "#  #" + " ## " + " ## " + " ## " + " ## ";
                case 'Z': return "####" + "  # " + " ## " + "#   " + "####";
                case '1': return " #  " + "##  " + " #  " + " #  " + "### ";
                case '2': return "### " + "   #" + " ## " + "#   " + "####";
                case '3': return "### " + "   #" + " ## " + "   #" + "### ";
                case '4': return "#  #" + "#  #" + "####" + "   #" + "   #";
                case '5': return "####" + "#   " + "### " + "   #" + "### ";
                case '6': return " ## " + "#   " + "### " + "#  #" + " ## ";
                case '7': return "####" + "   #" + "  # " + " #  " + " #  ";
                case '8': return " ## " + "#  #" + " ## " + "#  #" + " ## ";
                case '9': return " ## " + "#  #" + " ###" + "   #" + " ## ";
                case '0': return " ## " + "#  #" + "#  #" + "#  #" + " ## ";
                case '-': return "    " + "    " + "### " + "    " + "    ";
                case '_': return "    " + "    " + "    " + "    " + "####";
                case '.': return "    " + "    " + "    " + "    " + " #  ";
                case ' ': return "                    ";
                default: return " ## " + "#  #" + "  # " + "    " + "  # ";
            }
        }

        private static void DrawThickLine(int x0, int y0, int x1, int y1, Color32 color, int radius = 1)
        {
            var cursor = new ThickLineCursor();
            cursor.Begin(x0, y0, x1, y1, radius);
            cursor.Step(color, long.MaxValue, out _);
        }

        /// <summary>
        /// A Bresenham line that can stop after any pixel and resume. Same pixels, same order as
        /// <see cref="DrawLine"/>.
        /// </summary>
        private struct LineCursor
        {
            private int _x, _y, _x1, _y1, _dx, _sx, _dy, _sy, _err;

            internal void Begin(int x0, int y0, int x1, int y1)
            {
                _x = x0;
                _y = y0;
                _x1 = x1;
                _y1 = y1;
                _dx = Mathf.Abs(x1 - x0);
                _sx = x0 < x1 ? 1 : -1;
                _dy = -Mathf.Abs(y1 - y0);
                _sy = y0 < y1 ? 1 : -1;
                _err = _dx + _dy;
            }

            /// <summary>Draws at most <paramref name="maxPixels"/>; <paramref name="done"/> once the end pixel is drawn.</summary>
            internal int Draw(Color32 color, int maxPixels, out bool done)
            {
                int drawn = 0;
                while (drawn < maxPixels)
                {
                    SetPixel(_x, _y, color);
                    drawn++;
                    if (_x == _x1 && _y == _y1)
                    {
                        done = true;
                        return drawn;
                    }
                    int e2 = 2 * _err;
                    if (e2 >= _dy)
                    {
                        _err += _dy;
                        _x += _sx;
                    }
                    if (e2 <= _dx)
                    {
                        _err += _dx;
                        _y += _sy;
                    }
                }
                done = false;
                return drawn;
            }
        }

        /// <summary>
        /// DrawThickLine as a resumable cursor: the offset lines of the disc in
        /// order (oy outer, ox inner), each one a <see cref="LineCursor"/>. Resumes at the
        /// pixel it stopped on.
        /// </summary>
        private struct ThickLineCursor
        {
            private int _x0, _y0, _x1, _y1, _radius, _oy, _ox;
            private bool _lineOpen;
            private LineCursor _line;
            internal bool Active;

            internal void Begin(int x0, int y0, int x1, int y1, int radius)
            {
                _x0 = x0;
                _y0 = y0;
                _x1 = x1;
                _y1 = y1;
                _radius = radius;
                _oy = -radius;
                _ox = -radius;
                _lineOpen = false;
                Active = true;
            }

            /// <summary>
            /// Draws until the line is complete or <paramref name="deadline"/> passes (checked every
            /// LINE_PIXELS_PER_DEADLINE_CHECK pixels; at least one batch always draws, so each call
            /// progresses). True when complete.
            /// </summary>
            internal bool Step(Color32 color, long deadline, out int pixels)
            {
                pixels = 0;
                while (true)
                {
                    if (!_lineOpen)
                    {
                        if (!BeginNextOffsetLine())
                        {
                            Active = false;
                            return true;
                        }
                        _lineOpen = true;
                    }

                    pixels += _line.Draw(color, LINE_PIXELS_PER_DEADLINE_CHECK, out bool lineDone);
                    if (lineDone)
                        _lineOpen = false;
                    if (deadline != long.MaxValue && System.Diagnostics.Stopwatch.GetTimestamp() >= deadline)
                        return false;
                }
            }

            private bool BeginNextOffsetLine()
            {
                int rr = _radius * _radius;
                while (_oy <= _radius)
                {
                    int ox = _ox;
                    int oy = _oy;
                    _ox++;
                    if (_ox > _radius)
                    {
                        _ox = -_radius;
                        _oy++;
                    }
                    if (ox * ox + oy * oy > rr) continue;
                    _line.Begin(_x0 + ox, _y0 + oy, _x1 + ox, _y1 + oy);
                    return true;
                }
                return false;
            }
        }

        private static void DrawLine(int x0, int y0, int x1, int y1, Color32 color)
        {
            int dx = Mathf.Abs(x1 - x0);
            int sx = x0 < x1 ? 1 : -1;
            int dy = -Mathf.Abs(y1 - y0);
            int sy = y0 < y1 ? 1 : -1;
            int err = dx + dy;

            while (true)
            {
                SetPixel(x0, y0, color);
                if (x0 == x1 && y0 == y1) break;
                int e2 = 2 * err;
                if (e2 >= dy)
                {
                    err += dy;
                    x0 += sx;
                }
                if (e2 <= dx)
                {
                    err += dx;
                    y0 += sy;
                }
            }
        }

        private static void SetPixel(int x, int y, Color32 color)
        {
            if (x < 0 || x >= MAP_TEXTURE_WIDTH || y < 0 || y >= MAP_TEXTURE_HEIGHT) return;
            _pixels[y * MAP_TEXTURE_WIDTH + x] = color;
        }

        private readonly struct TileFootprint
        {
            public readonly Tile Tile;
            public readonly Vector3[] Corners;
            public readonly Vector3 Center;
            public readonly float FloorY;
            public readonly float Area;
            public readonly bool Primary;
            public readonly int FloorIndex;
            public readonly DoorwayMarker[] Doorways;

            public TileFootprint(Tile tile, Vector3[] corners, Vector3 center, float floorY, float area, bool primary, int floorIndex, DoorwayMarker[] doorways)
            {
                Tile = tile;
                Corners = corners;
                Center = center;
                FloorY = floorY;
                Area = area;
                Primary = primary;
                FloorIndex = floorIndex;
                Doorways = doorways;
            }

            public TileFootprint WithFloorIndex(int floorIndex)
            {
                return new TileFootprint(Tile, Corners, Center, FloorY, Area, Primary, floorIndex, Doorways);
            }
        }

        private sealed class FloorBand
        {
            private float _weightedY;
            private float _weight;
            private int _tileCount;

            public int Rank;

            public FloorBand(float y, float weight)
            {
                _weight = Mathf.Max(0.01f, weight);
                _weightedY = y * _weight;
                _tileCount = 1;
            }

            public float CenterY
            {
                get { return _weightedY / Mathf.Max(0.01f, _weight); }
            }

            public float Weight
            {
                get { return _weight; }
            }

            public int TileCount
            {
                get { return _tileCount; }
            }

            public void Add(float y, float weight)
            {
                Add(y, weight, 1);
            }

            public void Add(float y, float weight, int tileCount)
            {
                float safeWeight = Mathf.Max(0.01f, weight);
                _weightedY += y * safeWeight;
                _weight += safeWeight;
                _tileCount += Mathf.Max(1, tileCount);
            }
        }

        private readonly struct DoorwayMarker
        {
            public readonly Vector3 Position;
            public readonly Tile ConnectedTile;
            public readonly Vector3 ConnectedPosition;

            public DoorwayMarker(Vector3 position, Tile connectedTile, Vector3 connectedPosition)
            {
                Position = position;
                ConnectedTile = connectedTile;
                ConnectedPosition = connectedPosition;
            }
        }

        private readonly struct DoorwayPixel
        {
            public readonly Vector2Int Pixel;
            public readonly DoorwayMarker Marker;

            public DoorwayPixel(Vector2Int pixel, DoorwayMarker marker)
            {
                Pixel = pixel;
                Marker = marker;
            }
        }

        private readonly struct MapBounds
        {
            public readonly float MinX;
            public readonly float MaxX;
            public readonly float MinZ;
            public readonly float MaxZ;

            public MapBounds(float minX, float maxX, float minZ, float maxZ)
            {
                MinX = minX;
                MaxX = maxX;
                MinZ = minZ;
                MaxZ = maxZ;
            }
        }
    }
}
