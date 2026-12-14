using System;
using LethalCCTV.Api;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Cameras.Placement;
using Y4NGZCompany.ShipSystems.Surveillance;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>
    /// The camera object <see cref="MovingCameraFeeds"/> makes for one feed: a disabled Camera at its
    /// root's local origin, looking along the root's +Z, registered as a dynamic station feed that
    /// carries the feed's <see cref="MovingFeedState"/>. The station enables and binds it while the feed
    /// is on screen.
    /// </summary>
    internal sealed class MovingFeedCamera
    {
        private const string ObjectNamePrefix = "LethalCCTVCamera_Moving_";
        private const float DefaultFarClipMeters = 120f;

        private readonly GameObject _object;
        private readonly CCTVCamera _holder;
        private IDisposable _feed;

        private MovingFeedCamera(GameObject cameraObject, CCTVCamera holder, IDisposable feed)
        {
            _object = cameraObject;
            _holder = holder;
            _feed = feed;
        }

        /// <summary>False once the camera object died (with its root, a scene unload or <see cref="Dispose"/>).</summary>
        internal bool Alive => _object != null;

        // Built like the Security Drone's feed camera (SecurityDroneAI.EnsureFeedCamera), with the
        // facility cameras' field of view.
        internal static MovingFeedCamera Create(Transform root, string label, MovingFeedState state)
        {
            var go = new GameObject(ObjectNamePrefix + label);
            try
            {
                Place(go.transform, root);
                Camera cam = go.AddComponent<Camera>();
                cam.enabled = false;
                cam.fieldOfView = QuadCameraAssignment.GetFacilityFieldOfView();
                cam.nearClipPlane = CameraPlacementSafety.FeedNearClipM;
                float farClip = SurveillanceBootstrap.Config != null && SurveillanceBootstrap.Config.FarClipPlane != null
                    ? SurveillanceBootstrap.Config.FarClipPlane.Value
                    : DefaultFarClipMeters;
                cam.farClipPlane = Mathf.Max(cam.nearClipPlane + 1f, farClip);
                IDisposable feed = QuadCameraAssignment.RegisterDynamicFeed(label, cam, state);
                return new MovingFeedCamera(go, go.GetComponent<CCTVCamera>(), feed);
            }
            catch
            {
                UnityEngine.Object.Destroy(go);
                throw;
            }
        }

        /// <summary>Moves the camera to <paramref name="root"/>'s local origin. False for a dead root or camera.</summary>
        internal bool Reparent(Transform root)
        {
            if (root == null || _object == null)
                return false;
            Place(_object.transform, root);
            return true;
        }

        /// <summary>
        /// The feed's state changed. Only while this feed is the one shown: a lost-signal change re-issues
        /// the current page so the slot binds offline or live with it, and any change repaints the left
        /// monitor. A feed off screen binds by its state when the operator pages to it.
        /// </summary>
        internal void Changed(bool signalLostChanged)
        {
            if (!QuadCameraAssignment.ShowsCamera(0, _holder))
                return;
            if (signalLostChanged)
                QuadCameraAssignment.RefreshSignalLostFeeds();
            CCTVVanillaMonitorDisplay.InvalidateMachineVisionUi();
        }

        /// <summary>Takes the feed off the station and destroys the camera object. Idempotent.</summary>
        internal void Dispose()
        {
            IDisposable feed = _feed;
            _feed = null;
            if (feed != null)
                feed.Dispose();
            if (_object != null)
                UnityEngine.Object.Destroy(_object);
        }

        private static void Place(Transform transform, Transform root)
        {
            transform.SetParent(root, worldPositionStays: false);
            transform.localPosition = Vector3.zero;
            transform.localRotation = Quaternion.identity;
            transform.localScale = Vector3.one;
        }
    }
}
