using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Facility.Cameras.Placement;
using Y4NGZCompany.Facility.Security;
using Y4NGZCore.Bindings;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Runtime driver for the physical Facility Mainframe post-login CAMERAS page (#2226 D5).
    /// Lazily allocates a dedicated 512x384 RenderTexture only while the CAMERAS page is active with a
    /// live facility security camera, samples at 15 FPS via snapshot targetTexture swap-and-restore so
    /// simultaneous Ship CCTV operation never flickers or loses its feed, works without purchasing the
    /// Ship CCTV upgrade, and tears down cleanly when leaving CAMERAS, exiting the Mainframe, or resetting the round.
    /// </summary>
    internal sealed class MainframeCameraFeedViewer
    {
        private static readonly HashSet<MainframeCameraFeedViewer> LiveViewers = new HashSet<MainframeCameraFeedViewer>();
        private static MainframeCameraFeedViewer _activeViewer;
        private static Camera _activeViewedUnityCamera;

        private readonly List<CCTVCamera> _cameras = new List<CCTVCamera>(24);
        private readonly List<CCTVCamera> _scratchRaw = new List<CCTVCamera>(24);
        private readonly List<CCTVCamera> _cachedUnpurchasedOrder = new List<CCTVCamera>(24);

        private GameObject _viewportRoot;
        private RawImage _feedImage;
        private RenderTexture _feedTexture;
        private CCTVCamera _preparedUnboundCamera;
        private CCTVCamera _lastRenderedCamera;
        private int _lastRevision = -1;
        private float _nextSampleAt;
        private bool _active;

        private int _cachedPassGeneration = -1;
        private int _cachedRawCount = -1;
        private CCTVCamera _cachedFirstRaw;
        private CCTVCamera _cachedLastRaw;

        private InputAction _moveAction;
        private int _lastMoveHorizontalSign;

        internal MainframeCameraFeedViewer(RectTransform screen)
        {
            LiveViewers.Add(this);
            BuildViewport(screen);
        }

        internal int CameraCount => _cameras.Count;
        internal string CurrentCameraLabel { get; private set; } = string.Empty;
        internal string CurrentCameraRoom { get; private set; } = string.Empty;
        internal bool CurrentCameraSignalLost { get; private set; }

        /// <summary>True when <paramref name="cam"/> is currently being viewed on the local Mainframe CAMERAS page.</summary>
        internal static bool IsViewedCamera(Camera cam) =>
            cam != null && ReferenceEquals(_activeViewedUnityCamera, cam);

        internal static void ResetRoundAll()
        {
            _activeViewer = null;
            _activeViewedUnityCamera = null;
            foreach (MainframeCameraFeedViewer viewer in LiveViewers)
            {
                viewer?.ResetRound();
            }
        }

        internal void RefreshCameras(MainframeTerminalFlow flow)
        {
            CCTVCamera current = flow.CameraIndex >= 0 && flow.CameraIndex < _cameras.Count
                ? _cameras[flow.CameraIndex] : null;
            RebuildCameraList();
            flow.SetCameraCount(CameraCount, current != null ? _cameras.IndexOf(current) : -1);
        }

        private void RebuildCameraList()
        {
            _cameras.Clear();
            IReadOnlyList<CCTVCamera> assigned = QuadCameraAssignment.AllAssignedCameras;
            if (assigned != null && assigned.Count > 0)
            {
                for (int i = 0; i < assigned.Count; i++)
                {
                    AddIfValidFacilityCamera(_cameras, assigned[i]);
                }

                AppendExtraSpawnedFacilityCameras(_cameras);
                return;
            }

            // Ship CCTV upgrade not purchased (or monitor not assigned yet): gather facility cameras directly
            // from DungeonCameraSpawner and CctvSecurityCameraRegistry in spatial page order.
            _scratchRaw.Clear();
            AppendExtraSpawnedFacilityCameras(_scratchRaw);
            if (_scratchRaw.Count == 0)
            {
                _cachedUnpurchasedOrder.Clear();
                _cachedRawCount = 0;
                _cachedFirstRaw = null;
                _cachedLastRaw = null;
                return;
            }

            int passGeneration = SurveillanceBootstrap.CameraSpawner != null
                ? SurveillanceBootstrap.CameraSpawner.PassGeneration
                : 0;
            CCTVCamera first = _scratchRaw[0];
            CCTVCamera last = _scratchRaw[_scratchRaw.Count - 1];
            bool cacheHit = passGeneration == _cachedPassGeneration
                            && _scratchRaw.Count == _cachedRawCount
                            && ReferenceEquals(first, _cachedFirstRaw)
                            && ReferenceEquals(last, _cachedLastRaw)
                            && AllCamerasStillValid(_cachedUnpurchasedOrder);
            if (!cacheHit)
            {
                _cachedPassGeneration = passGeneration;
                _cachedRawCount = _scratchRaw.Count;
                _cachedFirstRaw = first;
                _cachedLastRaw = last;
                _cachedUnpurchasedOrder.Clear();
                IReadOnlyList<CCTVCamera> ordered = QuadCameraAssignment.OrderCamerasSpatiallyForMainframe(_scratchRaw);
                for (int i = 0; i < ordered.Count; i++)
                {
                    AddIfValidFacilityCamera(_cachedUnpurchasedOrder, ordered[i]);
                }
            }

            _cameras.AddRange(_cachedUnpurchasedOrder);
        }

        internal void SyncSelectionInfo(int selectedIndex)
        {
            if (_cameras.Count <= 0)
            {
                CurrentCameraLabel = string.Empty;
                CurrentCameraRoom = string.Empty;
                CurrentCameraSignalLost = false;
                return;
            }

            int clamped = MainframeCameraFeedModel.ClampIndex(selectedIndex, _cameras.Count);
            CCTVCamera holder = _cameras[clamped];
            CurrentCameraLabel = holder != null ? holder.ResolvedLabel : string.Empty;
            string rawTile = holder != null && holder.OwningTile != null ? holder.OwningTile.name : null;
            CurrentCameraRoom = MainframeCameraFeedModel.FormatRoomLabel(
                rawTile,
                holder != null && holder.IsExteriorEntranceFeed);
            CurrentCameraSignalLost = IsCameraOffline(holder);
        }

        internal void Tick(bool onCamerasPage, int selectedIndex, int revision, float now)
        {
            if (!onCamerasPage)
            {
                Deactivate();
                return;
            }

            _active = true;
            SyncSelectionInfo(selectedIndex);

            if (_cameras.Count <= 0)
            {
                ClearActiveViewedCamera();
                RevertPreparedUnboundCamera();
                SetViewportVisible(false);
                ReleaseFeedTexture();
                _lastRenderedCamera = null;
                return;
            }

            int clamped = MainframeCameraFeedModel.ClampIndex(selectedIndex, _cameras.Count);
            CCTVCamera holder = _cameras[clamped];
            if (holder == null || holder.Cam == null || CurrentCameraSignalLost)
            {
                ClearActiveViewedCamera();
                RevertPreparedUnboundCamera();
                SetViewportVisible(false);
                ReleaseFeedTexture();
                _lastRenderedCamera = null;
                return;
            }

            _activeViewer = this;
            _activeViewedUnityCamera = holder.Cam;

            EnsureFeedTexture();
            if (_feedImage != null && !ReferenceEquals(_feedImage.texture, _feedTexture))
                _feedImage.texture = _feedTexture;
            SetViewportVisible(_feedTexture != null);

            bool cameraChanged = !ReferenceEquals(_lastRenderedCamera, holder) || revision != _lastRevision;
            if (!MainframeCameraFeedModel.ShouldSample(now, _nextSampleAt, cameraChanged))
                return;

            _lastRenderedCamera = holder;
            _lastRevision = revision;
            _nextSampleAt = MainframeCameraFeedModel.NextSampleTime(now);

            RenderCameraSnapshot(holder);
        }

        internal int PollHorizontalCycleDelta(Keyboard keyboard)
        {
            if (keyboard != null)
            {
                if (keyboard.leftArrowKey.wasPressedThisFrame || keyboard.aKey.wasPressedThisFrame)
                {
                    _lastMoveHorizontalSign = -1;
                    return -1;
                }

                if (keyboard.rightArrowKey.wasPressedThisFrame || keyboard.dKey.wasPressedThisFrame)
                {
                    _lastMoveHorizontalSign = 1;
                    return 1;
                }
            }

            _moveAction ??= BindingLabel.Vanilla("Move");
            if (_moveAction != null)
            {
                Vector2 move = _moveAction.ReadValue<Vector2>();
                int sign = move.x <= -0.5f ? -1 : move.x >= 0.5f ? 1 : 0;
                int prev = _lastMoveHorizontalSign;
                _lastMoveHorizontalSign = sign;
                if (sign != 0 && sign != prev)
                    return sign;
            }
            else
            {
                _lastMoveHorizontalSign = 0;
            }

            return 0;
        }

        internal void Deactivate()
        {
            if (!_active && _feedTexture == null && _preparedUnboundCamera == null &&
                (_viewportRoot == null || !_viewportRoot.activeSelf))
            {
                return;
            }

            _active = false;
            _lastRenderedCamera = null;
            _lastRevision = -1;
            _nextSampleAt = 0f;
            _lastMoveHorizontalSign = 0;
            ClearActiveViewedCamera();
            RevertPreparedUnboundCamera();
            SetViewportVisible(false);
            ReleaseFeedTexture();
        }

        internal void ResetRound()
        {
            Deactivate();
            _cameras.Clear();
            _scratchRaw.Clear();
            _cachedUnpurchasedOrder.Clear();
            _cachedPassGeneration = -1;
            _cachedRawCount = -1;
            _cachedFirstRaw = null;
            _cachedLastRaw = null;
            CurrentCameraLabel = string.Empty;
            CurrentCameraRoom = string.Empty;
            CurrentCameraSignalLost = false;
        }

        internal void Dispose()
        {
            ResetRound();
            LiveViewers.Remove(this);
            if (_viewportRoot != null)
            {
                UnityEngine.Object.Destroy(_viewportRoot);
                _viewportRoot = null;
            }
            _feedImage = null;
        }

        private void ClearActiveViewedCamera()
        {
            if (ReferenceEquals(_activeViewer, this))
            {
                _activeViewer = null;
                _activeViewedUnityCamera = null;
            }
        }

        private void BuildViewport(RectTransform screen)
        {
            if (screen == null)
                return;

            _viewportRoot = new GameObject("MainframeCameraViewport", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            RectTransform frameRect = _viewportRoot.GetComponent<RectTransform>();
            frameRect.SetParent(screen, false);
            frameRect.anchorMin = new Vector2(0.5f, 1f);
            frameRect.anchorMax = new Vector2(0.5f, 1f);
            frameRect.pivot = new Vector2(0.5f, 1f);
            frameRect.anchoredPosition = new Vector2(-15f, -90f);
            frameRect.sizeDelta = new Vector2(380f, 285f);
            frameRect.localRotation = Quaternion.identity;
            frameRect.localScale = Vector3.one;

            Image border = _viewportRoot.GetComponent<Image>();
            border.color = new Color(3f / 255f, 231f / 255f, 21f / 255f, 0.42f);
            border.raycastTarget = false;

            var backingGo = new GameObject("Backing", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            RectTransform backingRect = backingGo.GetComponent<RectTransform>();
            backingRect.SetParent(frameRect, false);
            backingRect.anchorMin = Vector2.zero;
            backingRect.anchorMax = Vector2.one;
            backingRect.offsetMin = new Vector2(2f, 2f);
            backingRect.offsetMax = new Vector2(-2f, -2f);
            Image backing = backingGo.GetComponent<Image>();
            backing.color = new Color(0.004f, 0.014f, 0.006f, 1f);
            backing.raycastTarget = false;

            var feedGo = new GameObject("Feed", typeof(RectTransform), typeof(CanvasRenderer), typeof(RawImage));
            RectTransform feedRect = feedGo.GetComponent<RectTransform>();
            feedRect.SetParent(frameRect, false);
            feedRect.anchorMin = Vector2.zero;
            feedRect.anchorMax = Vector2.one;
            feedRect.offsetMin = new Vector2(3f, 3f);
            feedRect.offsetMax = new Vector2(-3f, -3f);
            _feedImage = feedGo.GetComponent<RawImage>();
            _feedImage.color = Color.white;
            _feedImage.uvRect = new Rect(0f, 0f, 1f, 1f);
            _feedImage.raycastTarget = false;

            _viewportRoot.transform.SetAsLastSibling();
            _viewportRoot.SetActive(false);
        }

        private void SetViewportVisible(bool visible)
        {
            if (_viewportRoot != null && _viewportRoot.activeSelf != visible)
                _viewportRoot.SetActive(visible);
        }

        private void EnsureFeedTexture()
        {
            if (_feedTexture != null && _feedTexture.IsCreated())
                return;

            ReleaseFeedTexture();
            RenderTextureFormat format = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf)
                ? RenderTextureFormat.ARGBHalf
                : RenderTextureFormat.ARGB32;
            _feedTexture = new RenderTexture(
                MainframeCameraFeedModel.TextureWidth,
                MainframeCameraFeedModel.TextureHeight,
                24,
                format)
            {
                name = "LethalCCTV_MainframeCameraRT",
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
                hideFlags = HideFlags.HideAndDontSave,
            };
            _feedTexture.Create();
        }

        private void ReleaseFeedTexture()
        {
            if (_feedImage != null)
                _feedImage.texture = null;

            if (_feedTexture == null)
                return;

            _feedTexture.Release();
            UnityEngine.Object.Destroy(_feedTexture);
            _feedTexture = null;
        }

        private void RenderCameraSnapshot(CCTVCamera holder)
        {
            if (holder == null || holder.Cam == null || _feedTexture == null)
                return;

            EnsureCameraPreparedForSnapshot(holder);
            var adapter = new UnitySnapshotCameraAdapter(holder);
            CctvFeedLightingIsolator.BeginCameraScope(holder.Cam);
            try
            {
                MainframeCameraFeedModel.RenderSnapshot(ref adapter, _feedTexture, MainframeCameraFeedModel.Aspect);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][MainframeCameras] Snapshot render failed for '{holder.ResolvedLabel}': {ex.Message}");
            }
            finally
            {
                CctvFeedLightingIsolator.EndCameraScope(holder.Cam);
            }
        }

        private void EnsureCameraPreparedForSnapshot(CCTVCamera holder)
        {
            Camera cam = holder.Cam;
            bool boundToShipSlot = QuadCameraAssignment.IsCameraBoundToAnySlot(holder);
            if (boundToShipSlot && cam.cullingMask != 0)
            {
                if (_preparedUnboundCamera != null)
                {
                    if (ReferenceEquals(_preparedUnboundCamera, holder))
                        _preparedUnboundCamera = null;
                    else
                        RevertPreparedUnboundCamera();
                }
                return;
            }

            if (!ReferenceEquals(_preparedUnboundCamera, holder))
            {
                RevertPreparedUnboundCamera();
                _preparedUnboundCamera = holder;
            }

            cam.cullingMask = QuadCameraAssignment.GetFacilityCullingMask();
            if (!holder.IsDynamicFeed)
            {
                cam.nearClipPlane = CameraPlacementSafety.FeedNearClipM;
                cam.fieldOfView = holder.SupportFov ?? QuadCameraAssignment.GetFacilityFieldOfView();
            }
            cam.farClipPlane = QuadCameraAssignment.GetFacilityFarClipPlane(holder);
            cam.clearFlags = CameraClearFlags.Color;
            cam.backgroundColor = Color.black;

            HDAdditionalCameraData hdrp = cam.GetComponent<HDAdditionalCameraData>();
            if (hdrp == null)
                hdrp = cam.gameObject.AddComponent<HDAdditionalCameraData>();
            hdrp.clearColorMode = HDAdditionalCameraData.ClearColorMode.Color;
            hdrp.backgroundColorHDR = Color.black;
            holder.HdrpData = hdrp;
            holder.ApplyStripSet();

            CCTVCameraVisual.RegisterCctvFeedCamera(cam);
            CctvTileCullingBypass.Register(cam, holder);
        }

        private void RevertPreparedUnboundCamera()
        {
            CCTVCamera holder = _preparedUnboundCamera;
            _preparedUnboundCamera = null;
            if (holder == null || holder.Cam == null)
                return;

            // If Ship CCTV bound this camera while we were viewing it, leave its slot binding intact.
            if (QuadCameraAssignment.IsCameraBoundToAnySlot(holder))
                return;

            Camera cam = holder.Cam;
            CctvTileCullingBypass.Unregister(cam);
            CCTVCameraVisual.UnregisterCctvFeedCamera(cam);
            holder.SetNightVisionFillLightActive(false);
            holder.RevertStripSet();
            holder.ConfigureDisabled();
        }

        private static bool IsCameraOffline(CCTVCamera holder) =>
            holder == null
            || holder.Cam == null
            || holder.SecurityRemotelyDisabled
            || QuadCameraAssignment.IsFeedSignalLost(holder);

        private static void AppendExtraSpawnedFacilityCameras(List<CCTVCamera> target)
        {
            IReadOnlyList<CCTVCamera> spawnerCameras = SurveillanceBootstrap.CameraSpawner?.SpawnedCameras;
            if (spawnerCameras != null)
            {
                for (int i = 0; i < spawnerCameras.Count; i++)
                {
                    AddIfValidFacilityCamera(target, spawnerCameras[i]);
                }
            }

            IReadOnlyList<CctvSecurityCameraState> registered = CctvSecurityCameraRegistry.RegisteredCameras;
            if (registered != null)
            {
                for (int i = 0; i < registered.Count; i++)
                {
                    CctvSecurityCameraState state = registered[i];
                    if (state?.CameraComponent is CCTVCamera holder)
                        AddIfValidFacilityCamera(target, holder);
                }
            }
        }

        private static void AddIfValidFacilityCamera(List<CCTVCamera> target, CCTVCamera holder)
        {
            if (holder == null || holder.Cam == null || holder.gameObject == null || !holder.gameObject.activeInHierarchy)
                return;
            if (holder.IsShipHullFeed || holder.IsDynamicFeed)
                return;
            for (int i = 0; i < target.Count; i++)
            {
                if (ReferenceEquals(target[i], holder))
                    return;
            }
            target.Add(holder);
        }

        private static bool AllCamerasStillValid(List<CCTVCamera> cameras)
        {
            for (int i = 0; i < cameras.Count; i++)
            {
                CCTVCamera holder = cameras[i];
                if (holder == null || holder.Cam == null || holder.gameObject == null || !holder.gameObject.activeInHierarchy)
                    return false;
            }
            return true;
        }

        private readonly struct UnitySnapshotCameraAdapter : IMainframeSnapshotCamera<RenderTexture>
        {
            private readonly CCTVCamera _holder;
            private readonly Camera _camera;

            internal UnitySnapshotCameraAdapter(CCTVCamera holder)
            {
                _holder = holder;
                _camera = holder.Cam;
            }

            public RenderTexture TargetTexture
            {
                get => _camera.targetTexture;
                set => _camera.targetTexture = value;
            }

            public bool Enabled
            {
                get => _camera.enabled;
                set => _camera.enabled = value;
            }

            public float Aspect
            {
                get => _camera.aspect;
                set => _camera.aspect = value;
            }

            public void Render()
            {
                bool useFillLight = SurveillanceBootstrap.Config == null || SurveillanceBootstrap.Config.NightVisionEnabled.Value;
                CCTVCameraVisual.HidePhysicalCameraRenderersForCctv();
                if (useFillLight)
                    _holder.SetNightVisionFillLightActive(true);
                try
                {
                    _camera.Render();
                }
                finally
                {
                    if (useFillLight)
                        _holder.SetNightVisionFillLightActive(false);
                    CCTVCameraVisual.RestorePhysicalCameraRenderersAfterCctv();
                }
            }
        }
    }
}
