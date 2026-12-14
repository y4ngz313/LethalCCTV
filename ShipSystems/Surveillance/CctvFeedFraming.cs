using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static class CctvFeedFraming
    {
        private static readonly Dictionary<CCTVCamera, float> Zoom = new Dictionary<CCTVCamera, float>();
        internal static CCTVCamera Camera { get; private set; }
        private static PlayerControllerB _player;
        private static float _fov;

        internal static void Reset()
        {
            Zoom.Clear();
            Clear();
        }

        internal static void Clear()
        {
            var camera = Camera;
            Camera = null;
            _player = null;
            _fov = 0f;
            if (camera != null) Apply(camera);
        }

        internal static void ClearTake()
        {
            if (!ReferenceEquals(_player, null)) Clear();
        }

        internal static void Validate(CCTVCamera active, PlayerControllerB followed, bool operating)
        {
            if (Camera != active || (!ReferenceEquals(_player, null) &&
                (!operating || _player == null || _player.isPlayerDead || _player != followed))) Clear();
        }

        // Only deliberate local wheel/key input belongs in the per-camera settings.
        internal static void Show(CCTVCamera camera, float fov, PlayerControllerB player = null)
        {
            if (Camera != camera) Clear();
            Camera = camera;
            _player = player;
            _fov = fov;
            Apply(camera);
        }

        internal static void Apply(CCTVCamera camera)
        {
            if (camera != null && camera.Cam != null && !camera.IsDynamicFeed)
            {
                float fov = Resolve(camera);
                if (camera.Cam.fieldOfView != fov) camera.Cam.fieldOfView = fov;
            }
        }

        internal static float Resolve(CCTVCamera camera) =>
            ReferenceEquals(camera, Camera) ? _fov : ManualFov(camera);

        internal static bool HasViewerZoom(CCTVCamera camera) =>
            ReferenceEquals(camera, Camera) || Zoom.ContainsKey(camera);

        internal static float WideFov(CCTVCamera camera) =>
            camera.SupportFov ?? QuadCameraAssignment.GetFacilityFieldOfView();

        internal static float ManualFov(CCTVCamera camera)
        {
            float wide = WideFov(camera);
            return Zoom.TryGetValue(camera, out float zoom) ? Mathf.Lerp(wide, Minimum(wide), zoom) : wide;
        }

        internal static void Step(CCTVCamera camera, float steps)
        {
            float wide = WideFov(camera);
            float current = Mathf.InverseLerp(wide, Minimum(wide), Resolve(camera));
            float zoom = Mathf.Clamp01(current + steps * StationZoomInput.CameraStep);
            if (zoom == current) return;
            Zoom[camera] = zoom;
            if (Camera == camera) Clear();
            else Apply(camera);
        }

        internal static float Minimum(float wide) => Mathf.Clamp(22f, 8f, Mathf.Max(8f, wide - 1f));

        // Rank the area a suit can actually occupy after the take. Once it
        // reaches the framing threshold, body coverage decides between views.
        internal static float Readability(Vector3 feet, Vector3 head, float fov)
        {
            if (feet.z <= 0.1f || head.z <= 0.1f) return 1f;
            float span = Math.Abs(head.y / head.z - feet.y / feet.z);
            float ratio = span / (0.34f * (float)Math.Tan(fov * Math.PI / 360));
            return Mathf.Clamp(ratio * ratio, 0.1f, 1f);
        }

        // Project in lens space so a take never needs to steer the physical camera.
        // Leave close shots alone and keep both endpoints inside the monitor chrome.
        internal static float InitialFov(Vector3 feet, Vector3 head, float aspect, float current, float minimum)
        {
            if (feet.z <= 0.1f || head.z <= 0.1f || aspect <= 0f || minimum >= current) return current;
            float span = Math.Abs(head.y / head.z - feet.y / feet.z);
            float tangent = (float)Math.Tan(current * Math.PI / 360);
            if (!(span > 0f && span < 2f * tangent * 0.17f)) return current;

            float fit = Math.Max(RequiredTangent(feet), RequiredTangent(head));
            float desired = span / (2f * 0.25f);
            float fov = (float)(Math.Atan(Math.Max(fit, desired)) * 360 / Math.PI);
            return fov < current ? Math.Max(minimum, fov) : current;

            float RequiredTangent(Vector3 point) => Math.Max(
                (Math.Abs(point.x) + 0.4f) / (aspect * 0.8f),
                (Math.Abs(point.y) + 0.25f) / 0.62f) / point.z;
        }
    }
}
