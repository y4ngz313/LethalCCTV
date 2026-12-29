using System.Collections.Generic;
using DunGen;
using GameNetcodeStuff;
using Y4NGZCompany.Facility.Cameras;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static class VanillaRadarFeed
    {
        private const float SETUP_RETRY_SECONDS = 1.0f;
        private const float TARGET_UPDATE_INTERVAL = 1f / 6f;
        private const float TARGET_FLOOR_RAY_UP_M = 2.0f;
        private const float TARGET_FLOOR_RAY_DOWN_M = 24.0f;
        private const float RADAR_FPS = 4f;
        private const float MARKER_FLOOR_OFFSET_M = 0.18f;
        // The TMP font size labels are built at; each label's scale sets its size in pixels.
        private const float LABEL_FONT_SIZE = 1.736f;
        // The suggested camera's cone is its two edge lines: their alpha and width in pixels.
        private const byte CAMERA_CONE_EDGE_ALPHA = 150;
        private const float CAMERA_CONE_EDGE_PIXELS = 1.5f;
        // A camera or fixture keeps the floor resolved under it until its source
        // moves further than this. Both are fixed for the round, so each casts its floor ray
        // once per round instead of once per marker tick.
        private const float STATIC_PLACEMENT_TOLERANCE_M = 0.25f;
        private const int MAP_RADAR_LAYER = RadarViewRules.MapRadarLayer;
        private const int ROOM_LAYER = 8;
        private const string StationaryMapUiPlaceholderName = "LethalCCTV_RadarPlaceholder_MapCameraStationaryUI";

        private static GameObject _root;
        private static GameObject _targetObject;
        private static GameObject _markerRoot;
        private static ManualCameraRenderer _renderer;
        private static Camera _mapCamera;
        private static RenderTexture _texture;
        private static IReadOnlyList<CCTVCamera> _cameras;
        private static float _baseOrthographicSize;
        private static int _originalCullingMask;
        private static bool _interiorRadarChecked;
        private static bool _interiorHasRadarSprites = true;
        private static bool _loggedInteriorFallback;
        private static float _nextCullingOverrideAt;
        private static bool _loggedCullingOverride;
        private static bool _cullingOverridesSettled;
        private static bool _missedCullerSearch;
        private static readonly List<Renderer> _deadOverrideKeys = new List<Renderer>(64);
        private static float _nextSetupAttemptTime;
        private static bool _loggedReady;
        private static bool _loggedMissing;
        private static RadarZoomState _zoom = RadarZoomState.Normal;
        // The vanilla map renderer's indoor height slice, widened outdoors on each target tick.
        private static float _sourceNearPlane, _sourceFarPlane;
        private static Material _cameraConeEdgeMaterial;
        private static Material _playerFacingMaterial;
        private static Material _playerGlyphMaterial;
        private static float _nextTargetUpdateAt;
        private static bool _active = true;
        private static bool _markersNeedHide;
        private static bool _hasRenderedLiveFrame;
        private static int _initialRenderArmedFrame = -1;
        private static float _blipScale = 1f;
        private static bool _radarViewValid;
        private static readonly List<RadarMesh> _cameraConeEdges = new List<RadarMesh>(2);
        private static readonly List<RadarMesh> _playerFacings = new List<RadarMesh>(8);
        private static readonly List<RadarMesh> _playerGlyphs = new List<RadarMesh>(8);
        // The health-tinted inner core of each teammate glyph and its dark edge.
        private static readonly List<RadarMesh> _playerCores = new List<RadarMesh>(8);
        private static readonly List<RadarMesh> _playerCoreOutlines = new List<RadarMesh>(8);
        // The enemy's dark centre dot and the objective's light ring, drawn over their discs.
        private static readonly List<RadarMesh> _centreMarks = new List<RadarMesh>(64);
        // Floor placement per camera and fixture, keyed by the source transform's
        // instance id. Cleared with the cameras, so it never outlives its interior.
        private static readonly Dictionary<int, StaticPlacement> _staticPlacements = new Dictionary<int, StaticPlacement>(64);
        // Each source's MapRadar-layer renderers (vanilla's radar dot), keyed by the source object's
        // instance id: found once per object, cleared with the cameras.
        private static readonly Dictionary<int, Renderer[]> _radarDots = new Dictionary<int, Renderer[]>(256);
        private static readonly List<Renderer> _radarDotScratch = new List<Renderer>(16);
        private static readonly RadarMarkerLayout _markerLayout = new RadarMarkerLayout();
        private static readonly Dictionary<string, string> _shortLabels = new Dictionary<string, string>(32);
        private static Mesh _floorChevronMesh;
        private static readonly List<RadarMesh> _styledMarkers = new List<RadarMesh>(128);
        private static readonly List<RadarMesh> _styledOutlines = new List<RadarMesh>(128);
        private static readonly List<RadarMesh> _labelPills = new List<RadarMesh>(32);
        private static readonly List<RadarLabel> _styledLabels = new List<RadarLabel>(32);
        // Labels wait until every marker is placed, so each takes the side of its marker that is clear.
        private static readonly List<LabelRequest> _labelRequests = new List<LabelRequest>(64);
        private static readonly Material[] _styleMaterials = new Material[System.Enum.GetValues(typeof(RadarMarkerKind)).Length];
        private static Mesh _facingWedgeMesh;
        private static Mesh _roundedPillMesh;
        private static Material _styleOutlineMaterial, _stylePillMaterial, _styleHighlightMaterial;
        private static Material _styleCoreOutlineMaterial, _styleHealthyMaterial, _styleHurtMaterial, _styleCriticalMaterial;
        private static Material _styleDangerMaterial;
        // The centre mark's material per marker kind, for the kinds RadarMarkerStyle.TryGetCentreMark marks.
        private static readonly Material[] _centreMaterials = new Material[System.Enum.GetValues(typeof(RadarMarkerKind)).Length];
        private static int _styledCount, _styledLabelCount, _pillCount, _coreCount, _centreCount;
        private static float _metresPerPixel;
        private static PlayerControllerB _highlightedPlayer;
        // This tick's floor selection, shared with the schematic through RadarFloorTabs.
        private static bool _floorFiltering;
        private static int _selectedFloorRank;


        internal static bool IsEnabled =>
            SurveillanceBootstrap.Config != null &&
            SurveillanceBootstrap.Config.UseVanillaRadarFeed != null &&
            SurveillanceBootstrap.Config.UseVanillaRadarFeed.Value;

        internal static bool HasLiveTexture => IsEnabled && _texture != null && _renderer != null && _mapCamera != null;

        internal static void SetCameras(IReadOnlyList<CCTVCamera> cameras)
        {
            _cameras = cameras;
            _staticPlacements.Clear();
            _radarDots.Clear();
            // New round/level cameras: require at least one fresh radar render before
            // Unmanned Idle Render Hz = 0 can freeze the camera (#2166).
            _hasRenderedLiveFrame = false;
            _initialRenderArmedFrame = -1;
        }

        internal static void ClearCameras()
        {
            RadarTargetSync.Reset();
            _cameras = null;
            _hasRenderedLiveFrame = false;
            _initialRenderArmedFrame = -1;
            HideAllMarkers();
            // Per-level teardown: the next dungeon is a different interior, so the
            // radar-sprite detection verdict must not carry over: the first interior of the
            // session would otherwise decide sprite-vs-geometry mode for every later moon.
            _interiorRadarChecked = false;
            _interiorHasRadarSprites = true;
            _loggedInteriorFallback = false;
            // The culling-override registrations died with the dungeon's
            // renderers; re-register (and re-log) on the next interior.
            _nextCullingOverrideAt = 0f;
            _loggedCullingOverride = false;
            _cullingOverridesSettled = false;
            _missedCullerSearch = false;
            // Same reason: the floors resolved under this level's cameras and fixtures, and the
            // dot renderers found on its enemies and items, belong to the level that just went away.
            _staticPlacements.Clear();
            _radarDots.Clear();
            VanillaRadarDotMask.BeginDots();
        }

        internal static Texture PeekTexture()
        {
            return HasLiveTexture ? _texture : null;
        }

        internal static Texture ResolveTexture()
        {
            if (!IsEnabled) return null;
            if (!_active) return PeekTexture();
            // Each step is timed onto the LateUpdate Slow/EXTREME line.
            long stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            EnsureReady();
            long stepEndedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            SurveillanceBootstrap.RecordLateUpdateNestedStep("Radar.EnsureReady", stepEndedAt - stepStartedAt);
            stepStartedAt = stepEndedAt;
            TickTargetThrottled();
            stepEndedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            SurveillanceBootstrap.RecordLateUpdateNestedStep("Radar.TickTarget", stepEndedAt - stepStartedAt);
            stepStartedAt = stepEndedAt;
            EnsureRadarSpritesUncullable();
            SurveillanceBootstrap.RecordLateUpdateNestedStep(
                "Radar.Sprites", System.Diagnostics.Stopwatch.GetTimestamp() - stepStartedAt);
            return HasLiveTexture ? _texture : null;
        }

        /// <summary>
        /// The interior radar room sprites are tile children, so DunGen's
        /// AdjacentRoomCullingModified disables them with the rest of a tile's
        /// renderers whenever the local player is not adjacent — which is the
        /// normal case for a CCTV operator sitting in the ship, and leaves the
        /// cloned map camera a black underlay. CullFactory happens to fix
        /// this by re-enabling tiles per rendering camera, which is why modded
        /// dev profiles never showed it. Registering the sprites in the culling
        /// component's visibility-override set keeps them enabled everywhere;
        /// they live on the radar layer no gameplay camera renders, so forcing
        /// them on has no player-facing cost.
        /// </summary>
        private static readonly List<GameObject> _radarLayerScratch = new List<GameObject>(128);

        private static void EnsureRadarSpritesUncullable()
        {
            // Once settled for this interior, stop rescanning until ClearCameras() resets for the next round.
            if (_cullingOverridesSettled) return;
            if (Time.unscaledTime < _nextCullingOverrideAt) return;
            _nextCullingOverrideAt = Time.unscaledTime + 5f;
            if (!InteriorHasRadarSprites()) return;

            GameObject root = GameObject.Find("Systems/LevelGeneration/LevelGenerationRoot");
            if (root == null) return;

            AdjacentRoomCullingModified[] cullers = UnityEngine.Object.FindObjectsOfType<AdjacentRoomCullingModified>(includeInactive: true);
            if (cullers == null || cullers.Length == 0)
            {
                // One retry for a culling component that arrives late, then this interior has none.
                _cullingOverridesSettled = _missedCullerSearch;
                _missedCullerSearch = true;
                return;
            }

            _radarLayerScratch.Clear();
            CollectChildrenOnLayer(root.transform, MAP_RADAR_LAYER, _radarLayerScratch);
            List<GameObject> layerObjects = _radarLayerScratch;
            if (layerObjects.Count == 0) return;

            int registered = 0;
            int reenabled = 0;
            for (int c = 0; c < cullers.Length; c++)
            {
                AdjacentRoomCullingModified culler = cullers[c];
                if (culler == null) continue;
                Dictionary<Renderer, bool> overrides = culler.OverrideRendererVisibilities;
                if (overrides == null)
                {
                    overrides = new Dictionary<Renderer, bool>();
                    culler.OverrideRendererVisibilities = overrides;
                }
                else if (overrides.Count > 0)
                {
                    // The culling component can outlive the dungeon whose
                    // renderers we registered; prune destroyed keys so regens
                    // never accumulate dead entries.
                    _deadOverrideKeys.Clear();
                    foreach (KeyValuePair<Renderer, bool> pair in overrides)
                    {
                        if (pair.Key == null)
                            _deadOverrideKeys.Add(pair.Key);
                    }
                    for (int d = 0; d < _deadOverrideKeys.Count; d++)
                        overrides.Remove(_deadOverrideKeys[d]);
                }

                for (int i = 0; i < layerObjects.Count; i++)
                {
                    GameObject go = layerObjects[i];
                    if (go == null) continue;
                    SpriteRenderer sprite = go.GetComponent<SpriteRenderer>();
                    if (sprite == null) continue;
                    if (!overrides.ContainsKey(sprite))
                    {
                        overrides[sprite] = true;
                        registered++;
                        culler.dirty = true;
                    }
                    if (!sprite.enabled)
                    {
                        sprite.enabled = true;
                        reenabled++;
                    }
                }
            }

            _cullingOverridesSettled = registered == 0 && reenabled == 0;

            if ((registered > 0 || reenabled > 0) && !_loggedCullingOverride)
            {
                _loggedCullingOverride = true;
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] Radar room sprites exempted from adjacent-room culling: registered={registered} " +
                    $"reenabled={reenabled} cullers={cullers.Length} (#569 black-underlay fix).");
            }
        }

        internal static void SetActive(bool active)
        {
            // Runs every CCTV tick, before this frame renders: a dot mask a render left applied is undone here.
            VanillaRadarDotMask.RestoreIfApplied();
            _active = active;
            if (!active)
            {
                if (_root != null && _root.activeSelf)
                    _root.SetActive(false);
                if (_renderer != null && _renderer.enabled)
                    _renderer.enabled = false;
                if (_mapCamera != null && _mapCamera.enabled)
                    _mapCamera.enabled = false;
                // If SetActive(false) aborted a pending initial render before HDRP rendered
                // this frame, drop the armed latch so we do not falsely mark a live frame.
                if (!_hasRenderedLiveFrame && _initialRenderArmedFrame == Time.frameCount)
                    _initialRenderArmedFrame = -1;
                // Only sweep the marker pools when markers may actually be active;
                // Tick calls SetActive(false) every frame while outdoors/indoors (#2166).
                if (_markersNeedHide)
                    HideAllMarkers();
                return;
            }

            if (_root != null && !_root.activeSelf)
                _root.SetActive(true);

            // Throttle the unmanned radar camera to match the right compositor's share
            // of Unmanned Idle Render Hz instead of running hardcoded 4 Hz while unfocused (#2166).
            bool mapCameraEnabled = _mapCamera != null && _mapCamera.enabled;
            CctvUnmannedPerfPolicy.StepUnmannedRadarRenderLatch(
                mapCameraEnabled,
                Time.frameCount,
                ref _initialRenderArmedFrame,
                ref _hasRenderedLiveFrame);

            float targetFps = CctvUnmannedPerfPolicy.ResolveRadarCameraFps(
                MonitorFocus.IsFocused,
                RADAR_FPS,
                QuadCameraAssignment.ResolveUnmannedIdleCameraFps());
            bool freezeUnmanned = CctvUnmannedPerfPolicy.ShouldFreezeUnmannedRadar(
                targetFps,
                _hasRenderedLiveFrame);
            if (_renderer != null)
            {
                bool wantRenderer = !freezeUnmanned;
                if (_renderer.enabled != wantRenderer)
                    _renderer.enabled = wantRenderer;
                float effectiveFps = targetFps > 0f ? targetFps : RADAR_FPS;
                if (wantRenderer && Mathf.Abs(_renderer.fps - effectiveFps) > 0.01f)
                    _renderer.fps = effectiveFps;
            }
            if (freezeUnmanned && _mapCamera != null && _mapCamera.enabled)
                _mapCamera.enabled = false;
        }

        internal static string GetRenderDiagnostics()
        {
            if (!IsEnabled)
                return "radar feed: disabled by config";
            string rt = _texture != null ? $"{_texture.width}x{_texture.height}" : "<null>";
            bool lowFramerate = _renderer != null && _renderer.renderAtLowerFramerate;
            float fps = _renderer != null ? _renderer.fps : 0f;
            bool camEnabled = _mapCamera != null && _mapCamera.enabled;
            return $"radar feed: rt={rt} fps={fps:F1} renderAtLowerFramerate={lowFramerate} " +
                   $"camEnabled={camEnabled} targetUpdateInterval={TARGET_UPDATE_INTERVAL:F3}s zoom={RadarViewRules.FormatZoomWord(Zoom)} live={HasLiveTexture}";
        }

        /// <summary>The radar zoom the header's pips and word show.</summary>
        internal static RadarZoomState Zoom => _zoom;

        /// <summary>
        /// Degrees clockwise from the live picture's up to world +Z (RadarViewRules.NorthMarkAngleDegrees). The
        /// picture keeps the vanilla map camera's orientation, so north is wherever that camera puts it.
        /// </summary>
        internal static float NorthMarkAngleDegrees
        {
            get
            {
                Vector3 up = ResolveRadarScreenUp();
                return RadarViewRules.NorthMarkAngleDegrees(up.x, up.z);
            }
        }

        /// <summary>The preset key: NEAR and NORMAL in pip order (RadarViewRules.CyclePreset).</summary>
        internal static void CycleZoomPreset()
        {
            _zoom = RadarViewRules.CyclePreset(_zoom);
            ApplyZoom();
            _nextTargetUpdateAt = 0f;
        }

        /// <summary>Space+wheel: <paramref name="wheelSteps"/> notches, positive to zoom in (RadarViewRules.ApplyWheel).</summary>
        internal static void AdjustZoom(float wheelSteps)
        {
            if (Mathf.Abs(wheelSteps) < 0.001f)
                return;

            _zoom = RadarViewRules.ApplyWheel(_zoom, wheelSteps);
            ApplyZoom();
            _nextTargetUpdateAt = 0f;
        }

        internal static void Shutdown()
        {
            VanillaRadarDotMask.Shutdown();
            // Unbind before release. _mapCamera is a clone under _root,
            // and _root is only Destroy()ed further down (deferred to end of
            // frame), so the camera outlives the texture it targets.
            if (_mapCamera != null)
                _mapCamera.targetTexture = null;
            if (_texture != null)
            {
                _texture.Release();
                UnityEngine.Object.Destroy(_texture);
            }
            _texture = null;

            if (_root != null)
            {
                UnityEngine.Object.Destroy(_root);
            }
            _root = null;
            _targetObject = null;
            _markerRoot = null;
            _renderer = null;
            _mapCamera = null;
            _baseOrthographicSize = 0f;
            ClearMarkerPools();
            DestroyMarkerResources();
            _loggedReady = false;
            _loggedMissing = false;
            _nextSetupAttemptTime = 0f;
            _nextTargetUpdateAt = 0f;
            _zoom = RadarZoomState.Normal;
            _active = true;
            _markersNeedHide = false;
            _hasRenderedLiveFrame = false;
            _initialRenderArmedFrame = -1;
        }

        /// <summary>
        /// Builds the radar camera and screen ahead of the first station entry and leaves them switched
        /// off. The next <see cref="SetActive"/> turns them on as if they had been built then.
        /// </summary>
        internal static void WarmBuild()
        {
            if (!IsEnabled || HasLiveTexture)
                return;
            EnsureReady();
            SetActive(false);
        }

        private static void EnsureReady()
        {
            if (HasLiveTexture) return;
            if (Time.unscaledTime < _nextSetupAttemptTime) return;
            _nextSetupAttemptTime = Time.unscaledTime + SETUP_RETRY_SECONDS;

            ManualCameraRenderer source = StartOfRound.Instance != null
                ? StartOfRound.Instance.mapScreen
                : null;
            if (source == null || source.mapCamera == null)
            {
                LogMissingOnce("vanilla mapScreen/mapCamera unavailable");
                return;
            }

            Transform itemSystems = ResolveItemSystems();
            GameObject mapCameraTemplate = ResolveMapCameraTemplate(itemSystems, source);
            GameObject mapUiTemplate = ResolveMapUiTemplate(itemSystems);
            if (mapCameraTemplate == null || mapUiTemplate == null)
            {
                LogMissingOnce("vanilla MapCamera or MapScreenUI template unavailable");
                return;
            }

            ShutdownPartial();

            try
            {
                _root = new GameObject("LethalCCTV_VanillaRadarFeed");
                if (SurveillanceBootstrap.Instance != null)
                    _root.transform.SetParent(SurveillanceBootstrap.Instance.transform, worldPositionStays: false);

                _targetObject = new GameObject("LethalCCTV_VanillaRadarTarget");
                _targetObject.transform.SetParent(_root.transform, worldPositionStays: false);

                _markerRoot = new GameObject("LethalCCTV_VanillaRadarMarkers");
                _markerRoot.transform.SetParent(_root.transform, worldPositionStays: false);
                SetLayerRecursively(_markerRoot, MAP_RADAR_LAYER);

                GameObject cameraObject = UnityEngine.Object.Instantiate(mapCameraTemplate, _root.transform, worldPositionStays: false);
                cameraObject.name = "LethalCCTV_VanillaRadarCamera";
                TrySetUntagged(cameraObject);
                DisableClonedAnimators(cameraObject);
                _mapCamera = cameraObject.GetComponent<Camera>();
                if (_mapCamera == null)
                    throw new System.InvalidOperationException("cloned MapCamera has no Camera component");
                _originalCullingMask = _mapCamera.cullingMask;
                _baseOrthographicSize = _mapCamera.orthographicSize;
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] Radar map camera base ortho {_baseOrthographicSize:0.##} m.");

                ManualCameraRenderer[] accidentalRenderers = cameraObject.GetComponents<ManualCameraRenderer>();
                for (int i = 0; i < accidentalRenderers.Length; i++)
                    accidentalRenderers[i].enabled = false;

                _texture = CreateTargetTexture(source);
                _mapCamera.targetTexture = _texture;
                _mapCamera.enabled = false;

                GameObject uiObject = RadarMapUiCopy.Create(mapUiTemplate, _root.transform);
                uiObject.name = "LethalCCTV_VanillaRadarScreenUI";
                DisableClonedAnimators(uiObject);
                Canvas canvas = uiObject.GetComponent<Canvas>();
                if (canvas != null)
                {
                    canvas.worldCamera = _mapCamera;
                    if (StartOfRound.Instance != null && StartOfRound.Instance.radarCanvas != null)
                        canvas.planeDistance = StartOfRound.Instance.radarCanvas.planeDistance;
                }
                DestroyChildIfPresent(uiObject.transform, "PlanetVideoReel");
                DestroyChildIfPresent(uiObject.transform, "PlanetDescription");

                // CCTV radar is a fixed tactical map, not the vanilla "route to exit"
                // monitor. Keep vanilla's required references non-null, but point
                // them at inert placeholders so Update can run without drawing
                // route/ship UI into the CCTV monitor.
                LineRenderer exitLine = CreateExitLine(source);
                GameObject shipArrowUI = CreateHiddenPlaceholder(uiObject.transform, "ShipArrowUI");
                Transform shipArrowPointer = CreateHiddenPlaceholder(uiObject.transform, "ShipArrowPointer").transform;
                GameObject shipIcon = CreateHiddenPlaceholder(uiObject.transform, "ShipIcon");
                GameObject lostSignal = CreateHiddenPlaceholder(uiObject.transform, "LostSignalUI");
                Image compass = CreateHiddenComponent<Image>(uiObject.transform, "CompassRose");
                RawImage headMountedUi = CreateHiddenComponent<RawImage>(uiObject.transform, "HeadMountedCamUI");
                Image localPlaceholder = CreateHiddenComponent<Image>(uiObject.transform, "LocalPlayerPlaceholder");
                HideClonedChildIfPresent(uiObject.transform, source.shipArrowUI, "ShipArrowUI");
                HideClonedChildIfPresent(uiObject.transform, source.shipIcon, "ShipIcon");
                HideClonedChildIfPresent(uiObject.transform, source.LostSignalUI, "LostSignalUI");
                HideClonedChildIfPresent(uiObject.transform, source.compassRose, "CompassRose");
                HideClonedChildIfPresent(uiObject.transform, source.headMountedCamUI, "HeadMountedCamUI");
                HideClonedChildIfPresent(uiObject.transform, source.localPlayerPlaceholder, "LocalPlayerPlaceholder");
                if (shipArrowUI != null) shipArrowUI.SetActive(false);
                if (shipIcon != null) shipIcon.SetActive(false);
                if (lostSignal != null) lostSignal.SetActive(false);
                if (compass != null) compass.enabled = false;
                if (headMountedUi != null) headMountedUi.enabled = false;
                if (localPlaceholder != null) localPlaceholder.enabled = false;

                Transform stationaryUi = SuppressClonedStationaryMapUi(uiObject.transform, source.mapCameraStationaryUI);

                _renderer = _root.AddComponent<ManualCameraRenderer>();
                _sourceNearPlane = source.cameraNearPlane;
                _sourceFarPlane = source.cameraFarPlane;
                _renderer.cameraNearPlane = _sourceNearPlane;
                _renderer.cameraFarPlane = _sourceFarPlane;
                _renderer.cam = _mapCamera;
                _renderer.mapCamera = _mapCamera;
                _renderer.mapCameraStationaryUI = stationaryUi;
                _renderer.shipArrowUI = shipArrowUI;
                _renderer.shipArrowPointer = shipArrowPointer;
                _renderer.shipIcon = shipIcon;
                _renderer.compassRose = compass;
                _renderer.headMountedCam = null;
                _renderer.headMountedCamData = null;
                _renderer.headMountedCamUI = headMountedUi;
                _renderer.localPlayerPlaceholder = localPlaceholder;
                _renderer.LostSignalUI = lostSignal;
                _renderer.mapCameraAnimator = null;
                _renderer.lineFromRadarTargetToExit = exitLine;
                _renderer.radarTargets = new List<TransformAndName>
                {
                    new TransformAndName(_targetObject.transform, "CCTV", nonPlayer: true)
                };
                _renderer.targetTransformIndex = 0;
                _renderer.targetedPlayer = null;
                _renderer.currentCameraDisabled = false;
                _renderer.overrideCameraForOtherUse = false;
                _renderer.overrideRadarCameraOnAlways = true;
                // ALWAYS throttle: without it vanilla's MCR drives cam.enabled from mesh
                // visibility, and with no mesh assigned that means an HDRP radar render every frame.
                _renderer.renderAtLowerFramerate = true;
                _renderer.fps = RADAR_FPS;

                ValidateManualRendererReferences(_renderer);
                VanillaRadarDotMask.Bind(_mapCamera);
                TickTarget();
                _nextTargetUpdateAt = Time.unscaledTime + TARGET_UPDATE_INTERVAL;
                LogReadyOnce();
            }
            catch (System.Exception ex)
            {
                if (Y4NGZCore.Diagnostics.LogGate.Once("LethalCCTV.VanillaRadarFeed.setup", Y4NGZCore.Diagnostics.LogScope.Round))
                {
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Vanilla radar feed setup threw; the CCTV radar uses the schematic fallback until a setup retry succeeds (retried every 1 s); check that no other mod changes the vanilla map camera or MapScreenUI.");
                    SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Vanilla radar feed setup failed: {ex}");
                }
                ShutdownPartial();
            }
        }

        private static PlayerControllerB _followedPlayer;

        public static PlayerControllerB FollowedPlayer => _followedPlayer;

        public static void SetFollowPlayer(PlayerControllerB player)
        {
            _followedPlayer = IsValidFollowPlayer(player) ? player : null;
            _nextTargetUpdateAt = 0f;
        }

        public static void ClearFollowPlayer()
        {
            _followedPlayer = null;
        }

        internal static bool IsValidFollowPlayer(PlayerControllerB player)
        {
            if (player == null ||
                !RadarTargetSelection.IsAcceptedPlayer(
                    player.isPlayerControlled, player.isPlayerDead, player.redirectToEnemy != null))
                return false;

            StartOfRound round = StartOfRound.Instance;
            return round != null && RadarTargetSelection.IsConnectedPlayer(
                round.allPlayerScripts, round.ClientPlayerList, player);
        }

        private static void TickTargetThrottled()
        {
            if (Time.unscaledTime < _nextTargetUpdateAt)
                return;

            _nextTargetUpdateAt = Time.unscaledTime + TARGET_UPDATE_INTERVAL;
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            TickTarget();
            // Present only on a pass where the 6 Hz throttle let the tick run, so a
            // Radar.TickTarget line without it is the throttle check alone. The step API sums
            // milliseconds and prints nothing under 0.5 ms, so a zero-length step would never
            // show; the run's own duration marks it instead.
            RecordTickStep("Radar.TickTarget.Ran", startedAt);
        }

        private static void TickTarget()
        {
            if (!MonitorFocus.IsFocused || !IsValidFollowPlayer(_followedPlayer))
            {
                var round = StartOfRound.Instance;
                var shared = round != null && round.mapScreen != null ? round.mapScreen.targetedPlayer : null;
                var local = GameNetworkManager.Instance != null ? GameNetworkManager.Instance.localPlayerController : null;
                _followedPlayer = IsValidFollowPlayer(shared) ? shared : IsValidFollowPlayer(local) ? local : null;
            }

            if (_targetObject == null || _renderer == null) return;

            // Target resolution and each marker class are nested steps on the
            // LateUpdate Slow/EXTREME line, so a slow tick names the part that owns it.
            long stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            PlayerControllerB followedPlayer = _followedPlayer;
            if (followedPlayer == null)
            {
                _renderer.currentCameraDisabled = true;
                HideAllMarkers();
                return;
            }
            bool outdoors = !followedPlayer.isInsideFactory;
            ApplyStableTargetPose(ResolveFollowPlayerPosition(followedPlayer));
            ApplyInteriorFallbackMask(!outdoors);
            bool inShipRoom = followedPlayer.isInHangarShipRoom;
            RadarViewRules.ResolveClipPlanes(outdoors, inShipRoom, _sourceNearPlane, _sourceFarPlane,
                out float near, out float far);
            _renderer.cameraNearPlane = near;
            _renderer.cameraFarPlane = far;
            ApplyZoom();
            RecordTickStep("Radar.Target.Resolve", stepStartedAt);
            UpdateMarkers(RadarCameraSuggestion.Suggested);
            string targetName = followedPlayer.playerUsername;

            if (_renderer.radarTargets == null)
                _renderer.radarTargets = new List<TransformAndName>();
            if (_renderer.radarTargets.Count == 0)
                _renderer.radarTargets.Add(new TransformAndName(_targetObject.transform, targetName, nonPlayer: true));
            else
                _renderer.radarTargets[0] = new TransformAndName(_targetObject.transform, targetName, nonPlayer: true);

            _renderer.targetTransformIndex = 0;
            _renderer.targetedPlayer = null;
            _renderer.currentCameraDisabled = false;
        }

        internal static Vector3 ResolveFollowPlayerPosition(PlayerControllerB player)
        {
            switch (OperatorRadarNavigation.ResolveFollowSource(
                player.isPlayerDead,
                player.redirectToEnemy != null,
                player.deadBody != null && player.deadBody.gameObject.activeSelf))
            {
                case FollowPositionSource.RedirectedEnemy: return player.redirectToEnemy.transform.position;
                case FollowPositionSource.DeadBody: return player.deadBody.transform.position;
                case FollowPositionSource.PlaceOfDeath: return player.placeOfDeath;
                default: return player.transform.position;
            }
        }

        private static void ApplyInteriorFallbackMask(bool insideInterior)
        {
            if (_mapCamera == null) return;

            // The fallback decision is per-INTERIOR, not per-room: the sprites-only mask
            // renders nothing in spriteless interiors, so a per-room switch would make the
            // radar disappear in some rooms.
            if (!insideInterior || InteriorHasRadarSprites())
            {
                _mapCamera.cullingMask = _originalCullingMask;
                return;
            }

            _mapCamera.cullingMask = BuildOldInteriorRadarMask();
            if (!_loggedInteriorFallback)
            {
                _loggedInteriorFallback = true;
                SurveillanceBootstrap.Log?.LogInfo("[LethalCCTV] Vanilla radar feed detected an interior without radar sprites; using Universal Radar-style old interior radar mask.");
            }
        }

        private static bool InteriorHasRadarSprites()
        {
            if (_interiorRadarChecked) return _interiorHasRadarSprites;
            _interiorRadarChecked = true;
            _interiorHasRadarSprites = DetectInteriorRadarSprites();
            return _interiorHasRadarSprites;
        }

        private static bool DetectInteriorRadarSprites()
        {
            GameObject root = GameObject.Find("Systems/LevelGeneration/LevelGenerationRoot");
            if (root == null) return LogSpriteVerdict(false, "no LevelGenerationRoot", 0, 0, 0, 0);

            List<GameObject> layerObjects = new List<GameObject>(128);
            CollectChildrenOnLayer(root.transform, MAP_RADAR_LAYER, layerObjects);
            if (layerObjects.Count < 5) return LogSpriteVerdict(false, "fewer than 5 radar-layer objects", layerObjects.Count, 0, 0, 0);

            int taggedSprites = 0;
            int largeSprites = 0;
            for (int i = 0; i < layerObjects.Count; i++)
            {
                GameObject go = layerObjects[i];
                if (go == null) continue;
                if (go.CompareTag("RadarRoomSprite"))
                    taggedSprites++;

                SpriteRenderer sprite = go.GetComponent<SpriteRenderer>();
                if (sprite != null && sprite.bounds.size.x * sprite.bounds.size.z > 2f)
                    largeSprites++;
            }
            if (taggedSprites >= 5) return LogSpriteVerdict(true, "tagged sprites", layerObjects.Count, taggedSprites, largeSprites, 0);

            int tileCount = UnityEngine.Object.FindObjectsOfType<Tile>().Length;
            if (tileCount <= 0) return LogSpriteVerdict(false, "no tiles", layerObjects.Count, taggedSprites, largeSprites, 0);

            if (1f - (float)layerObjects.Count / tileCount > 0.1f)
                return LogSpriteVerdict(false, "layer-object/tile ratio", layerObjects.Count, taggedSprites, largeSprites, tileCount);
            if (1f - (float)largeSprites / tileCount > 0.1f)
                return LogSpriteVerdict(false, "large-sprite/tile ratio", layerObjects.Count, taggedSprites, largeSprites, tileCount);

            return LogSpriteVerdict(true, "sprite/tile ratios", layerObjects.Count, taggedSprites, largeSprites, tileCount);
        }

        private static bool LogSpriteVerdict(bool hasSprites, string reason, int layerObjects, int tagged, int large, int tiles)
        {
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] Interior radar-sprite detection: hasSprites={hasSprites} ({reason}); " +
                $"radarLayerObjects={layerObjects} taggedSprites={tagged} largeSprites={large} tiles={tiles}. " +
                $"Radar mode for this interior: {(hasSprites ? "vanilla sprites" : "old-interior geometry fallback")}.");
            return hasSprites;
        }

        private static void CollectChildrenOnLayer(Transform current, int targetLayer, List<GameObject> results)
        {
            if (current == null) return;
            for (int i = 0; i < current.childCount; i++)
            {
                Transform child = current.GetChild(i);
                if (child.gameObject.layer == targetLayer)
                    results.Add(child.gameObject);
                CollectChildrenOnLayer(child, targetLayer, results);
            }
        }

        private static int BuildOldInteriorRadarMask()
        {
            return (1 << MAP_RADAR_LAYER) | (1 << ROOM_LAYER);
        }

        private static void ApplyZoom()
        {
            if (_mapCamera == null || !_mapCamera.orthographic || _baseOrthographicSize <= 0f)
                return;

            _mapCamera.orthographicSize = _baseOrthographicSize * RadarViewRules.ResolveMultiplier(_zoom);
        }

        private static void ApplyStableTargetPose(Vector3 target)
        {
            if (_targetObject == null)
                return;

            // Vanilla's map target is usually a player transform, so the map can
            // inherit player/camera heading. CCTV should be a learnable fixed map:
            // only the target position moves; heading remains world-stable.
            _targetObject.transform.SetPositionAndRotation(target, Quaternion.identity);
        }

        private static void UpdateMarkers(CCTVCamera active)
        {
            if (_markerRoot == null)
                return;
            // Keep vanilla markers except for explicitly suppressed items.
            long stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            GatherVanillaDots();
            stepStartedAt = RecordTickStep("Radar.Markers.VanillaDots", stepStartedAt);

            if ((active == null && FollowedPlayer == null) || !EnsureMarkerAssets())
            {
                HideAllMarkers();
                return;
            }

            _markersNeedHide = true;

            // Read after ApplyZoom, which TickTarget runs immediately before this
            // and which writes orthographicSize every marker tick.
            _blipScale = ResolveBlipScale();
            _radarViewValid = ResolveRadarViewValid();
            _metresPerPixel = 2f * _mapCamera.orthographicSize / _texture.height;
            _markerLayout.Clear();
            _labelRequests.Clear();
            _styledCount = _styledLabelCount = _pillCount = _coreCount = _centreCount = 0;
            _highlightedPlayer = RadarMarkerStyle.HighlightedPlayerProvider != null
                ? RadarMarkerStyle.HighlightedPlayerProvider() : null;
            // The view and its floor come from the one resolve both radars share.
            RadarOverlay.ResolveDynamicView(out bool interior, out _floorFiltering, out _selectedFloorRank);

            int coneCount = 0;
            var players = new PlayerMarkerCounts();

            UpdateCameraMarkers(active, interior, ref coneCount);
            stepStartedAt = RecordTickStep("Radar.Markers.Cameras", stepStartedAt);
            UpdatePlayerMarkers(interior, ref players);
            stepStartedAt = RecordTickStep("Radar.Markers.Players", stepStartedAt);
            UpdateEnemyMarkers(interior);
            stepStartedAt = RecordTickStep("Radar.Markers.Enemies", stepStartedAt);
            UpdateEntranceAndShipMarkers(interior);
            UpdateObjectiveMarkers();
            stepStartedAt = RecordTickStep("Radar.Markers.Objectives", stepStartedAt);
            if (interior) UpdateFacilityMarkers();
            stepStartedAt = RecordTickStep("Radar.Markers.Fixtures", stepStartedAt);
            PlaceLabels();
            RecordTickStep("Radar.Markers.Labels", stepStartedAt);

            DeactivateUnused(_cameraConeEdges, coneCount);
            DeactivateUnused(_playerFacings, players.Facings);
            DeactivateUnused(_playerGlyphs, players.Glyphs);
            DeactivateUnused(_playerCores, _coreCount);
            DeactivateUnused(_playerCoreOutlines, _coreCount);
            DeactivateUnused(_centreMarks, _centreCount);
            DeactivateUnused(_styledMarkers, _styledCount);
            DeactivateUnused(_styledOutlines, _styledCount);
            DeactivateUnused(_styledLabels, _styledLabelCount);
            DeactivateUnused(_labelPills, _pillCount);
        }

        private static void GatherVanillaDots()
        {
            VanillaRadarDotMask.BeginDots();
            if (ShowItemBlips) return;
            if (!CctvTargetRegistry.IsSeeded) CctvTargetRegistry.SeedExisting();
            CctvTargetRegistry.RegistrySet<GrabbableObject> items = CctvTargetRegistry.Items;
            items.Prune();
            for (int i = 0; i < items.Count; i++)
            {
                GrabbableObject item = items[i];
                if (item != null && item.radarIcon != null && item.itemProperties != null && item.itemProperties.isScrap)
                    VanillaRadarDotMask.AddDots(FindRadarDots(item.radarIcon.gameObject));
            }
        }

        /// <summary>
        /// The MapRadar-layer renderers under <paramref name="root"/>, found once per object. An object without
        /// one is looked up again next time, since a dot child can arrive after the object first shows.
        /// </summary>
        private static Renderer[] FindRadarDots(GameObject root)
        {
            int key = root.GetInstanceID();
            if (_radarDots.TryGetValue(key, out Renderer[] dots))
                return dots;
            root.GetComponentsInChildren(true, _radarDotScratch);
            int count = 0;
            for (int i = 0; i < _radarDotScratch.Count; i++)
                if (_radarDotScratch[i].gameObject.layer == MAP_RADAR_LAYER) _radarDotScratch[count++] = _radarDotScratch[i];
            if (count == 0)
            {
                _radarDotScratch.Clear();
                return System.Array.Empty<Renderer>();
            }
            dots = new Renderer[count];
            _radarDotScratch.CopyTo(0, dots, 0, count);
            _radarDotScratch.Clear();
            _radarDots[key] = dots;
            return dots;
        }

        // The station's own drone, the one enemy the CCTV radar shows without a vanilla dot.
        private static bool IsStationDrone(EnemyAI enemy)
        {
            return enemy is Y4NGZCompany.Facility.Security.Drone.SecurityDroneAI;
        }

        /// <summary>
        /// The CCTV radars' enemy rule (RadarViewRules.ShowsEnemyMarker): an enemy is drawn while one of its
        /// MapRadar renderers draws as a vanilla dot, or when it is the station's own drone.
        /// </summary>
        internal static bool ShowsEnemyMarker(EnemyAI enemy)
        {
            return RadarViewRules.ShowsEnemyMarker(HasLiveDot(enemy.gameObject), IsStationDrone(enemy));
        }

        private static bool HasLiveDot(GameObject root)
        {
            Renderer[] dots = FindRadarDots(root);
            bool live = false;
            for (int i = 0; i < dots.Length && !live; i++)
            {
                Renderer dot = dots[i];
                live = dot != null && RadarViewRules.IsLiveRadarDot(
                    dot.gameObject.layer, dot.enabled, dot.gameObject.activeInHierarchy);
            }
            return live;
        }

        /// <summary>
        /// Clamped here as well as at the bind, because a hand-edited config file
        /// can hold anything and a zero or negative scale would collapse every
        /// blip in the facility to nothing.
        /// </summary>
        private static float ResolveBlipScale()
        {
            LethalCCTVConfig config = SurveillanceBootstrap.Config;
            if (config == null || config.RadarBlipScale == null)
                return 1f;

            return Mathf.Clamp(config.RadarBlipScale.Value,
                RadarMarkerStyle.MinimumBlipScale, RadarMarkerStyle.MaximumBlipScale);
        }

        /// <summary>
        /// The cloned ManualCameraRenderer is what actually moves the map camera,
        /// on its own 4 fps schedule, so the camera can lag or precede this 6 Hz
        /// marker pass. The radar is centred on our target by construction: if the
        /// target is not near the middle of the view, the viewport maths below
        /// describes a view that does not exist yet, and every player would be
        /// pinned to an edge that is not there. Fail open to drawing in place.
        /// </summary>
        private static bool ResolveRadarViewValid()
        {
            if (_mapCamera == null || _targetObject == null)
                return false;

            Vector3 viewport = _mapCamera.WorldToViewportPoint(_targetObject.transform.position);
            return viewport.z > 0f
                   && Mathf.Abs(viewport.x - 0.5f) <= 0.25f
                   && Mathf.Abs(viewport.y - 0.5f) <= 0.25f;
        }

        /// <summary>Used counts for the player's additional facing and floor glyph meshes.</summary>
        private struct PlayerMarkerCounts
        {
            internal int Facings;
            internal int Glyphs;
        }

        /// <summary>
        /// The floor found under a static marker's source, and where the source was
        /// when it was found. A floor ray points straight down, so the hit shares the source's
        /// x and z and only its height is worth keeping.
        /// </summary>
        private struct StaticPlacement
        {
            internal Vector3 Source;
            internal bool HasFloor;
            internal float FloorY;
        }

        private static void UpdateCameraMarkers(CCTVCamera active, bool interior, ref int coneCount)
        {
            bool activeIncluded = false;
            if (_cameras != null)
            {
                for (int i = 0; i < _cameras.Count; i++)
                {
                    CCTVCamera camera = _cameras[i];
                    if (camera == null) continue;
                    if (camera == active) activeIncluded = true;
                    AddCameraMarker(camera, active, interior, ref coneCount);
                }
            }

            if (!activeIncluded)
                AddCameraMarker(active, active, interior, ref coneCount);
        }

        /// <summary>
        /// The live radar's camera-marker gate: the camera's indoor/outdoor context matches the
        /// view and it is not hidden by the floor.
        /// </summary>
        private static bool IsCameraMarkerShown(CCTVCamera camera, CCTVCamera active, bool interior,
            bool floorFiltering, int selectedFloorRank)
        {
            // A dynamic feed (drone lens) has no camera marker: the drone already shows as an enemy.
            if (camera == null || camera.IsDynamicFeed || (camera.OwningTile != null) != interior)
                return false;
            if (!floorFiltering)
                return true;
            RadarMarkerKind kind = ReferenceEquals(camera, active) ? RadarMarkerKind.CameraActive : RadarMarkerKind.CameraIdle;
            return RadarFloorTabs.Classify(kind, RadarOverlay.ResolveCameraFloorRank(camera), selectedFloorRank)
                != RadarFloorClass.Hidden;
        }

        private static void AddCameraMarker(CCTVCamera camera, CCTVCamera active, bool interior, ref int coneCount)
        {
            // A camera on another floor is hidden whole: glyph, ring and cone.
            if (!IsCameraMarkerShown(camera, active, interior, _floorFiltering, _selectedFloorRank))
                return;

            Vector3 markerPosition = ResolveCameraMarkerPosition(camera);
            Vector3 forward = FlattenForward(camera.transform.forward);
            bool isActive = camera == active;
            RadarMarkerKind kind = isActive ? RadarMarkerKind.CameraActive : RadarMarkerKind.CameraIdle;
            if (!DrawStyledMarker(kind, markerPosition, forward, out markerPosition, required: isActive) || !isActive)
                return;

            DrawContours(RadarMarkerStyle.RingContours, MarkerRadius(kind) * RadarMarkerStyle.ViewedCameraRingScale,
                markerPosition, Quaternion.identity, _styleMaterials[(int)kind]);
            if (camera.Cam == null || forward.sqrMagnitude <= 1e-6f)
                return;

            // The cone's two edges show what the feed sees: its real horizontal view angle and current heading,
            // so they widen with zoom-out and turn with the operator's aim. Their length is fixed in world metres.
            float halfAngle = RadarCameraSuggestion.ConeHalfAngle(camera);
            float lengthPixels = RadarViewRules.CameraConeLengthMetres / _metresPerPixel;
            Quaternion heading = Quaternion.Euler(0f, RadarViewRules.HeadingDegrees(forward.x, forward.z), 0f);
            RadarMesh edges = EnsureConeMesh(_cameraConeEdges, coneCount++, "CameraConeEdges", halfAngle, lengthPixels,
                _cameraConeEdgeMaterial);
            edges.Transform.SetPositionAndRotation(markerPosition, heading);
            edges.Transform.localScale = Vector3.one * _metresPerPixel;
        }

        private static Vector3 ResolveCameraMarkerPosition(CCTVCamera camera)
        {
            return ProjectStaticMarkerPosition(camera.transform);
        }

        /// <summary>
        /// Crew in the selected indoor/outdoor context stay visible; a teammate
        /// off the selected floor is drawn hollow rather than disappearing.
        /// </summary>
        private static void UpdatePlayerMarkers(bool interior, ref PlayerMarkerCounts counts)
        {
            StartOfRound sor = StartOfRound.Instance;
            if (sor == null || sor.allPlayerScripts == null)
                return;

            // An off-screen teammate's disc sits this far inside the picture edge, so its arrow fits.
            float edgeMargin = RadarMarkerStyle.EdgeMarginPixels(MarkerRadius(RadarMarkerKind.Player));
            for (int i = 0; i < sor.allPlayerScripts.Length; i++)
            {
                PlayerControllerB player = sor.allPlayerScripts[i];
                if (player == null || !player.isPlayerControlled || player.isPlayerDead)
                    continue;

                if (player.isInsideFactory != interior)
                    continue;

                // Outdoor blips are always on the outdoor plane. Indoors the shared
                // floor rule draws a teammate on another floor hollow, never hidden.
                float playerY = player.transform.position.y;
                bool onFloor = ResolveFloorClass(RadarMarkerKind.Player, playerY) == RadarFloorClass.Same;
                bool above = !onFloor && RadarFloorTabs.ResolveRankForWorldY(playerY) > _selectedFloorRank;
                Vector3 markerPosition = ProjectMarkerPosition(player.transform.position);
                if (!IsWithinRadarView(markerPosition, edgeMargin, out Vector3 clamped, out Vector3 edgeDirection))
                {
                    AddOffScreenPlayerMarker(player, clamped, edgeDirection, onFloor, above, ref counts);
                    continue;
                }

                if (player.mapRadarDotAnimator == null || !HasLiveDot(player.mapRadarDotAnimator.gameObject))
                    AddPlayerMarker(player, markerPosition, onFloor, above, ref counts);
            }
        }

        private static void AddPlayerMarker(PlayerControllerB player, Vector3 markerPosition,
            bool onFloor, bool above, ref PlayerMarkerCounts counts)
        {
            RadarMarkerKind kind = onFloor ? RadarMarkerKind.Player : RadarMarkerKind.PlayerOtherFloor;
            // A teammate is never dropped by the layout, so every one keeps its name pill.
            DrawStyledMarker(kind, markerPosition, ResolveRadarScreenUp(), out markerPosition, required: true);
            float radius = MarkerRadius(kind);
            DrawPlayerCore(player, markerPosition, radius, !onFloor);
            if (onFloor)
            {
                Vector3 forward = FlattenForward(player.transform.forward);
                if (forward.sqrMagnitude > 1e-6f)
                {
                    RadarMesh facing = EnsureRadarMesh(_playerFacings, counts.Facings++, "PlayerFacing",
                        _facingWedgeMesh, _playerFacingMaterial);
                    facing.Transform.position = markerPosition;
                    facing.Transform.rotation = Quaternion.LookRotation(forward, Vector3.up);
                    facing.Transform.localScale = Vector3.one * radius * _metresPerPixel;
                }
            }
            else
            {
                AddPlayerGlyph(markerPosition, above ? ResolveRadarScreenUp() : -ResolveRadarScreenUp(),
                    ResolveRadarScreenRight() * (radius * _metresPerPixel * 1.5f), ref counts);
            }
            bool highlighted = ReferenceEquals(player, _highlightedPlayer);
            if (highlighted)
                DrawPlayerHighlight(markerPosition, radius);
            QueueLabel(FormatPlayerLabel(player), markerPosition,
                onFloor ? radius * 1.55f : radius, pill: true, highlighted: highlighted);
        }

        private static void AddOffScreenPlayerMarker(PlayerControllerB player, Vector3 clampedPosition,
            Vector3 edgeDirection, bool onFloor, bool above, ref PlayerMarkerCounts counts)
        {
            RadarMarkerKind kind = onFloor ? RadarMarkerKind.Player : RadarMarkerKind.PlayerOtherFloor;
            DrawStyledMarker(kind, clampedPosition, ResolveRadarScreenUp(), out clampedPosition, required: true);
            float radius = MarkerRadius(kind);
            DrawPlayerCore(player, clampedPosition, radius, !onFloor);
            // The full-size disc stays at the edge with a crew-yellow arrow pointing at the teammate.
            DrawContours(RadarMarkerStyle.EdgeArrowContours, radius, clampedPosition,
                Quaternion.LookRotation(edgeDirection.normalized, Vector3.up), _styleMaterials[(int)RadarMarkerKind.Player]);
            if (!onFloor)
                AddPlayerGlyph(clampedPosition, above ? ResolveRadarScreenUp() : -ResolveRadarScreenUp(),
                    ResolveRadarScreenRight() * (radius * _metresPerPixel * 1.5f), ref counts);
            bool highlighted = ReferenceEquals(player, _highlightedPlayer);
            if (highlighted)
                DrawPlayerHighlight(clampedPosition, radius);
            QueueLabel(FormatPlayerLabel(player), clampedPosition,
                radius * RadarMarkerStyle.EdgeArrowContours[0].Points[0].Y, pill: true, highlighted: highlighted);
        }

        /// <summary>
        /// The health tint (or a security mark's red pulse) fills only the inner core of
        /// the yellow body. Built once per core radius; the mark pulse scales the transform.
        /// </summary>
        private static void DrawPlayerCore(PlayerControllerB player, Vector3 position, float bodyRadius, bool otherFloor)
        {
            bool marked = Y4NGZCompany.Facility.Security.SecurityMarkService.IsMarked(player);
            if (!RadarMarkerStyle.HasPlayerCore(otherFloor, marked))
                return;
            float coreRadius = RadarMarkerStyle.ResolvePlayerCoreRadius(bodyRadius, 1f);
            float pulse = marked ? Y4NGZCompany.Facility.Security.SecurityMarkService.RadarPulse(Time.unscaledTime) : 1f;
            Quaternion rotation = Quaternion.LookRotation(ResolveRadarScreenUp(), Vector3.up);
            Vector3 scale = Vector3.one * (_metresPerPixel * pulse);
            RadarContour[] disc = RadarMarkerStyle.GetContours(RadarMarkerKind.Player);
            RadarMesh edge = EnsureStyledRadarMesh(_playerCoreOutlines, _coreCount, "PlayerCoreOutline",
                disc, coreRadius, true, _styleCoreOutlineMaterial);
            edge.Transform.position = position;
            edge.Transform.rotation = rotation;
            edge.Transform.localScale = scale;
            RadarMesh core = EnsureStyledRadarMesh(_playerCores, _coreCount++, "PlayerCore",
                disc, coreRadius, false,
                ResolveCoreMaterial(RadarMarkerStyle.ResolvePlayerCoreColor(player.health, marked)));
            core.Transform.position = position;
            core.Transform.rotation = rotation;
            core.Transform.localScale = scale;
        }

        private static Material ResolveCoreMaterial(RadarColor color)
        {
            if (IsSameRgb(color, RadarMarkerStyle.Healthy)) return _styleHealthyMaterial;
            return IsSameRgb(color, RadarMarkerStyle.Hurt) ? _styleHurtMaterial : _styleCriticalMaterial;
        }

        private static bool IsSameRgb(RadarColor a, RadarColor b)
        {
            return a.R == b.R && a.G == b.G && a.B == b.B;
        }

        private static void DrawPlayerHighlight(Vector3 position, float radius)
        {
            DrawContours(RadarMarkerStyle.RingContours, radius + RadarMarkerStyle.HighlightRingGapPixels, position,
                Quaternion.identity, _styleHighlightMaterial);
        }

        private static void AddPlayerGlyph(Vector3 position, Vector3 pointDirection,
            Vector3 offset, ref PlayerMarkerCounts counts)
        {
            RadarMesh glyph = EnsureRadarMesh(_playerGlyphs, counts.Glyphs++, "PlayerGlyph",
                _floorChevronMesh, _playerGlyphMaterial);
            glyph.Transform.position = position + offset;
            glyph.Transform.rotation = pointDirection.sqrMagnitude > 1e-6f
                ? Quaternion.LookRotation(pointDirection.normalized, Vector3.up)
                : Quaternion.identity;
            glyph.Transform.localScale = Vector3.one *
                MarkerRadius(RadarMarkerKind.PlayerOtherFloor) * _metresPerPixel;
        }

        private static string FormatPlayerLabel(PlayerControllerB player)
        {
            return ShortMarkerLabel(player != null ? player.playerUsername : "PLAYER");
        }

        private static string ShortMarkerLabel(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            if (_shortLabels.TryGetValue(name, out string cached)) return cached;
            string trimmed = name.Trim();
            cached = trimmed.Length > RadarMarkerStyle.LabelMaxChars
                ? trimmed.Substring(0, RadarMarkerStyle.LabelMaxChars) : trimmed;
            _shortLabels.Add(name, cached);
            return cached;
        }

        private static void UpdateEntranceAndShipMarkers(bool interior)
        {
            if (!interior)
            {
                Transform ship = StartOfRound.Instance != null
                    ? StartOfRound.Instance.elevatorTransform : null;
                if (ship != null)
                    DrawStyledMarker(RadarMarkerKind.Ship, ProjectMarkerPosition(ship.position),
                        ResolveRadarScreenUp(), out _);
                return;
            }
            if (!CctvTargetRegistry.IsSeeded)
                CctvTargetRegistry.SeedExisting();
            CctvTargetRegistry.Entrances.Prune();
            for (int i = 0; i < CctvTargetRegistry.Entrances.Count; i++)
            {
                EntranceTeleport entrance = CctvTargetRegistry.Entrances[i];
                if (entrance == null || !entrance.gameObject.activeInHierarchy || entrance.isEntranceToBuilding)
                    continue;
                Vector3 position = entrance.entrancePoint != null
                    ? entrance.entrancePoint.position : entrance.transform.position;
                RadarMarkerKind kind = entrance.entranceId == 0
                    ? RadarMarkerKind.MainEntrance : RadarMarkerKind.FireExit;
                if (!IsOnShownFloor(kind, position.y)) continue;
                if (DrawStyledMarker(kind, ProjectMarkerPosition(position), ResolveRadarScreenUp(),
                    out Vector3 drawn))
                    QueueLabel(entrance.entranceId == 0 ? "IN" : "FE",
                        drawn, MarkerRadius(kind));
            }
        }

        /// <summary>
        /// The world direction that maps to "up" on the radar image. The map
        /// camera looks straight down, so its up vector is horizontal and label
        /// and glyph offsets can be expressed in screen terms without knowing the
        /// interior's world orientation.
        /// </summary>
        private static Vector3 ResolveRadarScreenUp()
        {
            if (_mapCamera == null)
                return Vector3.forward;

            Vector3 up = _mapCamera.transform.up;
            up.y = 0f;
            return up.sqrMagnitude > 1e-6f ? up.normalized : Vector3.forward;
        }

        private static Vector3 ResolveRadarScreenRight()
        {
            return Vector3.Cross(Vector3.up, ResolveRadarScreenUp());
        }

        /// <summary>
        /// True when the point falls inside the orthographic view, at least <paramref name="marginPixels"/>
        /// from its edge. When it does not, clampedPosition is that point pushed in to the margin, and
        /// edgeDirection points from there towards the real position.
        /// </summary>
        private static bool IsWithinRadarView(Vector3 position, float marginPixels,
            out Vector3 clampedPosition, out Vector3 edgeDirection)
        {
            clampedPosition = position;
            edgeDirection = Vector3.zero;
            if (_mapCamera == null || !_radarViewValid)
                return true;

            Vector3 viewport = _mapCamera.WorldToViewportPoint(position);
            float marginX = marginPixels / _texture.width, marginY = marginPixels / _texture.height;
            if (viewport.x >= marginX && viewport.x <= 1f - marginX &&
                viewport.y >= marginY && viewport.y <= 1f - marginY)
            {
                return true;
            }

            var clampedViewport = new Vector3(
                Mathf.Clamp(viewport.x, marginX, 1f - marginX),
                Mathf.Clamp(viewport.y, marginY, 1f - marginY),
                viewport.z);
            clampedPosition = _mapCamera.ViewportToWorldPoint(clampedViewport);
            edgeDirection = position - clampedPosition;
            edgeDirection.y = 0f;
            if (edgeDirection.sqrMagnitude <= 1e-6f)
                edgeDirection = ResolveRadarScreenUp();
            return false;
        }

        private static void UpdateEnemyMarkers(bool interior)
        {
            RoundManager round = RoundManager.Instance;
            if (round == null || round.SpawnedEnemies == null)
                return;

            for (int i = 0; i < round.SpawnedEnemies.Count; i++)
            {
                EnemyAI enemy = round.SpawnedEnemies[i];
                if (enemy == null || enemy.isEnemyDead || enemy.isInsidePlayerShip || !IsStationDrone(enemy) || HasLiveDot(enemy.gameObject))
                    continue;

                if (enemy.isOutside == interior ||
                    !IsOnShownFloor(RadarMarkerKind.Enemy, enemy.transform.position.y))
                    continue;

                DrawStyledMarker(RadarMarkerKind.Enemy, ProjectMarkerPosition(enemy.transform.position),
                    ResolveRadarScreenUp(), out _,
                    radiusMultiplier: RadarMarkerStyle.ResolveEnemyPulse(Time.unscaledTime));
            }
        }

        private static void UpdateObjectiveMarkers()
        {
            long scanStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            IReadOnlyList<ContractObjectiveProvider.MarkerSnapshot> markers = ContractObjectiveProvider.GetMarkers();
            RecordTickStep("Radar.Scan.Objectives", scanStartedAt);
            if (markers == null || markers.Count == 0)
                return;

            for (int i = 0; i < markers.Count; i++)
            {
                ContractObjectiveProvider.MarkerSnapshot objective = markers[i];
                if (!ShouldShowObjectiveOnRadar(objective) ||
                    !IsOnShownFloor(RadarMarkerKind.Objective, objective.Position.y))
                    continue;

                RadarMarkerKind kind = RadarMarkerKind.Objective;
                if (DrawStyledMarker(kind, ProjectMarkerPosition(objective.Position),
                    ResolveRadarScreenUp(), out Vector3 position,
                    objective.ColorKind == 1 ? _styleDangerMaterial : null))
                    QueueLabel(ShortMarkerLabel(objective.Label), position, MarkerRadius(kind));
            }
        }

        private static void UpdateFacilityMarkers()
        {
            long scanStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            IReadOnlyList<FacilityRadarMarkerProvider.MarkerSnapshot> fixtures = FacilityRadarMarkerProvider.GetMarkers();
            RecordTickStep("Radar.Scan.Facility", scanStartedAt);
            for (int i = 0; i < fixtures.Count; i++)
            {
                FacilityRadarMarkerProvider.MarkerSnapshot fixture = fixtures[i];
                if (fixture.Target == null)
                    continue;

                RadarMarkerKind kind = fixture.Kind == FacilityRadarMarkerProvider.MarkerKind.Mainframe
                    ? RadarMarkerKind.Mainframe
                    : fixture.Kind == FacilityRadarMarkerProvider.MarkerKind.DroneBay
                        ? RadarMarkerKind.DroneBay : RadarMarkerKind.Stash;
                if (!IsOnShownFloor(kind, fixture.Position.y))
                    continue;
                if (DrawStyledMarker(kind, ProjectStaticMarkerPosition(fixture.Target),
                    ResolveRadarScreenUp(), out Vector3 position))
                    QueueLabel(
                        RadarMarkerStyle.GetFixtureShortLabel(kind),
                        position, MarkerRadius(kind));
            }
        }

        /// <summary>
        /// Loose scrap blips. Behind their own config bool because a heavily looted
        /// interior is the case where blips become noise.
        ///
        /// Reads <see cref="CctvTargetRegistry.Items"/>, which the item and network
        /// lifecycle patches keep current on every peer, live on every tick, so an item that
        /// spawns or despawns shows on the next tick. The registry is hydrated by one scan
        /// here only if the bootstrap seed has somehow not run.
        /// </summary>
        private static bool ShowItemBlips =>
            SurveillanceBootstrap.Config?.ShowRadarItemBlips == null ||
            SurveillanceBootstrap.Config.ShowRadarItemBlips.Value;

        /// <summary>
        /// MoonContractState.GetCctvObjectiveMarkers is the component that decides what is
        /// radar-worthy — it only emits a marker for a live, unfinished objective — so the only
        /// gate here is the completion flag. Do not add a label filter; a new
        /// contract must not have to be added to a list in this file to appear.
        /// </summary>
        private static bool ShouldShowObjectiveOnRadar(ContractObjectiveProvider.MarkerSnapshot objective)
        {
            return !objective.IsComplete;
        }

        // The shared floor rule against this tick's selected tab: hidden, other floor
        // (teammates only) or shown. Nothing is filtered without a published floor set.
        private static RadarFloorClass ResolveFloorClass(RadarMarkerKind kind, float worldY)
        {
            return _floorFiltering
                ? RadarFloorTabs.Classify(kind, RadarFloorTabs.ResolveRankForWorldY(worldY), _selectedFloorRank)
                : RadarFloorClass.Same;
        }

        private static bool IsOnShownFloor(RadarMarkerKind kind, float worldY)
        {
            return ResolveFloorClass(kind, worldY) != RadarFloorClass.Hidden;
        }

        private static Vector3 ProjectMarkerPosition(Vector3 position)
        {
            if (TryProjectToFloor(position, out Vector3 floor))
                return floor + Vector3.up * MARKER_FLOOR_OFFSET_M;
            return position + Vector3.up * MARKER_FLOOR_OFFSET_M;
        }

        /// <summary>
        /// <see cref="ProjectMarkerPosition"/> for a marker whose source is fixed for
        /// the round (a camera, a facility fixture): the floor ray is cast once and its height
        /// reused until the source moves past <see cref="STATIC_PLACEMENT_TOLERANCE_M"/>. Players,
        /// enemies, objectives and items move, so they keep casting every tick.
        /// </summary>
        private static Vector3 ProjectStaticMarkerPosition(Transform source)
        {
            Vector3 position = source.position;
            int id = source.GetInstanceID();
            if (!_staticPlacements.TryGetValue(id, out StaticPlacement placement) ||
                (placement.Source - position).sqrMagnitude > STATIC_PLACEMENT_TOLERANCE_M * STATIC_PLACEMENT_TOLERANCE_M)
            {
                placement.Source = position;
                placement.HasFloor = TryProjectToFloor(position, out Vector3 floor);
                placement.FloorY = floor.y;
                _staticPlacements[id] = placement;
            }

            if (placement.HasFloor)
                position.y = placement.FloorY;
            return position + Vector3.up * MARKER_FLOOR_OFFSET_M;
        }

        /// <summary>Records the time since <paramref name="startedAt"/> as a nested
        /// LateUpdate step and returns the end timestamp, so consecutive steps chain.</summary>
        private static long RecordTickStep(string step, long startedAt)
        {
            long endedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            SurveillanceBootstrap.RecordLateUpdateNestedStep(step, endedAt - startedAt);
            return endedAt;
        }

        private static Vector3 FlattenForward(Vector3 forward)
        {
            forward.y = 0f;
            if (forward.sqrMagnitude < 1e-6f)
                return Vector3.zero;
            return forward.normalized;
        }

        private static Color StyleColor(RadarColor color)
        { return new Color32(color.R, color.G, color.B, color.A); }

        private static float MarkerRadius(RadarMarkerKind kind)
        {
            return RadarMarkerStyle.ResolveRadiusPixels(kind, _texture.width, _texture.height, _blipScale);
        }

        // A required marker (a teammate) that the layout cannot fit stays at its own point
        // instead of being dropped, so crew glyphs and name pills never disappear in a crowd.
        private static bool PlaceStyledMarker(Vector3 position, float radiusPixels, bool required, out Vector3 placed)
        {
            placed = position;
            if (_mapCamera == null) return true;
            Vector3 viewport = _mapCamera.WorldToViewportPoint(position);
            if (viewport.z <= 0f || viewport.x < 0f || viewport.x > 1f || viewport.y < 0f || viewport.y > 1f)
                return true;
            float x = viewport.x * _texture.width, y = viewport.y * _texture.height;
            if (!_markerLayout.Place(x, y, radiusPixels, _texture.width, _texture.height,
                out float px, out float py))
                return required;
            placed = position + ResolveRadarScreenRight() * ((px - x) * _metresPerPixel)
                + ResolveRadarScreenUp() * ((py - y) * _metresPerPixel);
            return true;
        }

        private static bool DrawStyledMarker(RadarMarkerKind kind, Vector3 position, Vector3 forward,
            out Vector3 placed, Material overrideMaterial = null, float radiusMultiplier = 1f, bool required = false)
        {
            float radiusPixels = MarkerRadius(kind) * radiusMultiplier;
            if (!PlaceStyledMarker(position, radiusPixels, required, out placed))
                return false;
            Quaternion rotation = Quaternion.LookRotation(
                forward.sqrMagnitude > 1e-6f ? forward : ResolveRadarScreenUp(), Vector3.up);
            DrawContours(RadarMarkerStyle.GetContours(kind), radiusPixels, placed, rotation,
                overrideMaterial != null ? overrideMaterial : _styleMaterials[(int)kind]);
            if (RadarMarkerStyle.TryGetCentreMark(kind, out RadarContour[] mark, out _))
            {
                RadarMesh centre = EnsureStyledRadarMesh(_centreMarks, _centreCount++, "CentreMark",
                    mark, radiusPixels, false, _centreMaterials[(int)kind]);
                centre.Transform.SetPositionAndRotation(placed, rotation);
                centre.Transform.localScale = Vector3.one * _metresPerPixel;
            }
            return true;
        }

        /// <summary>One styled shape: the dark under-stroke, then <paramref name="ink"/> over it.</summary>
        private static void DrawContours(RadarContour[] contours, float radiusPixels, Vector3 position,
            Quaternion rotation, Material ink)
        {
            Vector3 scale = Vector3.one * _metresPerPixel;
            RadarMesh outline = EnsureStyledRadarMesh(_styledOutlines, _styledCount, "StyledOutline",
                contours, radiusPixels, true, _styleOutlineMaterial);
            outline.Transform.SetPositionAndRotation(position, rotation);
            outline.Transform.localScale = scale;
            RadarMesh glyph = EnsureStyledRadarMesh(_styledMarkers, _styledCount++, "StyledGlyph",
                contours, radiusPixels, false, ink);
            glyph.Transform.SetPositionAndRotation(position, rotation);
            glyph.Transform.localScale = scale;
        }

        // Labels are placed by PlaceLabels once every marker of the pass is down.
        private static void QueueLabel(string text, Vector3 position, float radiusPixels,
            bool pill = false, bool highlighted = false)
        {
            if (string.IsNullOrEmpty(text)) return;
            _labelRequests.Add(new LabelRequest(text, position, radiusPixels, pill, highlighted));
        }

        /// <summary>
        /// Puts each queued label on the first side of its marker (above, below, right, left) that covers no
        /// marker and no earlier label (RadarMarkerLayout.PlaceLabel). Player names sit in dark pills.
        /// </summary>
        private static void PlaceLabels()
        {
            Vector3 right = ResolveRadarScreenRight(), up = ResolveRadarScreenUp();
            Quaternion rotation = ResolveRadarTextRotation();
            Color ink = StyleColor(RadarMarkerStyle.LabelText);
            for (int i = 0; i < _labelRequests.Count; i++)
            {
                LabelRequest request = _labelRequests[i];
                // A marker outside the picture is drawn off it, so its label is not drawn at all; a teammate's
                // marker is pinned inside the edge first.
                Vector3 viewport = _mapCamera.WorldToViewportPoint(request.Anchor);
                if (viewport.z <= 0f || viewport.x < 0f || viewport.x > 1f || viewport.y < 0f || viewport.y > 1f)
                    continue;
                RadarLabel label = EnsureLabel(_styledLabels, _styledLabelCount++, "StyledLabel", LABEL_FONT_SIZE, ink);
                if (label?.Text == null) continue;
                if (!string.Equals(label.Text.text, request.Text, System.StringComparison.Ordinal))
                {
                    label.Text.text = request.Text;
                    label.WidthPerFontSize = label.Text.preferredWidth / LABEL_FONT_SIZE;
                    RegisterLabelSubMeshes(label);
                }
                float fontPixels = request.Pill ? RadarMarkerStyle.LabelFontPixels : RadarMarkerStyle.MinorLabelFontPixels;
                float halfWidth = label.WidthPerFontSize * fontPixels * 0.5f
                    + (request.Pill ? RadarMarkerStyle.PillPaddingPixels : 0f);
                float halfHeight = (request.Pill ? RadarMarkerStyle.LabelPillPixels : fontPixels) * 0.5f;
                float anchorX = viewport.x * _texture.width, anchorY = viewport.y * _texture.height;
                _markerLayout.PlaceLabel(anchorX, anchorY, request.RadiusPixels, halfWidth, halfHeight,
                    request.Highlighted, _texture.width, _texture.height, out float centreX, out float centreY);
                Vector3 position = request.Anchor + right * ((centreX - anchorX) * _metresPerPixel)
                    + up * ((centreY - anchorY) * _metresPerPixel) + Vector3.up * 0.10f;
                label.Transform.SetPositionAndRotation(position, rotation);
                label.Transform.localScale = Vector3.one * (fontPixels * _metresPerPixel / LABEL_FONT_SIZE);
                if (!request.Pill) continue;
                RadarMesh backing = EnsureRadarMesh(_labelPills, _pillCount++, "NamePill",
                    _roundedPillMesh, _stylePillMaterial);
                // The pill mesh spans [-1, 1] on both axes of the text plane.
                backing.Transform.SetPositionAndRotation(position - Vector3.up * 0.015f, rotation);
                backing.Transform.localScale = new Vector3(halfWidth * _metresPerPixel, halfHeight * _metresPerPixel, 1f);
            }
        }

        // A glyph from a fallback font gets its own child renderer with TMP's copy of the font material; build the
        // mesh now so a new child joins the dot mask before any camera can draw it, and draws at the label's queue.
        private static void RegisterLabelSubMeshes(RadarLabel label)
        {
            label.Text.ForceMeshUpdate();
            Transform transform = label.Transform;
            for (int i = 0; i < transform.childCount; i++)
            {
                Renderer renderer = transform.GetChild(i).GetComponent<Renderer>();
                if (renderer == null) continue;
                // Only TMP's runtime copies (DontSave) are this label's; a sprite or font asset's own material is
                // shared with other text and keeps its queue.
                Material material = renderer.sharedMaterial;
                if (material != null && (material.hideFlags & HideFlags.DontSave) == HideFlags.DontSave)
                    material.renderQueue = label.FontMaterial.renderQueue;
                if (i >= label.RegisteredChildren)
                    VanillaRadarDotMask.AddMarker(renderer);
            }
            label.RegisteredChildren = transform.childCount;
        }

        private static RadarMesh EnsureStyledRadarMesh(List<RadarMesh> pool, int index, string name,
            RadarContour[] contours, float radiusPixels, bool outline, Material material)
        {
            RadarMesh marker = EnsureOwnedMesh(pool, index, name, material);
            if (!ReferenceEquals(marker.StyleContours, contours) || marker.StyleRadius != radiusPixels)
            {
                BuildStyleMesh(marker.StyleVertices, marker.StyleTriangles, contours, radiusPixels, outline);
                marker.CommitStyleMesh();
                marker.StyleContours = contours;
                marker.StyleRadius = radiusPixels;
            }
            return marker;
        }

        // Rebuilt only when the camera's view angle or the zoom changes the cone.
        private static RadarMesh EnsureConeMesh(List<RadarMesh> pool, int index, string name,
            float halfAngleDegrees, float lengthPixels, Material material)
        {
            RadarMesh cone = EnsureOwnedMesh(pool, index, name, material);
            if (Mathf.Abs(cone.StyleAngle - halfAngleDegrees) > 0.1f || Mathf.Abs(cone.StyleRadius - lengthPixels) > 0.5f)
            {
                BuildConeMesh(cone.StyleVertices, cone.StyleTriangles, halfAngleDegrees, lengthPixels);
                cone.CommitStyleMesh();
                cone.StyleAngle = halfAngleDegrees;
                cone.StyleRadius = lengthPixels;
            }
            return cone;
        }

        // A pooled marker whose mesh it owns and rebuilds in place.
        private static RadarMesh EnsureOwnedMesh(List<RadarMesh> pool, int index, string name, Material material)
        {
            RadarMesh marker = EnsureRadarMesh(pool, index, name, null, material);
            if (marker.StyleMesh == null)
            {
                marker.StyleMesh = new Mesh { name = "LethalCCTV_Style_" + name + "_" + index };
                marker.StyleMesh.MarkDynamic();
                marker.StyleVertices = new List<Vector3>(256);
                marker.StyleTriangles = new List<int>(768);
            }
            if (marker.Filter.sharedMesh != marker.StyleMesh)
                marker.Filter.sharedMesh = marker.StyleMesh;
            return marker;
        }

        // The suggested camera's cone in pixels on the map plane, pointing along +Z: its two straight edges.
        private static void BuildConeMesh(List<Vector3> vertices, List<int> triangles,
            float halfAngleDegrees, float lengthPixels)
        {
            vertices.Clear();
            triangles.Clear();
            float half = halfAngleDegrees * Mathf.Deg2Rad;
            for (int side = -1; side <= 1; side += 2)
            {
                float angle = side * half;
                var tip = new Vector3(Mathf.Sin(angle) * lengthPixels, 0f, Mathf.Cos(angle) * lengthPixels);
                Vector3 normal = new Vector3(Mathf.Cos(angle), 0f, -Mathf.Sin(angle)) * (CAMERA_CONE_EDGE_PIXELS * 0.5f);
                int start = vertices.Count;
                vertices.Add(normal);
                vertices.Add(-normal);
                vertices.Add(tip - normal);
                vertices.Add(tip + normal);
                AddStyleTriangle(triangles, start, start + 1, start + 2);
                AddStyleTriangle(triangles, start, start + 2, start + 3);
            }
        }

        private static void BuildStyleMesh(List<Vector3> vertices, List<int> triangles,
            RadarContour[] contours, float radiusPixels, bool outline)
        {
            vertices.Clear();
            triangles.Clear();
            for (int c = 0; c < contours.Length; c++)
            {
                RadarContour contour = contours[c];
                RadarPoint[] points = contour.Points;
                if (contour.Mode == RadarContourMode.Fill)
                {
                    int start = vertices.Count;
                    for (int i = 0; i < points.Length; i++)
                        vertices.Add(new Vector3(points[i].X * radiusPixels, 0f, points[i].Y * radiusPixels));
                    for (int i = 1; i < points.Length - 1; i++)
                        AddStyleTriangle(triangles, start, start + i, start + i + 1);
                    if (!outline) continue;
                }

                float halfWidth = contour.Mode == RadarContourMode.Fill
                    ? RadarMarkerStyle.OutlinePixels
                    : RadarMarkerStyle.StrokePixels * 0.5f +
                        (outline ? RadarMarkerStyle.OutlinePixels : 0f);
                // Both under-stroke and filled outlines are pixel-distance offsets
                // from the contour, not a radial scale of a six-pixel template.
                int segments = contour.Closed ? points.Length : points.Length - 1;
                for (int i = 0; i < segments; i++)
                {
                    RadarPoint a = points[i], b = points[(i + 1) % points.Length];
                    float dx = b.X - a.X, dy = b.Y - a.Y;
                    float length = Mathf.Sqrt(dx * dx + dy * dy);
                    if (length < 1e-5f) continue;
                    float nx = -dy / length * halfWidth, ny = dx / length * halfWidth;
                    int start = vertices.Count;
                    vertices.Add(new Vector3(a.X * radiusPixels + nx, 0f, a.Y * radiusPixels + ny));
                    vertices.Add(new Vector3(a.X * radiusPixels - nx, 0f, a.Y * radiusPixels - ny));
                    vertices.Add(new Vector3(b.X * radiusPixels - nx, 0f, b.Y * radiusPixels - ny));
                    vertices.Add(new Vector3(b.X * radiusPixels + nx, 0f, b.Y * radiusPixels + ny));
                    AddStyleTriangle(triangles, start, start + 1, start + 2);
                    AddStyleTriangle(triangles, start, start + 2, start + 3);
                }
                // Round joins close the gaps between segment quads without
                // letting their width grow with the marker's radius or pulse.
                for (int i = 0; i < points.Length; i++)
                    AddStyleDisc(vertices, triangles, points[i], radiusPixels, halfWidth);
            }
        }

        private static void AddStyleDisc(List<Vector3> vertices, List<int> triangles,
            RadarPoint point, float radiusPixels, float halfWidth)
        {
            const int segments = 12;
            int center = vertices.Count;
            float x = point.X * radiusPixels, y = point.Y * radiusPixels;
            vertices.Add(new Vector3(x, 0f, y));
            for (int i = 0; i < segments; i++)
            {
                float angle = i * Mathf.PI * 2f / segments;
                vertices.Add(new Vector3(x + Mathf.Cos(angle) * halfWidth, 0f,
                    y + Mathf.Sin(angle) * halfWidth));
            }
            for (int i = 0; i < segments; i++)
                AddStyleTriangle(triangles, center, center + 1 + i, center + 1 + (i + 1) % segments);
        }

        private static void AddStyleTriangle(List<int> triangles, int a, int b, int c)
        {
            triangles.Add(a); triangles.Add(b); triangles.Add(c);
            triangles.Add(a); triangles.Add(c); triangles.Add(b);
        }

        private static Mesh BuildFloorChevronMesh()
        {
            RadarPoint[] points = RadarMarkerStyle.FloorChevron;
            const float halfWidth = 0.12f;
            var vertices = new Vector3[8];
            var triangles = new int[24];
            for (int i = 0; i < 2; i++)
            {
                float dx = points[i + 1].X - points[i].X;
                float dy = points[i + 1].Y - points[i].Y;
                float length = Mathf.Sqrt(dx * dx + dy * dy);
                float nx = -dy / length * halfWidth, ny = dx / length * halfWidth;
                int j = i * 4, t = i * 12;
                vertices[j] = new Vector3(points[i].X + nx, 0f, points[i].Y + ny);
                vertices[j + 1] = new Vector3(points[i].X - nx, 0f, points[i].Y - ny);
                vertices[j + 2] = new Vector3(points[i + 1].X - nx, 0f, points[i + 1].Y - ny);
                vertices[j + 3] = new Vector3(points[i + 1].X + nx, 0f, points[i + 1].Y + ny);
                triangles[t] = j; triangles[t + 1] = j + 1; triangles[t + 2] = j + 2;
                triangles[t + 3] = j; triangles[t + 4] = j + 2; triangles[t + 5] = j + 3;
                triangles[t + 6] = j; triangles[t + 7] = j + 2; triangles[t + 8] = j + 1;
                triangles[t + 9] = j; triangles[t + 10] = j + 3; triangles[t + 11] = j + 2;
            }
            return CreateFlatMesh("LethalCCTV_RadarFloorChevron", vertices, triangles);
        }

        private static Mesh BuildPillMesh()
        {
            // Four rounded corners; mesh lives in TMP's local XY plane.
            var vertices = new Vector3[17];
            var triangles = new int[96];
            for (int i = 0; i < 16; i++)
            {
                float angle = i * Mathf.PI / 8f;
                float x = Mathf.Cos(angle), y = Mathf.Sin(angle);
                vertices[i + 1] = new Vector3(Mathf.Sign(x) * 0.62f + x * 0.38f,
                    Mathf.Sign(y) * 0.62f + y * 0.38f, 0f);
                int t = i * 6, next = (i + 1) % 16 + 1;
                triangles[t] = 0; triangles[t + 1] = i + 1; triangles[t + 2] = next;
                triangles[t + 3] = 0; triangles[t + 4] = next; triangles[t + 5] = i + 1;
            }
            return CreateFlatMesh("LethalCCTV_RadarNamePill", vertices, triangles);
        }

        private static RadarMesh EnsureRadarMesh(
            List<RadarMesh> pool,
            int index,
            string name,
            Mesh mesh,
            Material material)
        {
            while (pool.Count <= index)
                pool.Add(CreateRadarMesh(name + "_" + pool.Count.ToString("D2")));

            RadarMesh marker = pool[index];
            if (marker == null || marker.GameObject == null)
            {
                if (marker != null && marker.StyleMesh != null)
                    UnityEngine.Object.Destroy(marker.StyleMesh);
                marker = CreateRadarMesh(name + "_" + index.ToString("D2"));
                pool[index] = marker;
            }

            marker.GameObject.SetActive(true);
            if (mesh != null && marker.Filter.sharedMesh != mesh)
                marker.Filter.sharedMesh = mesh;
            marker.Renderer.sharedMaterial = material;
            return marker;
        }

        private static RadarMesh CreateRadarMesh(string name)
        {
            var go = new GameObject("LethalCCTV_Radar_" + name);
            if (_markerRoot != null)
                go.transform.SetParent(_markerRoot.transform, worldPositionStays: false);
            SetLayerRecursively(go, MAP_RADAR_LAYER);

            var filter = go.AddComponent<MeshFilter>();
            var renderer = go.AddComponent<MeshRenderer>();
            renderer.shadowCastingMode = ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.lightProbeUsage = LightProbeUsage.Off;
            renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
            VanillaRadarDotMask.AddMarker(renderer);
            return new RadarMesh(go, filter, renderer);
        }


        private static RadarLabel EnsureLabel(
            List<RadarLabel> pool,
            int index,
            string name,
            float fontSize,
            Color color)
        {
            while (pool.Count <= index)
                pool.Add(CreateRadarLabel(name, pool.Count, fontSize, color));

            RadarLabel label = pool[index];
            if (label == null || label.GameObject == null)
            {
                DestroyLabelMaterial(label);
                label = CreateRadarLabel(name, index, fontSize, color);
                pool[index] = label;
            }

            label.GameObject.SetActive(true);
            return label;
        }

        private static RadarLabel CreateRadarLabel(string name, int index, float fontSize, Color color)
        {
            var go = new GameObject("LethalCCTV_Radar_" + name + "_" + index.ToString("D2"));
            if (_markerRoot != null)
                go.transform.SetParent(_markerRoot.transform, worldPositionStays: false);
            SetLayerRecursively(go, MAP_RADAR_LAYER);

            TextMeshPro text = go.AddComponent<TextMeshPro>();
            text.alignment = TextAlignmentOptions.Center;
            text.enableWordWrapping = false;
            text.fontSize = fontSize;
            text.fontStyle = FontStyles.Bold;
            text.overflowMode = TextOverflowModes.Overflow;
            text.enableCulling = false;
            text.text = string.Empty;
            text.color = color;
            text.rectTransform.sizeDelta = new Vector2(4.4f, 1.1f);
            // Orthographic mode makes the font size world units, which the label's scale assumes; otherwise TMP
            // draws a 3D label at a tenth of that size.
            text.isOrthographic = true;
            TryAssignHudFont(text);
            // TMP makes this label its own font material and never destroys it; DestroyLabelMaterial does.
            Material fontMaterial = text.fontMaterial;
            // The label draws over its pill and every marker.
            fontMaterial.renderQueue = RadarViewRules.MarkerRenderQueue(RadarViewRules.LabelSortOffset);

            MeshRenderer renderer = go.GetComponent<MeshRenderer>();
            if (renderer != null)
            {
                renderer.shadowCastingMode = ShadowCastingMode.Off;
                renderer.receiveShadows = false;
                renderer.lightProbeUsage = LightProbeUsage.Off;
                renderer.reflectionProbeUsage = ReflectionProbeUsage.Off;
                VanillaRadarDotMask.AddMarker(renderer);
            }

            return new RadarLabel(go, text, renderer, fontMaterial);
        }

        private static void DestroyLabelMaterial(RadarLabel label)
        {
            if (label?.FontMaterial != null)
                UnityEngine.Object.Destroy(label.FontMaterial);
        }


        // TMP text reads left to right when seen along its own forward, so labels face the way the map camera looks.
        private static Quaternion ResolveRadarTextRotation()
        {
            return Quaternion.LookRotation(_mapCamera.transform.forward, _mapCamera.transform.up);
        }

        private static void DeactivateUnused(List<RadarMesh> pool, int used)
        {
            for (int i = used; i < pool.Count; i++)
            {
                RadarMesh marker = pool[i];
                if (marker != null && marker.GameObject != null)
                    marker.GameObject.SetActive(false);
            }
        }

        private static void DeactivateUnused(List<RadarLabel> pool, int used)
        {
            for (int i = used; i < pool.Count; i++)
            {
                RadarLabel label = pool[i];
                if (label != null && label.GameObject != null)
                    label.GameObject.SetActive(false);
            }
        }

        private static void HideAllMarkers()
        {
            _markersNeedHide = false;
            DeactivateUnused(_cameraConeEdges, 0);
            DeactivateUnused(_playerFacings, 0);
            DeactivateUnused(_playerGlyphs, 0);
            DeactivateUnused(_playerCores, 0);
            DeactivateUnused(_playerCoreOutlines, 0);
            DeactivateUnused(_centreMarks, 0);
            DeactivateUnused(_styledMarkers, 0);
            DeactivateUnused(_styledOutlines, 0);
            DeactivateUnused(_styledLabels, 0);
            DeactivateUnused(_labelPills, 0);
        }

        private static bool EnsureMarkerAssets()
        {
            RadarColor camera = RadarMarkerStyle.GetColor(RadarMarkerKind.CameraActive);
            _cameraConeEdgeMaterial = _cameraConeEdgeMaterial ?? CreateRadarMaterial(
                "LethalCCTV_RadarCameraConeEdge",
                new Color32(camera.R, camera.G, camera.B, CAMERA_CONE_EDGE_ALPHA), true, -3);
            _playerFacingMaterial = _playerFacingMaterial ?? CreateRadarMaterial(
                "LethalCCTV_RadarPlayerFacing", StyleColor(RadarMarkerStyle.Facing), true, -3);
            // The other-floor chevron draws above the crew core (queue +2).
            _playerGlyphMaterial = _playerGlyphMaterial ?? CreateRadarMaterial(
                "LethalCCTV_RadarPlayerGlyph", StyleColor(RadarMarkerStyle.OtherFloor), true, 3);
            return EnsureStyleAssets()
                && _cameraConeEdgeMaterial != null
                && _playerFacingMaterial != null && _playerGlyphMaterial != null;
        }

        private static bool EnsureStyleAssets()
        {
            for (int i = 0; i < _styleMaterials.Length; i++)
            {
                RadarMarkerKind kind = (RadarMarkerKind)i;
                _styleMaterials[i] = _styleMaterials[i] ?? CreateRadarMaterial(
                    "LethalCCTV_Styled_" + kind, StyleColor(RadarMarkerStyle.GetColor(kind)), true);
                if (_styleMaterials[i] == null)
                    return false;
            }
            // A centre mark draws over its disc (queue 0).
            for (int i = 0; i < _centreMaterials.Length; i++)
            {
                if (_centreMaterials[i] != null ||
                    !RadarMarkerStyle.TryGetCentreMark((RadarMarkerKind)i, out _, out RadarColor mark))
                    continue;
                _centreMaterials[i] = CreateRadarMaterial("LethalCCTV_StyledCentre_" + (RadarMarkerKind)i,
                    StyleColor(mark), true, 1);
                if (_centreMaterials[i] == null)
                    return false;
            }
            _styleOutlineMaterial = _styleOutlineMaterial ?? CreateRadarMaterial(
                "LethalCCTV_StyledOutline", StyleColor(RadarMarkerStyle.Outline), true, -4);
            _stylePillMaterial = _stylePillMaterial ?? CreateRadarMaterial(
                "LethalCCTV_StyledNamePill", StyleColor(RadarMarkerStyle.LabelPill), true, -2);
            _styleHighlightMaterial = _styleHighlightMaterial ?? CreateRadarMaterial(
                "LethalCCTV_StyledHighlight", StyleColor(RadarMarkerStyle.Highlight), true, 1);
            // The crew core and its dark edge draw over the yellow body (queue 0).
            _styleCoreOutlineMaterial = _styleCoreOutlineMaterial ?? CreateRadarMaterial(
                "LethalCCTV_StyledCoreOutline", StyleColor(RadarMarkerStyle.Outline), true, 1);
            _styleHealthyMaterial = _styleHealthyMaterial ?? CreateRadarMaterial(
                "LethalCCTV_StyledHealthy", StyleColor(RadarMarkerStyle.Healthy), true, 2);
            _styleHurtMaterial = _styleHurtMaterial ?? CreateRadarMaterial(
                "LethalCCTV_StyledHurt", StyleColor(RadarMarkerStyle.Hurt), true, 2);
            _styleCriticalMaterial = _styleCriticalMaterial ?? CreateRadarMaterial(
                "LethalCCTV_StyledCritical", StyleColor(RadarMarkerStyle.Critical), true, 2);
            _styleDangerMaterial = _styleDangerMaterial ?? CreateRadarMaterial(
                "LethalCCTV_StyledDanger", StyleColor(RadarMarkerStyle.Danger), true);
            _roundedPillMesh = _roundedPillMesh != null ? _roundedPillMesh : BuildPillMesh();
            _floorChevronMesh = _floorChevronMesh != null ? _floorChevronMesh : BuildFloorChevronMesh();
            if (_facingWedgeMesh == null)
            {
                RadarPoint[] points = RadarMarkerStyle.FacingWedge;
                _facingWedgeMesh = CreateFlatMesh("LethalCCTV_RadarFacingWedge",
                    new[] { new Vector3(points[0].X, 0f, points[0].Y),
                        new Vector3(points[1].X, 0f, points[1].Y),
                        new Vector3(points[2].X, 0f, points[2].Y) },
                    new[] { 0, 1, 2, 0, 2, 1 });
            }
            return _styleOutlineMaterial != null && _stylePillMaterial != null
                && _styleHighlightMaterial != null && _styleCoreOutlineMaterial != null
                && _styleHealthyMaterial != null && _styleHurtMaterial != null
                && _styleCriticalMaterial != null
                && _styleDangerMaterial != null && _roundedPillMesh != null
                && _floorChevronMesh != null && _facingWedgeMesh != null;
        }


        private static Mesh CreateFlatMesh(string name, Vector3[] vertices, int[] triangles)
        {
            var mesh = new Mesh { name = name };
            mesh.vertices = vertices;
            mesh.triangles = triangles;
            mesh.RecalculateBounds();
            return mesh;
        }

        private static Material CreateRadarMaterial(string name, Color color, bool transparent, int renderQueueOffset = 0)
        {
            Shader shader = Shader.Find("HDRP/Unlit")
                ?? Shader.Find("HDRP/Lit")
                ?? Shader.Find("Unlit/Color")
                ?? Shader.Find("Sprites/Default")
                ?? Shader.Find("Standard");
            if (shader == null)
                return null;

            var material = new Material(shader)
            {
                name = name,
                color = color,
            };

            SetColorIfExists(material, "_BaseColor", color);
            SetColorIfExists(material, "_Color", color);
            SetColorIfExists(material, "_UnlitColor", color);
            // Emission adds its colour whatever the alpha, so a translucent fill emits only its alpha's share.
            Color emissive = new Color(color.r * color.a, color.g * color.a, color.b * color.a, color.a);
            SetColorIfExists(material, "_EmissionColor", emissive);
            SetColorIfExists(material, "_EmissiveColor", emissive);
            SetColorIfExists(material, "_EmissiveColorLDR", emissive);
            SetFloatIfExists(material, "_EmissiveIntensity", 1f);
            SetFloatIfExists(material, "_UseEmissiveIntensity", 1f);
            SetFloatIfExists(material, "_DoubleSidedEnable", 1f);
            SetFloatIfExists(material, "_CullMode", (float)CullMode.Off);
            SetFloatIfExists(material, "_CullModeForward", (float)CullMode.Off);
            material.EnableKeyword("_EMISSION");
            material.EnableKeyword("_DOUBLESIDED_ON");

            if (transparent)
            {
                material.SetOverrideTag("RenderType", "Transparent");
                material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                material.EnableKeyword("_ALPHABLEND_ON");
                SetFloatIfExists(material, "_SurfaceType", 1f);
                SetFloatIfExists(material, "_BlendMode", 0f);
                SetFloatIfExists(material, "_SrcBlend", (float)BlendMode.SrcAlpha);
                SetFloatIfExists(material, "_DstBlend", (float)BlendMode.OneMinusSrcAlpha);
                SetFloatIfExists(material, "_AlphaSrcBlend", (float)BlendMode.One);
                SetFloatIfExists(material, "_AlphaDstBlend", (float)BlendMode.OneMinusSrcAlpha);
                SetFloatIfExists(material, "_ZWrite", 0f);
                SetFloatIfExists(material, "_TransparentZWrite", 0f);
                SetFloatIfExists(material, "_ZTest", (float)CompareFunction.Always);
                SetFloatIfExists(material, "_ZTestTransparent", (float)CompareFunction.Always);
                SetFloatIfExists(material, "_TransparentSortPriority", RadarViewRules.MarkerSortPriorityFor(renderQueueOffset));
                material.renderQueue = RadarViewRules.MarkerRenderQueue(renderQueueOffset);
            }
            else
            {
                material.DisableKeyword("_SURFACE_TYPE_TRANSPARENT");
                SetFloatIfExists(material, "_SurfaceType", 0f);
                SetFloatIfExists(material, "_ZWrite", 1f);
                material.renderQueue = (int)RenderQueue.Geometry + 20;
            }

            try
            {
                HDMaterial.ValidateMaterial(material);
            }
            catch (System.Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Radar marker material validation skipped for '{name}': {ex.Message}");
            }

            return material;
        }

        private static void SetColorIfExists(Material material, string propertyName, Color color)
        {
            if (material != null && material.HasProperty(propertyName))
                material.SetColor(propertyName, color);
        }

        private static void SetFloatIfExists(Material material, string propertyName, float value)
        {
            if (material != null && material.HasProperty(propertyName))
                material.SetFloat(propertyName, value);
        }

        private static bool TryProjectToFloor(Vector3 position, out Vector3 floor)
        {
            int mask = StartOfRound.Instance != null
                ? StartOfRound.Instance.collidersAndRoomMaskAndDefault
                : Physics.DefaultRaycastLayers;
            Vector3 origin = position + Vector3.up * TARGET_FLOOR_RAY_UP_M;
            if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit, TARGET_FLOOR_RAY_UP_M + TARGET_FLOOR_RAY_DOWN_M, mask, QueryTriggerInteraction.Ignore))
            {
                floor = hit.point;
                return true;
            }

            floor = position;
            return false;
        }

        private static Transform ResolveItemSystems()
        {
            GameObject itemSystems = GameObject.Find("Systems/GameSystems/ItemSystems");
            return itemSystems != null ? itemSystems.transform : null;
        }

        private static GameObject ResolveMapCameraTemplate(Transform itemSystems, ManualCameraRenderer source)
        {
            Transform byPath = itemSystems != null ? itemSystems.Find("MapCamera") : null;
            if (byPath != null) return byPath.gameObject;
            return source.mapCamera != null ? source.mapCamera.gameObject : null;
        }

        private static GameObject ResolveMapUiTemplate(Transform itemSystems)
        {
            Transform byPath = itemSystems != null ? itemSystems.Find("MapScreenUI") : null;
            if (byPath != null) return byPath.gameObject;

            GameObject byName = GameObject.Find("Systems/GameSystems/ItemSystems/MapScreenUI");
            return byName;
        }

        // Twice the vanilla map texture at the same aspect, so it shows with square pixels on the monitor.
        private static RenderTexture CreateTargetTexture(ManualCameraRenderer source)
        {
            RenderTexture sourceRt = source.cam != null ? source.cam.targetTexture : null;
            int width = RadarViewRules.PictureWidth;
            int height = RadarViewRules.PictureHeight;
            int depth = sourceRt != null ? sourceRt.depth : 16;
            RenderTextureFormat format = sourceRt != null ? sourceRt.format : RenderTextureFormat.ARGB32;
            var rt = new RenderTexture(width, height, depth, format)
            {
                name = "LethalCCTV_VanillaRadarTexture",
                useDynamicScale = false,
                autoGenerateMips = false,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
            };
            rt.Create();
            return rt;
        }

        private static LineRenderer CreateExitLine(ManualCameraRenderer source)
        {
            if (source.lineFromRadarTargetToExit != null)
            {
                LineRenderer clone = UnityEngine.Object.Instantiate(source.lineFromRadarTargetToExit, _root.transform, worldPositionStays: false);
                clone.name = "LethalCCTV_VanillaRadarExitLine";
                clone.enabled = false;
                return clone;
            }

            var go = new GameObject("LethalCCTV_VanillaRadarExitLine");
            go.transform.SetParent(_root.transform, worldPositionStays: false);
            LineRenderer line = go.AddComponent<LineRenderer>();
            line.enabled = false;
            return line;
        }

        private static GameObject CreateHiddenPlaceholder(Transform parent, string name)
        {
            var go = new GameObject("LethalCCTV_RadarPlaceholder_" + name);
            go.transform.SetParent(parent, worldPositionStays: false);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            return go;
        }

        private static T CreateHiddenComponent<T>(Transform parent, string name)
            where T : Component
        {
            var go = new GameObject("LethalCCTV_RadarPlaceholder_" + name, typeof(RectTransform), typeof(CanvasRenderer));
            go.transform.SetParent(parent, worldPositionStays: false);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;
            T component = go.AddComponent<T>();
            if (component is Graphic graphic)
            {
                graphic.enabled = false;
                graphic.raycastTarget = false;
                graphic.color = Color.clear;
            }
            return component;
        }

        private static Transform SuppressClonedStationaryMapUi(Transform uiRoot, Transform sourceStationaryUi)
        {
            HideClonedChildIfPresent(uiRoot, sourceStationaryUi != null ? sourceStationaryUi.name : "MapCameraStationaryUI");
            GameObject placeholder = CreateHiddenPlaceholder(uiRoot, "MapCameraStationaryUI");
            placeholder.name = StationaryMapUiPlaceholderName;
            placeholder.SetActive(false);
            return placeholder.transform;
        }

        private static void ValidateManualRendererReferences(ManualCameraRenderer renderer)
        {
            if (renderer == null)
                throw new System.InvalidOperationException("ManualCameraRenderer missing");
            if (renderer.cam == null || renderer.mapCamera == null)
                throw new System.InvalidOperationException("ManualCameraRenderer camera/mapCamera missing");
            if (renderer.shipArrowUI == null)
                throw new System.InvalidOperationException("ManualCameraRenderer shipArrowUI placeholder missing");
            if (renderer.shipArrowPointer == null)
                throw new System.InvalidOperationException("ManualCameraRenderer shipArrowPointer placeholder missing");
            if (renderer.shipIcon == null)
                throw new System.InvalidOperationException("ManualCameraRenderer shipIcon placeholder missing");
            if (renderer.lineFromRadarTargetToExit == null)
                throw new System.InvalidOperationException("ManualCameraRenderer exit line placeholder missing");
            if (renderer.radarTargets == null || renderer.radarTargets.Count == 0 || renderer.radarTargets[0].transform == null)
                throw new System.InvalidOperationException("ManualCameraRenderer radar target placeholder missing");
        }

        private static Transform FindDeepChild(Transform root, string name)
        {
            if (root == null || string.IsNullOrEmpty(name)) return null;
            if (root.name == name) return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform child = root.GetChild(i);
                Transform found = FindDeepChild(child, name);
                if (found != null) return found;
            }
            return null;
        }

        private static void DestroyChildIfPresent(Transform root, string name)
        {
            Transform child = FindDeepChild(root, name);
            if (child != null)
                UnityEngine.Object.Destroy(child.gameObject);
        }

        private static void HideClonedChildIfPresent(Transform root, Component sourceComponent, string fallbackName)
        {
            HideClonedChildIfPresent(root, sourceComponent != null ? sourceComponent.name : fallbackName);
        }

        private static void HideClonedChildIfPresent(Transform root, GameObject sourceObject, string fallbackName)
        {
            HideClonedChildIfPresent(root, sourceObject != null ? sourceObject.name : fallbackName);
        }

        private static void HideClonedChildIfPresent(Transform root, string name)
        {
            Transform child = FindDeepChild(root, name);
            if (child == null)
                return;

            child.gameObject.SetActive(false);
            Graphic[] graphics = child.GetComponentsInChildren<Graphic>(includeInactive: true);
            for (int i = 0; i < graphics.Length; i++)
            {
                if (graphics[i] == null) continue;
                graphics[i].enabled = false;
                graphics[i].raycastTarget = false;
            }
        }

        private static void TrySetUntagged(GameObject go)
        {
            if (go == null) return;
            go.tag = "Untagged";
        }

        private static void DisableClonedAnimators(GameObject root)
        {
            if (root == null)
                return;

            Animator[] animators = root.GetComponentsInChildren<Animator>(includeInactive: true);
            for (int i = 0; i < animators.Length; i++)
            {
                Animator animator = animators[i];
                if (animator == null)
                    continue;

                animator.cullingMode = AnimatorCullingMode.CullCompletely;
                animator.enabled = false;
            }
        }

        private static void SetLayerRecursively(GameObject go, int layer)
        {
            if (go == null) return;
            go.layer = layer;
            Transform transform = go.transform;
            for (int i = 0; i < transform.childCount; i++)
                SetLayerRecursively(transform.GetChild(i).gameObject, layer);
        }

        private static void TryAssignHudFont(TMP_Text target)
        {
            if (target == null)
                return;

            HUDManager hud = HUDManager.Instance;
            TextMeshProUGUI[] tips = hud != null ? hud.controlTipLines : null;
            if (tips != null && tips.Length > 0 && tips[0] != null && tips[0].font != null)
                target.font = tips[0].font;
        }

        private static void ShutdownPartial()
        {
            // Unbind before release. _mapCamera is a clone under _root,
            // and _root is only Destroy()ed further down (deferred to end of
            // frame), so the camera outlives the texture it targets.
            if (_mapCamera != null)
                _mapCamera.targetTexture = null;
            if (_texture != null)
            {
                _texture.Release();
                UnityEngine.Object.Destroy(_texture);
            }
            _texture = null;

            if (_root != null)
                UnityEngine.Object.Destroy(_root);
            _root = null;
            _targetObject = null;
            _markerRoot = null;
            _renderer = null;
            _mapCamera = null;
            _baseOrthographicSize = 0f;
            _originalCullingMask = 0;
            _interiorRadarChecked = false;
            _interiorHasRadarSprites = true;
            _loggedInteriorFallback = false;
            _nextTargetUpdateAt = 0f;
            _markersNeedHide = false;
            _hasRenderedLiveFrame = false;
            _initialRenderArmedFrame = -1;
            ClearMarkerPools();
        }

        private static void ClearMarkerPools()
        {
            VanillaRadarDotMask.ClearMarkers();
            DestroyStyledMeshes(_cameraConeEdges);
            _cameraConeEdges.Clear();
            _playerFacings.Clear();
            _playerGlyphs.Clear();
            DestroyStyledMeshes(_playerCores);
            DestroyStyledMeshes(_playerCoreOutlines);
            _playerCores.Clear();
            _playerCoreOutlines.Clear();
            DestroyStyledMeshes(_centreMarks);
            _centreMarks.Clear();
            // Static placement cache belongs to one level and must not survive it.
            _staticPlacements.Clear();
            _shortLabels.Clear();
            DestroyStyledMeshes(_styledMarkers);
            DestroyStyledMeshes(_styledOutlines);
            _styledMarkers.Clear();
            _styledOutlines.Clear();
            for (int i = 0; i < _styledLabels.Count; i++)
                DestroyLabelMaterial(_styledLabels[i]);
            _styledLabels.Clear();
            _labelPills.Clear();
            _labelRequests.Clear();
            _markerLayout.Clear();
            _highlightedPlayer = null;
        }

        private static void DestroyStyledMeshes(List<RadarMesh> markers)
        {
            for (int i = 0; i < markers.Count; i++)
            {
                RadarMesh marker = markers[i];
                if (marker != null && marker.StyleMesh != null)
                    UnityEngine.Object.Destroy(marker.StyleMesh);
            }
        }

        private static void DestroyMarkerResources()
        {
            DestroyMaterial(ref _cameraConeEdgeMaterial);
            DestroyMaterial(ref _playerFacingMaterial);
            DestroyMaterial(ref _playerGlyphMaterial);
            for (int i = 0; i < _styleMaterials.Length; i++)
                DestroyMaterial(ref _styleMaterials[i]);
            for (int i = 0; i < _centreMaterials.Length; i++)
                DestroyMaterial(ref _centreMaterials[i]);
            DestroyMesh(ref _facingWedgeMesh);
            DestroyMesh(ref _floorChevronMesh);
            DestroyMesh(ref _roundedPillMesh);
            DestroyMaterial(ref _styleOutlineMaterial);
            DestroyMaterial(ref _stylePillMaterial);
            DestroyMaterial(ref _styleHighlightMaterial);
            DestroyMaterial(ref _styleCoreOutlineMaterial);
            DestroyMaterial(ref _styleHealthyMaterial);
            DestroyMaterial(ref _styleHurtMaterial);
            DestroyMaterial(ref _styleCriticalMaterial);
            DestroyMaterial(ref _styleDangerMaterial);
        }

        private static void DestroyMaterial(ref Material material)
        {
            if (material == null) return;
            UnityEngine.Object.Destroy(material);
            material = null;
        }

        private static void DestroyMesh(ref Mesh mesh)
        {
            if (mesh == null) return;
            UnityEngine.Object.Destroy(mesh);
            mesh = null;
        }

        private static void LogReadyOnce()
        {
            if (_loggedReady) return;
            _loggedReady = true;
            _loggedMissing = false;
            SurveillanceBootstrap.Log?.LogInfo("[LethalCCTV] Vanilla radar feed initialized; the CCTV radar shows the cloned map camera, with the schematic as fallback.");
        }

        private static void LogMissingOnce(string reason)
        {
            if (_loggedMissing) return;
            _loggedMissing = true;
            SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Vanilla radar feed waiting: {reason}; schematic fallback remains active.");
        }

        private sealed class RadarMesh
        {
            internal readonly GameObject GameObject;
            internal readonly Transform Transform;
            internal readonly MeshFilter Filter;
            internal readonly MeshRenderer Renderer;
            internal Mesh StyleMesh;
            internal List<Vector3> StyleVertices;
            internal List<int> StyleTriangles;
            // What StyleMesh was last built from: a shape and radius, or a cone's angle and length.
            internal RadarContour[] StyleContours;
            internal float StyleRadius = -1f;
            internal float StyleAngle = -1f;

            internal RadarMesh(GameObject gameObject, MeshFilter filter, MeshRenderer renderer)
            {
                GameObject = gameObject;
                Transform = gameObject != null ? gameObject.transform : null;
                Filter = filter;
                Renderer = renderer;
            }

            internal void CommitStyleMesh()
            {
                StyleMesh.Clear();
                StyleMesh.SetVertices(StyleVertices);
                StyleMesh.SetTriangles(StyleTriangles, 0);
                StyleMesh.RecalculateBounds();
            }
        }

        private sealed class RadarLabel
        {
            internal readonly GameObject GameObject;
            internal readonly Transform Transform;
            internal readonly TextMeshPro Text;
            internal readonly MeshRenderer Renderer;
            internal readonly Material FontMaterial;
            // The width of the label's current text per unit of font size, measured when the text changes.
            internal float WidthPerFontSize;
            // Child renderers (fallback-font submeshes) already handed to the dot mask.
            internal int RegisteredChildren;

            internal RadarLabel(GameObject gameObject, TextMeshPro text, MeshRenderer renderer, Material fontMaterial)
            {
                GameObject = gameObject;
                Transform = gameObject != null ? gameObject.transform : null;
                Text = text;
                Renderer = renderer;
                FontMaterial = fontMaterial;
            }
        }

        private readonly struct LabelRequest
        {
            internal readonly string Text;
            internal readonly Vector3 Anchor;
            internal readonly float RadiusPixels;
            internal readonly bool Pill;
            internal readonly bool Highlighted;

            internal LabelRequest(string text, Vector3 anchor, float radiusPixels, bool pill, bool highlighted)
            {
                Text = text;
                Anchor = anchor;
                RadiusPixels = radiusPixels;
                Pill = pill;
                Highlighted = highlighted;
            }
        }
    }
}
