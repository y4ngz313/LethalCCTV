using System.Collections.Generic;
using DunGen;
using LethalCCTV.Api;
using Y4NGZCompany.ShipSystems.Surveillance;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>
    /// Camera assignment for the CCTV render targets. The current vanilla monitor station
    /// presents one visible feed at a time; legacy backing slots are retained only so
    /// older wall/overlay plumbing can continue to bind through slot 0.
    /// </summary>
    internal static class QuadCameraAssignment
    {
        private const int SLOT_COUNT = 4;

        // Per-camera render budget.
        // Runtime render rate comes from config; the fallback is the documented default.
        private const float DEFAULT_CAMERA_FPS = 24f;
        private const float DEFAULT_INACTIVE_CAMERA_FPS = 3f;
        private const float SEATED_STATION_CAMERA_FPS_CAP = 24f;
        private const float SEATED_STATION_INACTIVE_CAMERA_FPS_CAP = 1f;
        private const float MIN_INACTIVE_CAMERA_FPS = 0f;
        // #562 — unmanned idle rate for the single feed left on the wall.
        private const float DEFAULT_UNMANNED_IDLE_CAMERA_FPS = 3f;
        private const float MIN_UNMANNED_IDLE_CAMERA_FPS = 0f;
        private const float MAX_UNMANNED_IDLE_CAMERA_FPS = 10f;
        private const float MIN_CAMERA_FPS = 1f;
        private const float MAX_CAMERA_FPS = 30f;

        // Indoor-dungeon-scoped far clip. Unity's default is 1000m; nothing on a CCTV
        // feed needs to draw past the configured short indoor distance.
        private const float DEFAULT_CCTV_FAR_CLIP_M = 120f;
        private const float MIN_CCTV_FAR_CLIP_M = 4f;
        private const float MAX_CCTV_FAR_CLIP_M = 250f;
        private const float FLOOR_GROUP_TOLERANCE_M = 7.5f;

        // Phase 1.6b — derived from Phase 1.6 D1 diagnostic. Player gameplay camera's
        // cullingMask was 0x233B17FF, covering Default/Room/MiscLevelGeometry/Terrain/
        // MoldSpore/Enemies/Foliage/MapHazards and others (21 layers). We mirror that
        // onto CCTV cameras with two bits explicitly cleared: UI (bit 5) so the player
        // HUD doesn't appear on CCTV feeds, and HelmetVisor (bit 7) so the visor overlay
        // doesn't appear on CCTV feeds. Bit 3 (Player) is intentionally KEPT so other
        // players are visible on CCTV; first-person self-render exclusion is handled by
        // gameplayCamera-level config in vanilla LC, not by player-layer mask exclusion.
        private const int PLAYER_CAMERA_MASK = 0x233B17FF;
        private const int UI_LAYER = 5;
        private const int HELMET_VISOR_LAYER = 7;
        private const int CCTV_CULLING_MASK = PLAYER_CAMERA_MASK & ~((1 << UI_LAYER) | (1 << HELMET_VISOR_LAYER));
        // Result: 0x233B175F

        private static readonly CCTVCamera[] _boundCameras = new CCTVCamera[SLOT_COUNT];
        // #305 — SelectCameras idempotence. _boundCameras alone cannot distinguish
        // "empty slot" from "broken camera bound offline" (both bind the black RT
        // with different labels), so the last label target is tracked per slot.
        private static readonly CCTVCamera[] _lastLabelCameras = new CCTVCamera[SLOT_COUNT];
        private static bool _selectionCacheValid;
        private static long _selectionSkips;
        private static float _nextSelectionSkipReportAt;
        private static IReadOnlyList<CCTVCamera> _spawnedCameras;
        private static readonly List<CCTVCamera> _supplementaryCameras = new List<CCTVCamera>();
        private static readonly List<CCTVCamera> _pendingSupplementaryCameras = new List<CCTVCamera>();
        private static int _cachedCullingMask;
        // #1498 B5 — the cameras-ready follow-up builds the spatial page order (20.5 ms in Test 3)
        // one frame ahead of Assign. _preparedInput is the exact list Assign will order;
        // _preparedOrder its order. The next Assign consumes them, matched or not: it uses the
        // order only when its own input is element-for-element the same list, else orders afresh,
        // so the result is always the one-frame Assign's. A cameras-ready follow-up that is
        // replaced or abandoned before its Assign discards them (DiscardPreparedOrder).
        private static readonly List<CCTVCamera> _preparedInput = new List<CCTVCamera>();
        // Supplementary cameras queued only because a prepared order was waiting. Cleared when
        // that order is consumed (they drain into its Assign) or discarded (dropped with it).
        private static readonly List<CCTVCamera> _preparedWindowCameras = new List<CCTVCamera>();
        private static IReadOnlyList<CCTVCamera> _preparedOrder;
        // #1741: live dynamic feeds (RegisterDynamicFeed). The source of truth for the dynamic bucket:
        // Unassign and base Assign clear the supplementary set but not this one.
        private static readonly DynamicFeedRegistry<CCTVCamera> _dynamicFeeds = new DynamicFeedRegistry<CCTVCamera>();
        private const string DynamicPlacementSource = "dynamic";

        // Phase 1.5a — paging state. CurrentPage is zero-indexed; the indicator displays
        // it as 1-indexed. Reset to 0 on each Assign (new dungeon = new camera ordering,
        // so prior page index has no meaningful continuity).
        internal static int CurrentPage { get; private set; }
        // Assignment order includes base dungeon cameras plus drained supplementary cameras.
        internal static IReadOnlyList<CCTVCamera> AllAssignedCameras => _spawnedCameras;
        internal static int TotalCameraCount => _spawnedCameras != null ? _spawnedCameras.Count : 0;
        // One camera per page: the vanilla monitor station shows a single feed.
        internal static int TotalPages => TotalCameraCount;
        // #1525 S7b: a round's station order exists (Assign ran) or waits, prepared, for its deferred Assign.
        internal static bool HasRoundAssignment => _spawnedCameras != null || _preparedOrder != null;

        // Read-only accessor used by FocusMouselook to resolve the active slot's
        // CCTV camera (mouselook reads its tile + applies yaw/pitch offsets through
        // the holder).
        internal static CCTVCamera GetBoundCamera(int slot) =>
            (slot >= 0 && slot < SLOT_COUNT) ? _boundCameras[slot] : null;

        internal static bool IsCameraBoundToAnySlot(CCTVCamera holder)
        {
            if (holder == null) return false;
            for (int slot = 0; slot < SLOT_COUNT; slot++)
            {
                if (ReferenceEquals(_boundCameras[slot], holder))
                    return true;
            }
            return false;
        }

        internal static IReadOnlyList<CCTVCamera> OrderCamerasSpatiallyForMainframe(IReadOnlyList<CCTVCamera> source) =>
            BuildSpatialPageOrder(source, logOrder: false);

        internal static int GetFacilityCullingMask() =>
            _cachedCullingMask != 0 ? _cachedCullingMask : (_cachedCullingMask = ResolveCullingMask());

        internal static float GetFacilityFarClipPlane(CCTVCamera holder) =>
            Mathf.Max(ResolveInteriorFarClipPlane(), holder != null && holder.SafetyEnvelope != null ? holder.SafetyEnvelope.RequiredDistance : 0f);

        internal static float GetFacilityFieldOfView() =>
            SurveillanceBootstrap.Config != null
                ? Mathf.Min(SurveillanceBootstrap.Config.FieldOfView.Value, Placement.CameraPlacementSafety.VerticalFov)
                : Placement.CameraPlacementSafety.VerticalFov;

        internal static void Assign(IReadOnlyList<CCTVCamera> spawnedCameras) => Assign(spawnedCameras, null, 0);

        // keepOrder/keepPage: the order and page the operator was on before a hot dynamic-feed change; the
        // new page is that page's camera in the new order. Null keepOrder is a fresh assignment on page 0.
        private static void Assign(IReadOnlyList<CCTVCamera> spawnedCameras, IReadOnlyList<CCTVCamera> keepOrder, int keepPage)
        {
            // Clear any prior round's binds before fresh binds. Removes ordering dependency
            // on the caller — Assign is self-contained across round-to-round transitions
            // even when QuadMonitor.Spawn is idempotent (PLAN tighten #1).
            long stepStartedAt = CctvChildTiming.Start();
            Unassign();
            _supplementaryCameras.Clear();

            // Phase 1.7b — sweep the bake registration map. Cameras are tile-parented
            // and destroyed wholesale on dungeon regen, so any keys left in the map
            // from the prior round are destroyed-Unity-object references. The handler
            // null-check prevents crashes, but the entries themselves persist until
            // Shutdown without this. Belt-and-braces alongside the per-slot Unregister
            // in TearDownSlot above (which Unassign just ran).
            NightVisionBaker.ClearRegistrations();
            CctvTileCullingBypass.ClearRegistrations();
            stepStartedAt = CctvChildTiming.Record("QuadCameraAssignment.Assign.Unassign", stepStartedAt);

            if (QuadMonitor.QuadRTs == null)
            {
                SurveillanceBootstrap.Log.LogWarning("[LethalCCTV] QuadCameraAssignment.Assign: QuadRTs null — monitor not spawned, skipping.");
                return;
            }

            DrainPendingSupplementaryCameras();
            List<CCTVCamera> orderInput = BuildCombinedCameraList(spawnedCameras, _supplementaryCameras);
            _spawnedCameras = TakePreparedOrder(orderInput) ?? BuildSpatialPageOrder(orderInput);
            stepStartedAt = CctvChildTiming.Record("QuadCameraAssignment.Assign.CameraOrder", stepStartedAt, TotalCameraCount);
            RadarOverlay.SetCameras(_spawnedCameras);
            stepStartedAt = CctvChildTiming.Record("QuadCameraAssignment.Assign.RadarSetCameras", stepStartedAt);
            VanillaRadarFeed.SetCameras(_spawnedCameras);
            stepStartedAt = CctvChildTiming.Record("QuadCameraAssignment.Assign.VanillaSetCameras", stepStartedAt);
            _cachedCullingMask = ResolveCullingMask();
            stepStartedAt = CctvChildTiming.Record("QuadCameraAssignment.Assign.CullingMask", stepStartedAt);
            CurrentPage = keepOrder != null ? DynamicFeedOrder.PreservePage(keepOrder, keepPage, _spawnedCameras) : 0;

            int n = TotalCameraCount;
            if (n == 0)
            {
                SurveillanceBootstrap.Log.LogWarning("[LethalCCTV] QuadCameraAssignment.Assign: no cameras spawned; binding the visible CCTV feed to empty fallback.");
            }

            // Initial page is page 0 (or the page a hot dynamic-feed change keeps). In vanilla monitor mode only
            // slot 0 is visible; out-of-range indices map to -1 so the feed blanks cleanly.
            int[] initialIndices = ComputePageIndices(CurrentPage);
            SelectCameras(initialIndices);
            QuadMonitor.UpdatePageIndicator(CurrentPage, TotalPages);

            // Freshen the RTs promptly so a dungeon transition does not leave the
            // previous round's last frame on the wall while the throttle warms up.
            // The snapshot is a CctvRenderScheduler request (#1219 G4).
            QuadMonitor.SetPhysicalDisplayBlanked(n == 0);
            stepStartedAt = CctvChildTiming.Record("QuadCameraAssignment.Assign.VisibleBind", stepStartedAt);
            // #305 / #1478 K1 — arm the radar map raster now so it is built before the first
            // focus entry; LateUpdate pays it over the next frames in ~3 ms slices.
            RadarOverlay.BeginPrewarm();
            CctvChildTiming.Record("QuadCameraAssignment.Assign.PrewarmArm", stepStartedAt);
            if (MonitorFocus.IsFocused)
            {
                WakeRender();
            }
        }

        /// <summary>
        /// #1498 B5 — the first frame of a two-frame Assign: orders the list the next
        /// <see cref="Assign"/> of <paramref name="spawnedCameras"/> will order, as that Assign
        /// will build it (no supplementary cameras but the pending ones, drained in the same
        /// order), without touching a binding, the radar or any published state.
        /// </summary>
        internal static void PrepareAssign(IReadOnlyList<CCTVCamera> spawnedCameras)
        {
            long startedAt = CctvChildTiming.Start();
            var drained = new List<CCTVCamera>(_pendingSupplementaryCameras.Count);
            for (int i = _pendingSupplementaryCameras.Count - 1; i >= 0; i--)
            {
                CCTVCamera camera = _pendingSupplementaryCameras[i];
                if (camera != null && !drained.Contains(camera))
                    drained.Add(camera);
            }

            List<CCTVCamera> input = BuildCombinedCameraList(spawnedCameras, drained);
            _preparedInput.Clear();
            _preparedInput.AddRange(input);
            _preparedOrder = BuildSpatialPageOrder(input);
            CctvChildTiming.Record("QuadCameraAssignment.PrepareAssign.CameraOrder", startedAt, _preparedOrder.Count);
        }

        private static IReadOnlyList<CCTVCamera> TakePreparedOrder(List<CCTVCamera> input)
        {
            IReadOnlyList<CCTVCamera> prepared = _preparedOrder;
            bool matches = prepared != null && _preparedInput.Count == input.Count;
            for (int i = 0; matches && i < input.Count; i++)
                matches = ReferenceEquals(_preparedInput[i], input[i]);
            _preparedOrder = null;
            _preparedInput.Clear();
            _preparedWindowCameras.Clear();
            return matches ? prepared : null;
        }

        /// <summary>#1498 B5 — drops an order whose cameras-ready follow-up will not reach its
        /// Assign (replaced by a new cameras-ready event, abandoned as unpurchased, or stopped at
        /// teardown), and with it the supplementary cameras queued only because that order was
        /// waiting: the baseline's base Assign would have cleared them. Cameras queued before any
        /// base assignment keep their ordinary pending semantics.</summary>
        internal static void DiscardPreparedOrder()
        {
            _preparedOrder = null;
            _preparedInput.Clear();
            for (int i = 0; i < _preparedWindowCameras.Count; i++)
                _pendingSupplementaryCameras.Remove(_preparedWindowCameras[i]);
            _preparedWindowCameras.Clear();
        }

        /// <summary>
        /// Load-bearing primitive for the legacy render-target backing array. Vanilla
        /// monitor mode uses only index 0 for the single visible CCTV feed.
        /// </summary>
        internal static void SelectCameras(int[] cameraIndices)
        {
            if (cameraIndices == null || cameraIndices.Length != SLOT_COUNT)
            {
                SurveillanceBootstrap.Log.LogWarning($"[LethalCCTV] SelectCameras: expected exactly {SLOT_COUNT} indices, got {(cameraIndices != null ? cameraIndices.Length : 0)} — ignoring.");
                return;
            }
            if (QuadMonitor.QuadRTs == null || QuadMonitor.QuadMaterials == null)
            {
                SurveillanceBootstrap.Log.LogWarning("[LethalCCTV] SelectCameras: monitor not constructed — ignoring.");
                return;
            }

            // #305 — repeated same-outcome calls (OnCameraBroken re-issuing the
            // current page, zero-camera GoToPage, churn loops) previously paid a
            // full teardown/rebind per call: throttle re-attach, HDRP camera-data
            // re-add, Core OutlineEffect custom-pass re-registration, and four log
            // lines. Skip outright when every slot already holds the requested
            // outcome.
            if (_selectionCacheValid && SelectionMatchesCurrentBindings(cameraIndices))
            {
                _selectionSkips++;
                float nowTime = Time.unscaledTime;
                if (nowTime >= _nextSelectionSkipReportAt)
                {
                    _nextSelectionSkipReportAt = nowTime + 30f;
                    if (_selectionSkips > 1)
                        SurveillanceBootstrap.Log.LogInfo(
                            $"[LethalCCTV] SelectCameras: skipped {_selectionSkips} redundant rebind(s) in the last 30s.");
                    _selectionSkips = 0;
                }
                return;
            }

            int n = TotalCameraCount;
            for (int slot = 0; slot < SLOT_COUNT; slot++)
            {
                TearDownSlot(slot);

                int cameraIndex = cameraIndices[slot];
                if (cameraIndex < 0 || cameraIndex >= n)
                {
                    QuadMonitor.BindEmptyToSlot(slot);
                    QuadMonitor.UpdateCameraLabel(slot, null);
                    _lastLabelCameras[slot] = null;
                    continue;
                }

                CCTVCamera holder = _spawnedCameras[cameraIndex];
                if (holder == null || holder.Cam == null)
                {
                    SurveillanceBootstrap.Log.LogWarning($"[LethalCCTV] SelectCameras: camera index {cameraIndex} has null holder/Cam — slot {slot} bound empty.");
                    QuadMonitor.BindEmptyToSlot(slot);
                    QuadMonitor.UpdateCameraLabel(slot, null);
                    _lastLabelCameras[slot] = null;
                    continue;
                }

                if (IsFeedSignalLost(holder))
                {
                    SurveillanceBootstrap.Log.LogInfo($"[LethalCCTV] SelectCameras: camera index {cameraIndex} is {(holder.IsSecurityBroken ? "broken" : "shut down")} — slot {slot} bound offline.");
                    QuadMonitor.BindEmptyToSlot(slot);
                    QuadMonitor.UpdateCameraLabel(slot, holder);
                    _lastLabelCameras[slot] = holder;
                    continue;
                }

                BindCameraToSlot(holder, slot);
                // Spawn index, NOT slot — the CAM NN label tracks the bound camera's identity
                // (from LethalCCTVCamera_N_<tile> naming, stashed as CameraIndex at spawn).
                QuadMonitor.UpdateCameraLabel(slot, holder);
                _lastLabelCameras[slot] = holder;
            }
            _selectionCacheValid = true;

            SurveillanceBootstrap.Log.LogInfo(
                $"[LethalCCTV] SelectCameras: visible feed camera [{cameraIndices[0]}] " +
                $"(cullingMask=0x{_cachedCullingMask:X8}, farClip={ResolveInteriorFarClipPlane():F0}m).");
            RadarOverlay.UpdateHighlights();
            QuadMonitor.SetPhysicalDisplayBlanked(TotalCameraCount == 0);
        }

        /// <summary>
        /// Page jump with wrap-around. Vanilla monitor mode pages one camera per screen;
        /// legacy mode still fills the backing slot array for older display paths.
        /// </summary>
        internal static void GoToPage(int pageZeroIndexed)
        {
            int total = TotalPages;
            if (total <= 0)
            {
                // Zero-camera state — nothing meaningful to page through. Keep CurrentPage at 0
                // and re-issue an all-empty bind so the slots remain black.
                CurrentPage = 0;
                SelectCameras(new[] { -1, -1, -1, -1 });
                QuadMonitor.UpdatePageIndicator(0, 0);
                return;
            }
            int wrapped = ((pageZeroIndexed % total) + total) % total;
            CurrentPage = wrapped;
            SelectCameras(ComputePageIndices(wrapped));
            QuadMonitor.UpdatePageIndicator(CurrentPage, total);
            // Phase 1.7b — one-shot snapshot of the newly bound page so mid-focus
            // paging never shows a previously-bound camera's last baked frame on the
            // same-slot QuadRTs while waiting for the next throttle tick. Served by
            // CctvRenderScheduler (#1219 G4); Assign requests the same snapshot.
            QuadMonitor.SetPhysicalDisplayBlanked(TotalCameraCount == 0);
            if (MonitorFocus.IsFocused)
            {
                WakeRender();
            }
        }

        internal static void OnCameraBroken(CCTVCamera camera)
        {
            if (camera == null) return;
            for (int slot = 0; slot < SLOT_COUNT; slot++)
            {
                if (ReferenceEquals(_boundCameras[slot], camera))
                {
                    GoToPage(CurrentPage);
                    return;
                }
            }
        }

        /// <summary>
        /// The one test for "this camera's feed shows SIGNAL LOST instead of a picture": a broken
        /// camera, an interior facility camera while a security shutdown holds (#1741), or a moving
        /// feed its owner marked lost (<see cref="MovingCameraFeeds.SetSignalLost"/>). The slot binding
        /// and the station's signal-lost plate both read it.
        /// </summary>
        internal static bool IsFeedSignalLost(CCTVCamera camera)
        {
            return camera != null &&
                   (camera.IsSecurityBroken || Y4NGZCompany.Facility.Security.SecurityShutdownService.JamsFeed(camera) ||
                    (camera.MovingFeed != null && camera.MovingFeed.SignalLost));
        }

        /// <summary>
        /// The camera a slot shows when its feed is lost, else null. A lost feed is bound offline,
        /// so <see cref="GetBoundCamera"/> is null for it; the slot's label camera names it.
        /// </summary>
        internal static CCTVCamera GetSignalLostCamera(int slot)
        {
            if (slot < 0 || slot >= SLOT_COUNT) return null;
            CCTVCamera camera = _boundCameras[slot] != null ? _boundCameras[slot] : _lastLabelCameras[slot];
            return IsFeedSignalLost(camera) ? camera : null;
        }

        /// <summary>Whether <paramref name="slot"/> shows <paramref name="camera"/>, live or bound offline.</summary>
        internal static bool ShowsCamera(int slot, CCTVCamera camera)
        {
            return slot >= 0 && slot < SLOT_COUNT && !ReferenceEquals(camera, null) &&
                   (ReferenceEquals(_boundCameras[slot], camera) || ReferenceEquals(_lastLabelCameras[slot], camera));
        }

        /// <summary>
        /// Re-issues the current page after <see cref="IsFeedSignalLost"/> changed for a reason
        /// other than a camera breaking (a security shutdown starting or ending), so the bound slot
        /// goes offline or live with it.
        /// </summary>
        internal static void RefreshSignalLostFeeds()
        {
            if (QuadMonitor.QuadRTs == null || QuadMonitor.QuadMaterials == null || TotalPages <= 0)
                return;
            GoToPage(CurrentPage);
        }

        internal static int IndexOfCamera(CCTVCamera camera)
        {
            if (camera == null || _spawnedCameras == null) return -1;
            for (int i = 0; i < _spawnedCameras.Count; i++)
            {
                CCTVCamera candidate = _spawnedCameras[i];
                if (ReferenceEquals(candidate, camera))
                    return i;
            }
            return -1;
        }

        /// <summary>
        /// 0.0.8 — deferred wake for the render-loop call site. Sets the
        /// per-throttle pending flag on every bound camera. The throttle consumes
        /// those requests over a short stagger, outside the render loop, by
        /// flipping cam.enabled = true so HDRP renders each camera on its own
        /// pass. <see cref="WakeRender"/> is the other wake: a manual snapshot
        /// served by CctvRenderScheduler.
        /// </summary>
        internal static void RequestWakeAllSlots()
        {
            RequestWakeSlot(0, 0f);
        }

        private static void RequestWakeSlot(int slot, float delaySeconds)
        {
            if (slot < 0 || slot >= SLOT_COUNT) return;
            CCTVCamera holder = _boundCameras[slot];
            if (holder == null) return;
            Camera cam = holder.Cam;
            if (cam == null) return;
            var throttle = cam.GetComponent<CCTVCameraThrottle>();
            if (throttle != null) throttle.RequestWake(delaySeconds);
        }

        /// <summary>
        /// Requests a one-shot manual render of the visible feed (#1219 G4). The render
        /// itself runs in <see cref="CctvRenderScheduler.Pump"/> at the end of the
        /// LateUpdate pass, outside the HDRP render loop, within the global
        /// one-manual-render-per-frame budget. Callers: MonitorFocus input, Assign, GoToPage.
        /// </summary>
        internal static void WakeRender()
        {
            CctvRenderScheduler.Request(
                CctvRenderClient.FeedSnapshot,
                CctvRenderQueue.DirtyBypassMinIntervalSeconds,
                bypassCadence: true);
        }

        /// <summary>CctvRenderScheduler callback for <see cref="CctvRenderClient.FeedSnapshot"/>.</summary>
        internal static bool RenderScheduledFeedSnapshot()
        {
            // Requested only while focused; a request still pending when focus exited is stale.
            if (!MonitorFocus.IsFocused) return false;
            CCTVCamera holder = _boundCameras[0];
            if (holder == null) return false;
            Camera cam = holder.Cam;
            if (cam == null) return false;
            if (cam.targetTexture == null) return false;
            // The throttle enabled this camera for the current frame, so HDRP renders a
            // fresh frame anyway; a manual render on top would be a duplicate.
            if (cam.enabled) return false;
            CCTVCameraVisual.HidePhysicalCameraRenderersForCctv();
            try
            {
                cam.Render();
            }
            finally
            {
                CCTVCameraVisual.RestorePhysicalCameraRenderersAfterCctv();
            }
            return true;
        }

        /// <summary>
        /// #305 — true when every slot's current bound camera AND label target
        /// already equal what this cameraIndices request would produce (mirroring
        /// the branch outcomes in SelectCameras, including broken → bound-empty
        /// with an OFFLINE label). A destroyed Cam on a still-referenced holder
        /// resolves to expected-null and therefore forces the full rebind pass.
        /// </summary>
        private static bool SelectionMatchesCurrentBindings(int[] cameraIndices)
        {
            int n = TotalCameraCount;
            for (int slot = 0; slot < SLOT_COUNT; slot++)
            {
                CCTVCamera expectedBound = null;
                CCTVCamera expectedLabel = null;
                int cameraIndex = cameraIndices[slot];
                if (cameraIndex >= 0 && cameraIndex < n)
                {
                    CCTVCamera holder = _spawnedCameras[cameraIndex];
                    if (holder != null && holder.Cam != null)
                    {
                        expectedLabel = holder;
                        if (!IsFeedSignalLost(holder))
                            expectedBound = holder;
                    }
                }

                if (!ReferenceEquals(_boundCameras[slot], expectedBound)) return false;
                if (!ReferenceEquals(_lastLabelCameras[slot], expectedLabel)) return false;
            }
            return true;
        }

        internal static void Unassign()
        {
            CctvRenderScheduler.Cancel(CctvRenderClient.FeedSnapshot);
            for (int slot = 0; slot < SLOT_COUNT; slot++)
            {
                TearDownSlot(slot);
                QuadMonitor.BindEmptyToSlot(slot);
                QuadMonitor.UpdateCameraLabel(slot, null);
            }
            // #305 — these binds bypassed SelectCameras; the next call must run a
            // full pass (fresh monitor spawn may also have replaced the materials).
            _selectionCacheValid = false;
            System.Array.Clear(_lastLabelCameras, 0, SLOT_COUNT);
            // Phase 1.7b — also wipe the bake map. TearDownSlot.Unregister handled
            // each currently-bound slot's entry, but a sweep here protects against
            // any edge where the dictionary outpaced _boundCameras.
            NightVisionBaker.ClearRegistrations();
            CctvTileCullingBypass.ClearRegistrations();
            _spawnedCameras = null;
            _supplementaryCameras.Clear();
            if (CCTVTerminalUnlockable.IsPurchased())
                _pendingSupplementaryCameras.RemoveAll(camera => camera == null);
            else
                _pendingSupplementaryCameras.Clear();
            CurrentPage = 0;
            RadarOverlay.ClearCameras();
            VanillaRadarFeed.ClearCameras();
            QuadMonitor.UpdatePageIndicator(0, 0);
        }

        // A retarget alone can move a base camera into the support bucket.
        internal static void ApplySupportOrder(List<CCTVCamera> added)
        {
            ReassignKeepingPage(BuildCombinedCameraList(_spawnedCameras, added));
        }

        internal static void RegisterSupplementaryCamera(CCTVCamera camera)
        {
            if (camera == null) return;
            if (!CCTVTerminalUnlockable.IsPurchased())
            {
                _pendingSupplementaryCameras.Remove(camera);
                _supplementaryCameras.Remove(camera);
                if (camera.gameObject != null)
                    UnityEngine.Object.Destroy(camera.gameObject);
                SurveillanceBootstrap.Log?.LogInfo("[LethalCCTV] RegisterSupplementaryCamera ignored; CCTV terminal is not purchased.");
                return;
            }
            // #1498 B5 — while a prepared base assignment waits for its deferred Assign, an
            // immediate Assign here would be wiped by that base Assign (it clears the
            // supplementary set). Queue instead: the deferred Assign drains the queue into its
            // input, which no longer matches the prepared one, so it orders afresh with the camera.
            if (_spawnedCameras == null || _preparedOrder != null)
            {
                if (!_pendingSupplementaryCameras.Contains(camera))
                {
                    _pendingSupplementaryCameras.Add(camera);
                    // Queued only because of the prepared window (a base assignment exists):
                    // discarded with that order, as the baseline's base Assign would clear it.
                    if (_spawnedCameras != null)
                        _preparedWindowCameras.Add(camera);
                    SurveillanceBootstrap.Log.LogInfo(
                        $"[LethalCCTV] RegisterSupplementaryCamera queued camera='{camera.name}' until base camera assignment is ready.");
                }
                return;
            }

            if (!_supplementaryCameras.Contains(camera))
                _supplementaryCameras.Add(camera);

            ReassignKeepingPage(BuildCombinedCameraList(_spawnedCameras, _supplementaryCameras));
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] RegisterSupplementaryCamera assigned camera='{DescribeCamera(camera)}' orderIndex={IndexOfCamera(camera)} total={TotalCameraCount}.");
        }

        internal static void RemoveCamera(CCTVCamera camera)
        {
            // #1525 S7b: by reference, so a destroyed ship feed holder (Unity null) still leaves the lists.
            if (ReferenceEquals(camera, null)) return;
            _supplementaryCameras.Remove(camera);
            _pendingSupplementaryCameras.Remove(camera);
            _preparedWindowCameras.Remove(camera);
            if (_spawnedCameras == null) return;

            var remaining = new List<CCTVCamera>(_spawnedCameras.Count);
            bool assigned = false;
            for (int i = 0; i < _spawnedCameras.Count; i++)
            {
                CCTVCamera existing = _spawnedCameras[i];
                if (ReferenceEquals(existing, camera))
                {
                    assigned = true;
                    continue;
                }
                if (existing == null) continue;
                remaining.Add(existing);
            }

            // A re-Assign re-orders every page and resets the page; only a camera the order holds needs one.
            if (assigned)
                ReassignKeepingPage(remaining);
        }

        /// <summary>
        /// #1741: adds a runtime feed (a drone lens, a moving feed's camera) to the station's page order on
        /// this peer. The feed pages after the EXT and support cameras and before the ordinary interior
        /// cameras, in label order among dynamic feeds (<see cref="DynamicFeedOrder.CompareByLabel"/>), so
        /// every peer and a late joiner list them alike, labelled <paramref name="label"/>. The caller owns
        /// <paramref name="cam"/> and its GameObject: it keeps the camera disabled (the station enables and
        /// binds it to the screen's render texture while it is on screen) and keeps its FOV and near clip,
        /// which the station does not overwrite. A <see cref="CCTVCamera"/> holder is added to the camera's
        /// GameObject, carrying <paramref name="movingFeed"/> (the left-monitor style and readouts of a
        /// <see cref="MovingCameraFeeds"/> feed, null for any other); it is never in the security registry
        /// and gets no scan node, hitbox or operator rotation. Registering or disposing while the station is
        /// assigned re-orders the pages and keeps the operator on the feed they are watching (or clamps to a
        /// valid page); before an assignment the feed waits for the next one. Disposing is idempotent,
        /// removes the feed and destroys only the holder component. A null or destroyed camera, or one
        /// already registered, returns a no-op handle and logs a warning.
        /// </summary>
        internal static System.IDisposable RegisterDynamicFeed(string label, Camera cam, MovingFeedState movingFeed = null)
        {
            if (cam == null)
            {
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] RegisterDynamicFeed ignored: the camera is null or destroyed.");
                return NoopDisposable.Instance;
            }

            IReadOnlyList<CCTVCamera> live = _dynamicFeeds.Items;
            for (int i = 0; i < live.Count; i++)
            {
                if (ReferenceEquals(live[i].Cam, cam))
                {
                    SurveillanceBootstrap.Log?.LogWarning(
                        $"[LethalCCTV] RegisterDynamicFeed ignored: camera '{cam.name}' is already registered as '{live[i].ResolvedLabel}'.");
                    return NoopDisposable.Instance;
                }
            }

            string resolvedLabel = MovingFeedRules.ResolveLabel(label);
            CCTVCamera holder = cam.gameObject.AddComponent<CCTVCamera>();
            holder.CameraIndex = DynamicFeedOrder.CameraIndexFor(resolvedLabel, IsDynamicCameraIndexInUse);
            holder.DisplayLabel = resolvedLabel;
            holder.Cam = cam;
            holder.HdrpData = null;
            holder.IsDynamicFeed = true;
            // The lens gimbal is the caller's; steering the holder would turn the view away from its aim.
            holder.AllowsOperatorRotation = false;
            holder.PlacementSource = DynamicPlacementSource;
            holder.PlacementTier = DynamicPlacementSource;
            // Before the re-assign below, so the first bind already knows the feed's style.
            holder.MovingFeed = movingFeed;

            System.IDisposable handle = _dynamicFeeds.Add(holder, () => OnDynamicFeedRemoved(holder));
            // Queued like a supplementary camera while no assignment is settled (or one is prepared and its
            // deferred Assign will fold the registry in); otherwise re-ordered now, on the current feed.
            if (_spawnedCameras != null && _preparedOrder == null)
                ReassignKeepingPage(_spawnedCameras);

            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] RegisterDynamicFeed label='{resolvedLabel}' index={holder.CameraIndex} orderIndex={IndexOfCamera(holder)} total={TotalCameraCount}.");
            return handle;
        }

        private static void OnDynamicFeedRemoved(CCTVCamera holder)
        {
            // By reference, so a holder already destroyed with its camera object still leaves the order.
            if (_spawnedCameras != null)
            {
                var remaining = new List<CCTVCamera>(_spawnedCameras.Count);
                bool held = false;
                for (int i = 0; i < _spawnedCameras.Count; i++)
                {
                    CCTVCamera existing = _spawnedCameras[i];
                    if (ReferenceEquals(existing, holder))
                    {
                        held = true;
                        continue;
                    }
                    if (existing == null) continue;
                    remaining.Add(existing);
                }

                // The re-Assign tears the slot binding down before the holder goes, so the camera is
                // released (disabled, no render texture) when the caller gets it back.
                if (held)
                    ReassignKeepingPage(remaining);
            }

            if (holder != null)
                UnityEngine.Object.Destroy(holder);
            SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] RegisterDynamicFeed removed total={TotalCameraCount}.");
        }

        // Re-orders the assigned pages after a dynamic feed came or went. Assign alone resets to page 0;
        // the operator stays on the camera that was on slot 0 (else the same page, clamped).
        private static void ReassignKeepingPage(IReadOnlyList<CCTVCamera> spawnedCameras)
        {
            Assign(spawnedCameras, _spawnedCameras, CurrentPage);
        }

        private static bool IsDynamicCameraIndexInUse(int cameraIndex)
        {
            IReadOnlyList<CCTVCamera> live = _dynamicFeeds.Items;
            for (int i = 0; i < live.Count; i++)
            {
                if (live[i].CameraIndex == cameraIndex)
                    return true;
            }
            return false;
        }

        private sealed class NoopDisposable : System.IDisposable
        {
            internal static readonly NoopDisposable Instance = new NoopDisposable();
            public void Dispose() { }
        }

        /// <summary>#1525 S7b: whether the page order, its supplementary list or the pending queue holds
        /// <paramref name="camera"/>. By reference, so a destroyed holder is still found for removal.</summary>
        internal static bool HoldsCamera(CCTVCamera camera)
        {
            if (ReferenceEquals(camera, null)) return false;
            if (_spawnedCameras != null)
            {
                for (int i = 0; i < _spawnedCameras.Count; i++)
                {
                    if (ReferenceEquals(_spawnedCameras[i], camera)) return true;
                }
            }
            return ContainsReference(_supplementaryCameras, camera)
                || ContainsReference(_pendingSupplementaryCameras, camera);
        }

        private static bool ContainsReference(List<CCTVCamera> cameras, CCTVCamera camera)
        {
            for (int i = 0; i < cameras.Count; i++)
            {
                if (ReferenceEquals(cameras[i], camera)) return true;
            }
            return false;
        }

        private static void DrainPendingSupplementaryCameras()
        {
            for (int i = _pendingSupplementaryCameras.Count - 1; i >= 0; i--)
            {
                CCTVCamera camera = _pendingSupplementaryCameras[i];
                _pendingSupplementaryCameras.RemoveAt(i);
                if (camera == null) continue;
                if (!_supplementaryCameras.Contains(camera))
                    _supplementaryCameras.Add(camera);
            }
        }

        private static List<CCTVCamera> BuildCombinedCameraList(IReadOnlyList<CCTVCamera> baseCameras, List<CCTVCamera> supplementaryCameras)
        {
            int baseCount = baseCameras != null ? baseCameras.Count : 0;
            var combined = new List<CCTVCamera>(baseCount + supplementaryCameras.Count + _dynamicFeeds.Items.Count);
            if (baseCameras != null)
            {
                for (int i = 0; i < baseCameras.Count; i++)
                {
                    CCTVCamera camera = baseCameras[i];
                    if (camera != null && !combined.Contains(camera))
                        combined.Add(camera);
                }
            }

            for (int i = 0; i < supplementaryCameras.Count; i++)
            {
                CCTVCamera camera = supplementaryCameras[i];
                if (camera != null && !combined.Contains(camera))
                    combined.Add(camera);
            }

            // Dynamic feeds outlive Unassign and a base Assign (those clear only the supplementary set), so
            // every Assign and PrepareAssign folds the live ones back in; the prepared-order input match
            // therefore sees them on both sides.
            IReadOnlyList<CCTVCamera> dynamicFeeds = _dynamicFeeds.Items;
            for (int i = 0; i < dynamicFeeds.Count; i++)
            {
                CCTVCamera camera = dynamicFeeds[i];
                if (camera != null && !combined.Contains(camera))
                    combined.Add(camera);
            }

            return combined;
        }

        private static int[] ComputePageIndices(int pageZeroIndexed)
        {
            int n = TotalCameraCount;
            int[] result = new int[SLOT_COUNT];
            result[0] = pageZeroIndexed >= 0 && pageZeroIndexed < n ? pageZeroIndexed : -1;
            for (int slot = 1; slot < SLOT_COUNT; slot++)
                result[slot] = -1;
            return result;
        }

        private static IReadOnlyList<CCTVCamera> BuildSpatialPageOrder(IReadOnlyList<CCTVCamera> source, bool logOrder = true)
        {
            var supportInterior = new List<CCTVCamera>(source != null ? source.Count : 0);
            var interior = new List<CCTVCamera>(source != null ? source.Count : 0);
            var shipHull = new List<CCTVCamera>();
            var exteriorEntrance = new List<CCTVCamera>(1);
            var dynamicFeeds = new List<CCTVCamera>(_dynamicFeeds.Items.Count);
            if (source != null)
            {
                for (int i = 0; i < source.Count; i++)
                {
                    CCTVCamera camera = source[i];
                    if (camera == null) continue;
                    if (camera.IsShipHullFeed) shipHull.Add(camera);
                    else if (camera.IsExteriorEntranceFeed) exteriorEntrance.Add(camera);
                    // Before the support test: a dynamic feed's label is the caller's, and one ending in "S"
                    // would otherwise read as a support camera.
                    else if (camera.IsDynamicFeed) dynamicFeeds.Add(camera);
                    else if (IsSupportCamera(camera)) supportInterior.Add(camera);
                    else interior.Add(camera);
                }
            }
            supportInterior.Sort(CompareCameraIdentity);

            var groups = BuildFloorGroups(interior);
            var ordered = new List<CCTVCamera>(interior.Count);
            for (int i = 0; i < groups.Count; i++)
            {
                ordered.AddRange(BuildSpatialOrderWithinFloor(groups[i].Cameras));
            }

            // #1525 S7b: ship hull feeds trail the facility pages by label, then CameraIndex (derived from the
            // label), so every peer pages them alike; the floor grouping would otherwise file the ship
            // (outside, no tile) as one more floor somewhere among the dungeon's.
            shipHull.Sort(CompareByLabel);
            // #1741: the EXT feed outside the main entrance is the first page, ahead of the support cameras.
            exteriorEntrance.Sort(CompareByLabel);
            // Dynamic feeds page by label too, so peers that registered them in different orders (and a
            // late joiner) agree, and a DRONE n pages before a T05 UNIT n.
            dynamicFeeds.Sort(CompareByLabel);

            List<CCTVCamera> combined = DynamicFeedOrder.Compose(exteriorEntrance, supportInterior, dynamicFeeds, ordered, shipHull);
            if (logOrder)
                LogSpatialPageOrder(combined);
            return combined;
        }

        private static int CompareByLabel(CCTVCamera a, CCTVCamera b) =>
            DynamicFeedOrder.CompareByLabel(a.ResolvedLabel, a.CameraIndex, b.ResolvedLabel, b.CameraIndex);

        private static bool IsSupportCamera(CCTVCamera camera)
        {
            string source = camera != null ? camera.PlacementSource : null;
            if (!string.IsNullOrEmpty(source) && source.StartsWith("support", System.StringComparison.OrdinalIgnoreCase))
                return true;
            string label = camera != null ? camera.ResolvedLabel : null;
            return !string.IsNullOrEmpty(label) && label.EndsWith("S", System.StringComparison.OrdinalIgnoreCase);
        }

        internal static string BuildCameraLabel(CCTVCamera camera)
        {
            if (camera == null) return null;
            return camera.IsSecurityBroken ? camera.ResolvedLabel + " OFFLINE" : camera.ResolvedLabel;
        }

        private static List<FloorCameraGroup> BuildFloorGroups(List<CCTVCamera> cameras)
        {
            var groups = new List<FloorCameraGroup>(4);
            if (cameras == null) return groups;

            for (int i = 0; i < cameras.Count; i++)
            {
                CCTVCamera camera = cameras[i];
                if (camera == null) continue;
                float y = ResolveCameraFloorY(camera);
                int groupIndex = FindFloorGroup(groups, y);
                if (groupIndex < 0)
                {
                    groups.Add(new FloorCameraGroup(y));
                    groups.Sort((a, b) => a.FloorY.CompareTo(b.FloorY));
                    groupIndex = FindFloorGroup(groups, y);
                }
                groups[groupIndex].Cameras.Add(camera);
            }

            groups.Sort((a, b) => a.FloorY.CompareTo(b.FloorY));
            int entranceGroup = ResolveMainEntranceFloorGroupIndex(groups);
            for (int i = 0; i < groups.Count; i++)
            {
                groups[i].FloorRank = i - entranceGroup;
            }
            groups.Sort(CompareFloorCameraGroups);
            return groups;
        }

        private static int FindFloorGroup(List<FloorCameraGroup> groups, float y)
        {
            for (int i = 0; i < groups.Count; i++)
            {
                if (Mathf.Abs(groups[i].FloorY - y) <= FLOOR_GROUP_TOLERANCE_M)
                    return i;
            }
            return -1;
        }

        private static int ResolveMainEntranceFloorGroupIndex(List<FloorCameraGroup> groups)
        {
            if (groups == null || groups.Count == 0) return 0;
            EntranceTeleport entrance = CctvTargetRegistry.FindInteriorMainEntrance();
            if (entrance == null) return 0;
            float entranceY = (entrance.entrancePoint != null ? entrance.entrancePoint : entrance.transform).position.y;

            int best = 0;
            float bestDiff = Mathf.Abs(groups[0].FloorY - entranceY);
            for (int i = 1; i < groups.Count; i++)
            {
                float diff = Mathf.Abs(groups[i].FloorY - entranceY);
                if (diff >= bestDiff) continue;
                best = i;
                bestDiff = diff;
            }
            return best;
        }

        private static int CompareFloorCameraGroups(FloorCameraGroup a, FloorCameraGroup b)
        {
            int ak = FloorOrderKey(a != null ? a.FloorRank : 0);
            int bk = FloorOrderKey(b != null ? b.FloorRank : 0);
            int cmp = ak.CompareTo(bk);
            if (cmp != 0) return cmp;
            float ay = a != null ? a.FloorY : 0f;
            float by = b != null ? b.FloorY : 0f;
            return ay.CompareTo(by);
        }

        private static int FloorOrderKey(int floorRank)
        {
            return floorRank >= 0 ? floorRank : 1000 + (-floorRank);
        }

        private static IReadOnlyList<CCTVCamera> BuildSpatialOrderWithinFloor(List<CCTVCamera> cameras)
        {
            var remaining = new List<CCTVCamera>(cameras != null ? cameras.Count : 0);
            if (cameras != null)
            {
                for (int i = 0; i < cameras.Count; i++)
                {
                    if (cameras[i] != null) remaining.Add(cameras[i]);
                }
            }

            if (remaining.Count <= 1) return remaining;

            Vector3 entrance = ResolveEntranceAnchor(remaining);
            remaining.Sort((a, b) => CompareCameraProgress(a, b, entrance));

            if (remaining.Count <= SLOT_COUNT)
                return remaining;

            var ordered = new List<CCTVCamera>(remaining.Count);
            while (remaining.Count > 0)
            {
                CCTVCamera seed = remaining[0];
                remaining.RemoveAt(0);

                var page = new List<CCTVCamera>(SLOT_COUNT) { seed };
                while (page.Count < SLOT_COUNT && remaining.Count > 0)
                {
                    int nearest = FindNearestPageMate(page, remaining, entrance);
                    page.Add(remaining[nearest]);
                    remaining.RemoveAt(nearest);
                }

                ordered.AddRange(page);
                remaining.Sort((a, b) => CompareCameraProgress(a, b, entrance));
            }

            return ordered;
        }

        private static int FindNearestPageMate(List<CCTVCamera> page, List<CCTVCamera> remaining, Vector3 entrance)
        {
            Vector3 center = Vector3.zero;
            float seedProgress = GetCameraProgress(page[0], entrance);
            for (int i = 0; i < page.Count; i++)
            {
                center += CameraPosition(page[i]);
            }
            center /= Mathf.Max(1, page.Count);

            int best = 0;
            float bestScore = float.PositiveInfinity;
            for (int i = 0; i < remaining.Count; i++)
            {
                CCTVCamera candidate = remaining[i];
                Vector3 pos = CameraPosition(candidate);
                float progressDelta = Mathf.Abs(GetCameraProgress(candidate, entrance) - seedProgress);
                float score =
                    (pos - center).sqrMagnitude +
                    (pos - CameraPosition(page[0])).sqrMagnitude * 0.35f +
                    progressDelta * progressDelta * 180f;

                if (score < bestScore - 0.001f ||
                    (Mathf.Abs(score - bestScore) <= 0.001f && CompareCameraIdentity(candidate, remaining[best]) < 0))
                {
                    best = i;
                    bestScore = score;
                }
            }
            return best;
        }

        private static Vector3 ResolveEntranceAnchor(List<CCTVCamera> cameras)
        {
            if (cameras == null || cameras.Count == 0) return Vector3.zero;
            CCTVCamera best = cameras[0];
            Vector3 provisionalAnchor = CameraPosition(best);
            for (int i = 1; i < cameras.Count; i++)
            {
                if (CompareCameraProgress(cameras[i], best, provisionalAnchor) < 0)
                {
                    best = cameras[i];
                    provisionalAnchor = CameraPosition(best);
                }
            }
            return CameraPosition(best);
        }

        private static int CompareCameraProgress(CCTVCamera a, CCTVCamera b, Vector3 entrance)
        {
            float ap = GetCameraProgress(a, entrance);
            float bp = GetCameraProgress(b, entrance);
            if (Mathf.Abs(ap - bp) > 0.001f) return ap.CompareTo(bp);
            return CompareCameraIdentity(a, b);
        }

        private static int CompareCameraIdentity(CCTVCamera a, CCTVCamera b)
        {
            int ai = a != null ? a.CameraIndex : int.MaxValue;
            int bi = b != null ? b.CameraIndex : int.MaxValue;
            int cmp = ai.CompareTo(bi);
            if (cmp != 0) return cmp;
            string an = a != null && a.OwningTile != null ? a.OwningTile.name : "";
            string bn = b != null && b.OwningTile != null ? b.OwningTile.name : "";
            return string.CompareOrdinal(an, bn);
        }

        private static string DescribeCamera(CCTVCamera camera)
        {
            if (camera == null) return "<null>";
            Transform transform = camera.transform;
            Vector3 pos = transform != null ? transform.position : Vector3.zero;
            return $"{camera.ResolvedLabel}#{camera.CameraIndex}@{pos.x:F1},{pos.y:F1},{pos.z:F1}";
        }

        private static float GetCameraProgress(CCTVCamera camera, Vector3 entrance)
        {
            if (camera == null) return float.PositiveInfinity;

            Tile tile = camera.OwningTile;
            float distance = Vector3.Distance(CameraPosition(camera), entrance);
            if (tile == null)
            {
                return distance * 0.05f + camera.CameraIndex * 0.001f;
            }

            TilePlacementData placement = tile.Placement;
            float pathDepth = Mathf.Max(0, placement.PathDepth);
            float branchDepth = Mathf.Max(0, placement.BranchDepth);
            float branchPenalty = placement.IsOnMainPath ? 0f : 0.35f;
            return pathDepth + branchDepth * 0.65f + branchPenalty + distance * 0.015f + camera.CameraIndex * 0.001f;
        }

        private static Vector3 CameraPosition(CCTVCamera camera)
        {
            return camera != null ? camera.transform.position : Vector3.zero;
        }

        private static float ResolveCameraFloorY(CCTVCamera camera)
        {
            if (camera == null) return 0f;
            Tile tile = camera.OwningTile;
            if (tile != null && tile.Placement != null)
            {
                Bounds local = DungeonCameraSpawner.ComputeWorldAabbLocal(tile);
                if (local.size.sqrMagnitude < 1e-6f)
                    local = tile.Placement.LocalBounds;
                if (local.size.sqrMagnitude >= 1e-6f)
                {
                    Vector3 floorPoint = new Vector3(local.center.x, local.min.y, local.center.z);
                    return (tile.Placement.Position + tile.Placement.Rotation * floorPoint).y;
                }
                return tile.Placement.Position.y;
            }
            return camera.transform.position.y;
        }

        private sealed class FloorCameraGroup
        {
            public readonly float FloorY;
            public readonly List<CCTVCamera> Cameras = new List<CCTVCamera>();
            public int FloorRank;

            public FloorCameraGroup(float floorY)
            {
                FloorY = floorY;
            }
        }

        private static void LogSpatialPageOrder(IReadOnlyList<CCTVCamera> ordered)
        {
            if (ordered == null || ordered.Count == 0)
            {
                SurveillanceBootstrap.Log.LogInfo("[LethalCCTV] Spatial page order: no cameras.");
                return;
            }

            int pages = Mathf.CeilToInt(ordered.Count / (float)SLOT_COUNT);
            for (int page = 0; page < pages; page++)
            {
                var labels = new List<string>(SLOT_COUNT);
                for (int slot = 0; slot < SLOT_COUNT; slot++)
                {
                    int index = page * SLOT_COUNT + slot;
                    if (index >= ordered.Count) break;
                    CCTVCamera camera = ordered[index];
                    labels.Add(BuildCameraLabel(camera) ?? "CAM_--");
                }
                SurveillanceBootstrap.Log.LogInfo($"[LethalCCTV] Spatial page order {page + 1}/{pages}: {string.Join(", ", labels)}");
            }
        }

        private static void TearDownSlot(int slot)
        {
            CCTVCamera holder = _boundCameras[slot];
            if (holder != null && holder.Cam != null)
            {
                // Phase 1.7b — unregister FIRST, before any state on the camera is
                // mutated, so the bake handler cannot fire on a half-torn-down camera
                // (cam.targetTexture being nulled below would otherwise sit between
                // the camera still being mapped and the dictionary entry being removed).
                // Symmetric to the BindCameraToSlot ordering: register before consumer
                // is exposed, unregister before consumer is torn down.
                NightVisionBaker.Unregister(holder.Cam);
                CctvTileCullingBypass.Unregister(holder.Cam);
                CCTVCameraVisual.UnregisterCctvFeedCamera(holder.Cam);

                var throttle = holder.Cam.GetComponent<CCTVCameraThrottle>();
                if (throttle != null)
                {
                    throttle.enabled = false;
                }
                holder.SetNightVisionFillLightActive(false);
                holder.RevertStripSet();
                holder.Cam.enabled = false;
                holder.Cam.targetTexture = null;
            }
            _boundCameras[slot] = null;
        }

        private static void BindCameraToSlot(CCTVCamera holder, int slot)
        {
            Camera cam = holder.Cam;

            // Keep HDRP's camera target separate from the composited display even
            // without the night-vision shader. The baker owns the display writes.
            cam.targetTexture = QuadMonitor.RawRTs[slot];

            // Register the camera under its slot IMMEDIATELY after targetTexture is set
            // and BEFORE BindRTToSlot below flips the wall + overlay to QuadRTs[slot].
            // Without this ordering, a render firing between the consumer flip and the
            // dictionary insert would produce a one-frame stale display (the consumers
            // would point at QuadRTs[slot] but no bake would translate the new render).
            // Symmetric to TearDownSlot's "Unregister first" discipline.
            NightVisionBaker.Register(cam, slot);

            cam.cullingMask = _cachedCullingMask;
            cam.aspect = Placement.CameraPlacementSafety.Aspect;
            if (!holder.IsDynamicFeed)
                cam.nearClipPlane = Placement.CameraPlacementSafety.FeedNearClipM;
            CCTVCameraVisual.RegisterCctvFeedCamera(cam);
            CctvTileCullingBypass.Register(cam, holder);
            cam.farClipPlane = Mathf.Max(ResolveInteriorFarClipPlane(), holder.SafetyEnvelope?.RequiredDistance ?? 0f);
            // A dynamic feed keeps the FOV its owner set (the drone lens); the per-feed config FOV is for the facility cameras.
            if (SurveillanceBootstrap.Config != null && !holder.IsDynamicFeed)
            {
                cam.fieldOfView = MonitorFocus.ResolveFeedFov(holder);
            }
            cam.clearFlags = CameraClearFlags.Color;
            cam.backgroundColor = Color.black;

            // The throttle uses the local Render Hz Per Monitor config value.
            var throttle = cam.GetComponent<CCTVCameraThrottle>();
            if (throttle == null)
            {
                throttle = cam.gameObject.AddComponent<CCTVCameraThrottle>();
            }
            throttle.enabled = true;
            throttle.Configure(cam, slot, ResolveCameraFps(), ResolveInactiveCameraFps(), ResolveUnmannedIdleCameraFps());

            // HDAdditionalCameraData is attached lazily — the spawner deliberately leaves
            // disabled cameras without it to avoid HDRP per-frame iteration leaking
            // FrameSettings into probe/volume sampling (see DungeonCameraSpawner notes).
            var hdrp = cam.GetComponent<HDAdditionalCameraData>();
            if (hdrp == null)
            {
                hdrp = cam.gameObject.AddComponent<HDAdditionalCameraData>();
            }
            hdrp.clearColorMode = HDAdditionalCameraData.ClearColorMode.Color;
            hdrp.backgroundColorHDR = Color.black;
            holder.HdrpData = hdrp;

            // FrameSettings strip — ApplyStripSet classifies the camera as a Feed in
            // Core's CameraRenderProfile, which applies the immutable CCTV strip set and
            // refuses every settings lease on it; RevertStripSet (TearDownSlot) releases
            // the profile, restoring the camera's captured baseline and ending feed
            // overlays.
            holder.ApplyStripSet();

            // Phase 1.5a: re-point the slot's material to its canonical per-slot RT, in
            // case the slot was previously bound to the empty-fallback black RT.
            QuadMonitor.BindRTToSlot(slot);

            _boundCameras[slot] = holder;
            CCTVMonitorFeedSync.ApplyObserverLens(holder, selection: true);
        }

        private static float ResolveCameraFps()
        {
            float configured = SurveillanceBootstrap.Config?.RenderHzPerMonitor?.Value ?? DEFAULT_CAMERA_FPS;
            bool seatedStation = UseSeatedStationPerformanceCap();
            float maxFps = seatedStation ? SEATED_STATION_CAMERA_FPS_CAP : MAX_CAMERA_FPS;
            return Mathf.Clamp(configured, MIN_CAMERA_FPS, maxFps);
        }

        private static float ResolveInactiveCameraFps()
        {
            float configured = SurveillanceBootstrap.Config?.InactivePaneRenderHz?.Value ?? DEFAULT_INACTIVE_CAMERA_FPS;
            if (UseSeatedStationPerformanceCap())
                configured = Mathf.Min(configured, SEATED_STATION_INACTIVE_CAMERA_FPS_CAP);
            return Mathf.Clamp(configured, MIN_INACTIVE_CAMERA_FPS, MAX_CAMERA_FPS);
        }

        // #562 — the wall keeps showing its last feed with nobody seated. Only
        // that one camera renders, so this rate is not subject to the seated
        // multi-pane budget caps; 0 restores the old freeze-on-last-frame look.
        // #1433: also CctvRenderScheduler's unfocused manual-render budget.
        internal static float ResolveUnmannedIdleCameraFps()
        {
            float configured = SurveillanceBootstrap.Config?.UnmannedIdleRenderHz?.Value ?? DEFAULT_UNMANNED_IDLE_CAMERA_FPS;
            return Mathf.Clamp(configured, MIN_UNMANNED_IDLE_CAMERA_FPS, MAX_UNMANNED_IDLE_CAMERA_FPS);
        }

        private static bool UseSeatedStationPerformanceCap()
        {
            return CCTVVanillaMonitorDisplay.IsCctvModeActive;
        }

        private static float ResolveInteriorFarClipPlane()
        {
            float configured = SurveillanceBootstrap.Config?.FarClipPlane?.Value ?? DEFAULT_CCTV_FAR_CLIP_M;
            return Mathf.Clamp(configured, MIN_CCTV_FAR_CLIP_M, MAX_CCTV_FAR_CLIP_M);
        }

        // Method retained for call-site stability; returns constant post-Phase 1.6b.
        private static int ResolveCullingMask()
        {
            int mask = CCTV_CULLING_MASK;
            mask |= LayerBit("Enemies");
            mask |= LayerBit("Enemy");
            mask |= LayerBit("PhysicsProp");
            mask |= LayerBit("Props");
            mask |= LayerBit("MapHazards");
            mask &= ~((1 << UI_LAYER) | (1 << HELMET_VISOR_LAYER));

            SurveillanceBootstrap.Log.LogInfo(
                $"[LethalCCTV] QuadCameraAssignment: applying Phase 1.6b CCTV cullingMask " +
                $"0x{mask:X8} = player 0x{PLAYER_CAMERA_MASK:X8} plus explicit enemy/prop layers & " +
                $"~(UI=bit{UI_LAYER} | HelmetVisor=bit{HELMET_VISOR_LAYER}).");
            return mask;
        }

        private static int LayerBit(string layerName)
        {
            int layer = LayerMask.NameToLayer(layerName);
            return layer >= 0 ? 1 << layer : 0;
        }
    }
}
