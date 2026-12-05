using System;
using UnityEngine;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Mainframe;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// The physical mainframe's monitor: a world-space canvas fitted to the glass, showing the
    /// mainframe terminal (#1741 J, <see cref="MainframeTerminalPages"/>). Between sessions the
    /// terminal shows its home page (locked status, the OS banner, or the lockout countdown); a
    /// session at the keyboard drives it.
    /// </summary>
    internal sealed class MainframeScreenController : MonoBehaviour
    {
        private const float PixelsPerMeter = 1000f;
        private const float ScreenSizeDriftTolerance = 0.05f;
        private const float ScreenDepthDriftTolerance = 0.01f;
        private const float ScreenSizeRejectRatio = 2f;

        private MainframeSupport _mainframe;
        private Transform _screenSurface;
        private Transform _screenCenter;
        private Transform _screenTopLeft;
        private Transform _screenBottomRight;
        private GameObject _canvasRoot;
        private RectTransform _canvasRect;
        private MainframeTerminalPages _pages;
        private MainframeAudio _audio;
        private bool _missingAnchorLogged;
        private Bounds _screenSurfaceLocalBounds;
        private bool _hasScreenSurfaceBounds;
        private bool _screenSizeDriftLogged;
        private Matrix4x4 _screenSurfaceMeasureMatrix;
        private bool _hasScreenSurfaceMeasure;
        private bool _screenSurfaceMeasureValid;
        private Vector3 _screenSurfaceMeasureCenter;
        private Vector2 _screenSurfaceMeasureSize;

        internal MainframeTerminalPage Page => _pages != null ? _pages.Page : MainframeTerminalPage.Locked;

        private void Awake()
        {
            EnsureInitialized();
        }

        private void OnEnable()
        {
            EnsureInitialized();
        }

        private void OnDisable()
        {
            // Releases a held intercom and cancels this peer's game if the screen goes away mid-session.
            _pages?.EndSession();
        }

        private void OnDestroy()
        {
            _pages?.Dispose();
            _pages = null;
        }

        private void LateUpdate()
        {
            if (!EnsureInitialized())
                return;

            PositionCanvasFromAnchors();
            _pages.Tick();
        }

        /// <summary>A local player sat down at the keyboard.</summary>
        internal bool BeginTerminalSession(Camera camera)
        {
            if (!EnsureInitialized())
                return false;

            _pages.BeginSession(camera);
            return true;
        }

        /// <summary>The local session ended (Escape, LOGOUT, an interrupt).</summary>
        internal void EndTerminalSession(string reason)
        {
            if (_pages == null)
                return;

            _pages.EndSession();
            SurveillanceBootstrap.Log?.LogDebug(
                $"[LethalCCTV][MainframeScreen] Terminal session ended ({(string.IsNullOrWhiteSpace(reason) ? "ended" : reason)}).");
        }

        internal void PlayDeliberateKeystroke(int fingerIndex, float strength)
        {
            int finger = Mathf.Clamp(fingerIndex, 0, 7);
            float clampedStrength = Mathf.Clamp(strength, 0f, 1.5f);
            MainframeInteractionSession.NotifyScreenKeystroke(finger, clampedStrength);
        }

        private bool EnsureInitialized()
        {
            if (_canvasRoot != null)
                return _pages != null;

            _mainframe = GetComponent<MainframeSupport>() ?? GetComponentInParent<MainframeSupport>();
            _screenSurface = FindDeepChild(transform, "Mainframe_ScreenSurface");
            _screenCenter = FindDeepChild(transform, "MainframeScreenCenter");
            _screenTopLeft = FindDeepChild(transform, "MainframeScreenTopLeft");
            _screenBottomRight = FindDeepChild(transform, "MainframeScreenBottomRight");
            CacheScreenSurfaceBounds();

            if (_screenCenter == null || _screenTopLeft == null || _screenBottomRight == null)
            {
                if (!_missingAnchorLogged)
                {
                    _missingAnchorLogged = true;
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV][MainframeScreen] Missing MainframeScreenCenter/TopLeft/BottomRight anchors; physical mainframe monitor UI disabled.");
                }
                return false;
            }

            _audio = MainframeAudio.Ensure(transform);
            BuildCanvas();
            _pages = new MainframeTerminalPages(_canvasRect, _mainframe, _audio,
                MainframeInteractionSession.StopActiveLocalSession, PlayDeliberateKeystroke);
            _pages.Fit(_canvasRect.sizeDelta);
            return true;
        }

        private void BuildCanvas()
        {
            _canvasRoot = new GameObject("MainframeWorldSpaceCanvas", typeof(RectTransform), typeof(Canvas), typeof(CanvasScaler));
            _canvasRoot.transform.SetParent(transform, false);
            _canvasRect = _canvasRoot.GetComponent<RectTransform>();
            _canvasRect.anchorMin = new Vector2(0.5f, 0.5f);
            _canvasRect.anchorMax = new Vector2(0.5f, 0.5f);
            _canvasRect.pivot = new Vector2(0.5f, 0.5f);

            Canvas canvas = _canvasRoot.GetComponent<Canvas>();
            canvas.renderMode = RenderMode.WorldSpace;
            canvas.sortingOrder = 12;

            CanvasScaler scaler = _canvasRoot.GetComponent<CanvasScaler>();
            scaler.dynamicPixelsPerUnit = 1f;
            scaler.referencePixelsPerUnit = 100f;

            PositionCanvasFromAnchors();
        }

        private bool _canvasPositioned;
        private Vector3 _lastCanvasLocalCenter;
        private Vector2 _lastCanvasSizeDelta;

        private void PositionCanvasFromAnchors()
        {
            if (_canvasRect == null || _screenCenter == null || _screenTopLeft == null || _screenBottomRight == null)
                return;

            // The mainframe's viewer side is root-local -Z (player anchor side); the screen glass
            // quad sits at the anchor plane, so the canvas must be nudged toward -Z to sit in
            // front of the glass. Identity local rotation is the readable orientation for a
            // viewer on the -Z side (a canvas reads correctly from its local -Z); the 2026-07-05
            // playtest proved the extra 180 yaw mirrored the minigame text.
            Vector3 forwardNudge = transform.InverseTransformVector(transform.forward * 0.003f);
            Vector3 anchorCenter = transform.InverseTransformPoint(_screenCenter.position);
            Vector3 localCenter = anchorCenter - forwardNudge;
            Vector3 localTopLeft = transform.InverseTransformPoint(_screenTopLeft.position);
            Vector3 localBottomRight = transform.InverseTransformPoint(_screenBottomRight.position);
            float width = Mathf.Max(0.05f, Mathf.Abs(localTopLeft.x - localBottomRight.x));
            float height = Mathf.Max(0.05f, Mathf.Abs(localTopLeft.y - localBottomRight.y));

            // The glass mesh is the thing the player actually sees, so it owns the canvas size and
            // its depth; the anchors are only the fallback for a prefab that ships without the
            // surface. Resizing the mesh without moving the anchors used to leave the UI at the old
            // size, and taking Z from the anchor left the canvas floating off a moved glass plane.
            if (TryMeasureScreenSurface(out Vector3 surfaceCenter, out Vector2 surfaceSize))
            {
                bool accepted = IsSurfaceMeasurementPlausible(width, height, surfaceSize);
                EvaluateScreenSurfaceDriftOnce(width, height, anchorCenter.z, surfaceCenter, surfaceSize, accepted);
                if (accepted)
                {
                    width = surfaceSize.x;
                    height = surfaceSize.y;
                    localCenter = new Vector3(surfaceCenter.x, surfaceCenter.y, surfaceCenter.z - forwardNudge.z);
                }
            }

            Vector2 sizeDelta = new Vector2(width * PixelsPerMeter, height * PixelsPerMeter);
            // Skip dirtying the WorldSpace Canvas transform/layout when anchors have not moved.
            if (_canvasPositioned
                && (localCenter - _lastCanvasLocalCenter).sqrMagnitude < 1e-8f
                && (sizeDelta - _lastCanvasSizeDelta).sqrMagnitude < 1e-4f)
            {
                return;
            }

            _canvasPositioned = true;
            _lastCanvasLocalCenter = localCenter;
            _lastCanvasSizeDelta = sizeDelta;
            _canvasRect.localPosition = localCenter;
            _canvasRect.localRotation = Quaternion.identity;
            _canvasRect.localScale = Vector3.one / PixelsPerMeter;
            _canvasRect.sizeDelta = sizeDelta;

            _pages?.Fit(_canvasRect.sizeDelta);
        }

        private void CacheScreenSurfaceBounds()
        {
            _hasScreenSurfaceBounds = false;
            _hasScreenSurfaceMeasure = false;
            if (_screenSurface == null)
                return;

            MeshFilter filter = _screenSurface.GetComponent<MeshFilter>();
            if (filter != null && filter.sharedMesh != null)
            {
                _screenSurfaceLocalBounds = filter.sharedMesh.bounds;
                _hasScreenSurfaceBounds = true;
                return;
            }

            // Skinned or otherwise mesh-less glass: the world AABB pulled back into the surface's
            // own space still tracks a resized quad. The per-axis conversion is what makes that
            // hold for a surface rotated relative to the world axes.
            Renderer renderer = _screenSurface.GetComponent<Renderer>();
            if (renderer == null)
                return;

            _screenSurfaceLocalBounds = MainframeSpawnDiagnostics.ConvertWorldBoundsToLocal(_screenSurface, renderer.bounds);
            _hasScreenSurfaceBounds = true;
        }

        /// <summary>Projects the cached surface bounds into root-local space. The surface and the
        /// root are a static transform pair in practice, so the corner sweep is cached against the
        /// surface-to-root matrix and only re-run when that matrix actually moves.</summary>
        private bool TryMeasureScreenSurface(out Vector3 center, out Vector2 size)
        {
            center = Vector3.zero;
            size = Vector2.zero;
            if (!_hasScreenSurfaceBounds || _screenSurface == null)
                return false;

            Matrix4x4 surfaceToRoot = transform.worldToLocalMatrix * _screenSurface.localToWorldMatrix;
            if (!_hasScreenSurfaceMeasure || surfaceToRoot != _screenSurfaceMeasureMatrix)
            {
                _screenSurfaceMeasureMatrix = surfaceToRoot;
                _hasScreenSurfaceMeasure = true;
                _screenSurfaceMeasureValid = MeasureScreenSurface(surfaceToRoot,
                    out _screenSurfaceMeasureCenter, out _screenSurfaceMeasureSize);
            }

            center = _screenSurfaceMeasureCenter;
            size = _screenSurfaceMeasureSize;
            return _screenSurfaceMeasureValid;
        }

        private bool MeasureScreenSurface(Matrix4x4 surfaceToRoot, out Vector3 center, out Vector2 size)
        {
            Vector3 boundsCenter = _screenSurfaceLocalBounds.center;
            Vector3 extents = _screenSurfaceLocalBounds.extents;
            Vector3 min = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
            Vector3 max = new Vector3(float.MinValue, float.MinValue, float.MinValue);

            for (int corner = 0; corner < 8; corner++)
            {
                Vector3 offset = new Vector3(
                    (corner & 1) == 0 ? -extents.x : extents.x,
                    (corner & 2) == 0 ? -extents.y : extents.y,
                    (corner & 4) == 0 ? -extents.z : extents.z);
                Vector3 local = surfaceToRoot.MultiplyPoint3x4(boundsCenter + offset);
                min = Vector3.Min(min, local);
                max = Vector3.Max(max, local);
            }

            size = new Vector2(max.x - min.x, max.y - min.y);
            center = (min + max) * 0.5f;
            return size.x > 0.05f && size.y > 0.05f;
        }

        /// <summary>A surface that disagrees with the anchors by more than a hard ratio is a
        /// mis-authored or wrongly named node, not a resized screen; rejecting it keeps such a
        /// node from silently taking the canvas over.</summary>
        private static bool IsSurfaceMeasurementPlausible(float anchorWidth, float anchorHeight, Vector2 surfaceSize)
        {
            return IsWithinRejectRatio(anchorWidth, surfaceSize.x) && IsWithinRejectRatio(anchorHeight, surfaceSize.y);
        }

        private static bool IsWithinRejectRatio(float anchorAxis, float surfaceAxis)
        {
            float anchor = Mathf.Max(0.0001f, anchorAxis);
            float surface = Mathf.Max(0.0001f, surfaceAxis);
            return surface <= anchor * ScreenSizeRejectRatio && anchor <= surface * ScreenSizeRejectRatio;
        }

        /// <summary>Runs once and latches, whatever the outcome: the surface and the anchors are
        /// authored data, so a second frame cannot say anything the first did not.</summary>
        private void EvaluateScreenSurfaceDriftOnce(float anchorWidth, float anchorHeight, float anchorCenterZ,
            Vector3 surfaceCenter, Vector2 surfaceSize, bool accepted)
        {
            if (_screenSizeDriftLogged)
                return;

            _screenSizeDriftLogged = true;

            float widthDrift = Mathf.Abs(surfaceSize.x - anchorWidth) / Mathf.Max(0.0001f, anchorWidth);
            float heightDrift = Mathf.Abs(surfaceSize.y - anchorHeight) / Mathf.Max(0.0001f, anchorHeight);
            float depthDrift = Mathf.Abs(surfaceCenter.z - anchorCenterZ);
            if (accepted
                && widthDrift <= ScreenSizeDriftTolerance
                && heightDrift <= ScreenSizeDriftTolerance
                && depthDrift <= ScreenDepthDriftTolerance)
            {
                return;
            }

            SurveillanceBootstrap.Log?.LogWarning(
                "[LethalCCTV][MainframeScreen] Mainframe_ScreenSurface bounds disagree with the screen anchors: " +
                $"surface={surfaceSize.x:0.0000}x{surfaceSize.y:0.0000}m anchors={anchorWidth:0.0000}x{anchorHeight:0.0000}m " +
                $"drift={widthDrift * 100f:0.0}%/{heightDrift * 100f:0.0}% " +
                $"surfaceZ={surfaceCenter.z:0.0000}m anchorZ={anchorCenterZ:0.0000}m depthDrift={depthDrift:0.0000}m; " +
                (accepted
                    ? "sizing the canvas from the surface. Re-author MainframeScreenTopLeft/BottomRight to match the glass."
                    : $"the disagreement exceeds {ScreenSizeRejectRatio:0.#}x, so the surface measurement is rejected and the anchors size the canvas. " +
                      "Check that Mainframe_ScreenSurface is the glass quad."));
        }

        private static Transform FindDeepChild(Transform root, string name)
        {
            if (root == null || string.IsNullOrEmpty(name))
                return null;

            foreach (Transform child in root.GetComponentsInChildren<Transform>(true))
            {
                if (string.Equals(child.name, name, StringComparison.Ordinal))
                    return child;
            }

            return null;
        }
    }
}
