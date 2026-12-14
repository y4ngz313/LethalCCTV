using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Y4NGZCompany.Facility.Security
{
    public static class CctvSecurityCameraRegistry
    {
        private static readonly List<CctvSecurityCameraState> Cameras = new List<CctvSecurityCameraState>();
        // #1271: Find runs per camera per frame (sweep motor, detection indicator, lens
        // blinker), so a linear scan was O(n^2) per frame. Keyed by the component's
        // instance ID, the same identity Unity's == compares for two live objects; the
        // first registration of a component wins, matching the old first-match scan.
        // Every write to Cameras goes through Clear/AddCamera below so the two stay equal.
        private static readonly Dictionary<int, CctvSecurityCameraState> CamerasByInstanceId =
            new Dictionary<int, CctvSecurityCameraState>();

        public static IReadOnlyList<CctvSecurityCameraState> RegisteredCameras => Cameras;

        public static void ResetRound()
        {
            ClearCameras();
            CctvSecurityDirector.OnCamerasRegistered(Cameras);
        }

        public static void RegisterCameras(IEnumerable<Component> cameras)
        {
            var previous = new List<CctvSecurityCameraState>(Cameras);
            ClearCameras();
            if (cameras == null)
            {
                CctvSecurityDirector.OnCamerasRegistered(Cameras);
                return;
            }

            foreach (Component component in cameras)
            {
                if (component == null) continue;
                int index = ReadIntProperty(component, "CameraIndex", Cameras.Count);
                string label = ReadStringProperty(component, "ResolvedLabel", $"CAM_{index:D2}");
                var state = new CctvSecurityCameraState(index, component, component.transform, label);
                CopyRuntimeState(FindPreviousState(previous, component, index), state);
                AddCamera(state);
            }

            CctvSecurityDirector.OnCamerasRegistered(Cameras);
        }

        public static void RegisterSupplementaryCamera(Component camera)
        {
            if (camera == null) return;
            int index = ReadIntProperty(camera, "CameraIndex", Cameras.Count);
            for (int i = 0; i < Cameras.Count; i++)
            {
                if (Cameras[i].CameraComponent == camera || Cameras[i].CameraIndex == index)
                    return;
            }

            string label = ReadStringProperty(camera, "ResolvedLabel", $"CAM_{index:D2}");
            AddCamera(new CctvSecurityCameraState(index, camera, camera.transform, label));
            CctvSecurityDirector.OnCamerasRegistered(Cameras);
        }

        /// <summary>#1525 S7b: membership by reference, so a holder whose GameObject is already destroyed
        /// (which <see cref="Find"/>'s Unity null check refuses) is still found for removal.</summary>
        internal static bool Contains(Component camera)
        {
            if (ReferenceEquals(camera, null)) return false;
            for (int i = 0; i < Cameras.Count; i++)
            {
                if (ReferenceEquals(Cameras[i].CameraComponent, camera))
                    return true;
            }
            return false;
        }

        /// <summary>#1525 S7b: the one per-camera removal. Drops every state of the component from the list
        /// and the instance-ID map, then hands the director the new list the way
        /// <see cref="RegisterSupplementaryCamera"/> does, so its camera list and active set stay equal to ours.</summary>
        internal static bool UnregisterCamera(Component camera)
        {
            if (ReferenceEquals(camera, null)) return false;

            bool removed = false;
            for (int i = Cameras.Count - 1; i >= 0; i--)
            {
                if (!ReferenceEquals(Cameras[i].CameraComponent, camera)) continue;
                Cameras.RemoveAt(i);
                removed = true;
            }
            if (!removed) return false;

            // GetInstanceID reads the managed wrapper's cached id, so it also works for a destroyed component.
            CamerasByInstanceId.Remove(camera.GetInstanceID());
            CctvSecurityDirector.OnCamerasRegistered(Cameras);
            return true;
        }

        public static void SetCameraHasAlarmFixture(Component camera, bool hasAlarmFixture)
        {
            CctvSecurityCameraState state = Find(camera);
            if (state == null || state.HasAlarmFixture == hasAlarmFixture)
                return;

            state.HasAlarmFixture = hasAlarmFixture;
            CctvSecurityDirector.OnCameraEligibilityChanged(state);
        }

        public static void MarkCameraBroken(Component camera)
        {
            CctvSecurityCameraState state = Find(camera);
            if (state == null) return;
            CctvSecurityDirector.OnCameraBroken(state);
        }

        public static bool IsSecurityActive(Component camera)
        {
            CctvSecurityCameraState state = Find(camera);
            return state != null && state.IsSecurityActive;
        }

        // #563: the presentation-facing counterpart of IsSecurityActive. See
        // CctvSecurityCameraState.IsDetectionLive for why the two differ.
        public static bool IsDetectionLive(Component camera)
        {
            CctvSecurityCameraState state = Find(camera);
            return state != null && state.IsDetectionLive;
        }

        public static bool IsCameraBroken(Component camera)
        {
            CctvSecurityCameraState state = Find(camera);
            return state != null && state.IsBroken;
        }

        public static CctvSecurityCameraState Find(Component camera)
        {
            if (camera == null) return null;
            return CamerasByInstanceId.TryGetValue(camera.GetInstanceID(), out CctvSecurityCameraState state)
                ? state
                : null;
        }

        private static void ClearCameras()
        {
            Cameras.Clear();
            CamerasByInstanceId.Clear();
        }

        private static void AddCamera(CctvSecurityCameraState state)
        {
            Cameras.Add(state);
            int id = state.CameraComponent.GetInstanceID();
            if (!CamerasByInstanceId.ContainsKey(id))
                CamerasByInstanceId.Add(id, state);
        }

        private static CctvSecurityCameraState FindPreviousState(
            List<CctvSecurityCameraState> previous,
            Component camera,
            int cameraIndex)
        {
            if (previous == null || previous.Count == 0)
                return null;

            for (int i = 0; i < previous.Count; i++)
            {
                CctvSecurityCameraState state = previous[i];
                if (state != null && state.CameraComponent == camera)
                    return state;
            }

            for (int i = 0; i < previous.Count; i++)
            {
                CctvSecurityCameraState state = previous[i];
                if (state != null && state.CameraIndex == cameraIndex)
                    return state;
            }

            return null;
        }

        private static void CopyRuntimeState(CctvSecurityCameraState source, CctvSecurityCameraState target)
        {
            if (source == null || target == null)
                return;

            target.HasAlarmFixture = source.HasAlarmFixture;
            target.IsSecurityActive = source.IsSecurityActive;
            target.IsBroken = source.IsBroken;
            target.IsSuspicious = source.IsSuspicious;
            target.DetectionProgressSeconds = source.DetectionProgressSeconds;
            target.LastDetectionAt = source.LastDetectionAt;
            target.LastSelectedAt = source.LastSelectedAt;
            target.TrackedPlayer = source.TrackedPlayer;
            target.PresentationIsSuspicious = source.PresentationIsSuspicious;
            target.PresentationTrackedPlayer = source.PresentationTrackedPlayer;
            target.PresentationSeesLocalPlayer = source.PresentationSeesLocalPlayer;
            target.SightingOnsetAt = source.SightingOnsetAt;
            target.SightingWindowSeconds = source.SightingWindowSeconds;
            target.SightingLockUntil = source.SightingLockUntil;
            target.SightingDroneAlert = source.SightingDroneAlert;
            target.TripCooldownUntil = source.TripCooldownUntil;
            target.CountedPlayers = source.CountedPlayers;
            target.ReplicatedExcludedSlots = source.ReplicatedExcludedSlots;
        }

        private static int ReadIntProperty(Component component, string name, int fallback)
        {
            BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            PropertyInfo prop = component.GetType().GetProperty(name, flags);
            if (prop != null && prop.GetValue(component) is int value) return value;
            FieldInfo field = component.GetType().GetField(name, flags);
            return field != null && field.GetValue(component) is int typed ? typed : fallback;
        }

        private static string ReadStringProperty(Component component, string name, string fallback)
        {
            BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
            PropertyInfo prop = component.GetType().GetProperty(name, flags);
            if (prop != null && prop.GetValue(component) is string value) return value;
            FieldInfo field = component.GetType().GetField(name, flags);
            return field != null && field.GetValue(component) is string typed ? typed : fallback;
        }
    }
}
