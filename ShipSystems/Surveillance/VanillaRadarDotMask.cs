using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Vanilla's radar dots and the CCTV radar markers share the MapRadar layer with the map picture
    /// itself. The CCTV camera keeps native dots, hides only explicitly filtered icons
    /// and adds its own markers. Other cameras never see those additions.
    ///
    /// The switch is <see cref="Renderer.forceRenderingOff"/>, set in
    /// RenderPipelineManager.beginCameraRendering, so the state each camera culls with is the one set
    /// at its own begin; HDRP culls every camera before it renders any. Only dots that were rendering
    /// are switched off, and exactly those are switched back on, so a dot another owner keeps off is
    /// never touched. Nothing here writes enabled or active, which vanilla and other mods own.
    ///
    /// The applied state cannot outlive the CCTV render: the CCTV camera's end callback restores it,
    /// every other camera's begin restores it before that camera culls, and
    /// <see cref="RestoreIfApplied"/> runs from the CCTV tick every frame before rendering, and from
    /// shutdown. A skipped end callback, or an exception between begin and end, is undone by the next
    /// of these, at the latest by the next frame's first camera.
    /// </summary>
    internal static class VanillaRadarDotMask
    {
        private static readonly List<Renderer> _dots = new List<Renderer>(256);
        private static readonly List<Renderer> _hiddenDots = new List<Renderer>(256);
        private static readonly List<Renderer> _markers = new List<Renderer>(512);
        private static Camera _owner;
        private static bool _applied;
        private static bool _hooked;

        /// <summary>Makes <paramref name="mapCamera"/> the only camera that sees the CCTV markers.</summary>
        internal static void Bind(Camera mapCamera)
        {
            RestoreIfApplied();
            _owner = mapCamera;
            if (_hooked) return;
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
            RenderPipelineManager.endCameraRendering += OnEndCameraRendering;
            _hooked = true;
        }

        internal static void Shutdown()
        {
            RestoreIfApplied();
            _owner = null;
            _dots.Clear();
            _markers.Clear();
            if (!_hooked) return;
            RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
            RenderPipelineManager.endCameraRendering -= OnEndCameraRendering;
            _hooked = false;
        }

        /// <summary>A CCTV marker renderer: created off, shown only while the CCTV map camera renders.</summary>
        internal static void AddMarker(Renderer renderer)
        {
            if (renderer == null) return;
            renderer.forceRenderingOff = true;
            _markers.Add(renderer);
        }

        internal static void ClearMarkers()
        {
            RestoreIfApplied();
            _markers.Clear();
        }

        /// <summary>Starts this marker pass's set of vanilla dot renderers.</summary>
        internal static void BeginDots()
        {
            RestoreIfApplied();
            _dots.Clear();
        }

        internal static void AddDots(Renderer[] renderers)
        {
            if (renderers == null) return;
            for (int i = 0; i < renderers.Length; i++)
                if (renderers[i] != null) _dots.Add(renderers[i]);
        }

        internal static void RestoreIfApplied()
        {
            if (!_applied) return;
            _applied = false;
            for (int i = 0; i < _hiddenDots.Count; i++)
            {
                Renderer dot = _hiddenDots[i];
                if (dot != null) dot.forceRenderingOff = false;
            }
            _hiddenDots.Clear();
            SetMarkersOff(true);
        }

        private static void Apply()
        {
            if (_applied) return;
            _applied = true;
            for (int i = 0; i < _dots.Count; i++)
            {
                Renderer dot = _dots[i];
                if (dot == null || dot.forceRenderingOff) continue;
                dot.forceRenderingOff = true;
                _hiddenDots.Add(dot);
            }
            SetMarkersOff(false);
        }

        private static void SetMarkersOff(bool off)
        {
            for (int i = 0; i < _markers.Count; i++)
            {
                Renderer marker = _markers[i];
                if (marker != null) marker.forceRenderingOff = off;
            }
        }

        // Fires for every camera; anything but the CCTV camera costs one reference compare and a bool.
        private static void OnBeginCameraRendering(ScriptableRenderContext _, Camera camera)
        {
            if (camera is null) return;
            if (ReferenceEquals(camera, _owner)) Apply();
            else RestoreIfApplied();
        }

        private static void OnEndCameraRendering(ScriptableRenderContext _, Camera camera)
        {
            if (ReferenceEquals(camera, _owner)) RestoreIfApplied();
        }
    }
}
