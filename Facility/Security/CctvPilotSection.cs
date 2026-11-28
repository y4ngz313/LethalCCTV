using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZCompany.Core;
using Y4NGZCompany.Core.Pilot;
using Y4NGZCompany.Facility.Mainframe;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// The <c>cctv</c> section of the Y4NGZDebugTools pilot bus <c>status</c> reply
    /// (Y4NGZPerformance#45): the camera security state this peer already tracks, read-only.
    ///
    /// Shape: <c>{isHost, securityDisabled, detectionSuppressed, lockdown,
    /// alarm: {active, remainingSeconds, reason},
    /// security: {known, active, tier, cap, heat, heatTier, trips, shutdown, securityOff,
    /// markedPlayer, markRemainingSeconds, detectionAllowed, graceRemainingSeconds,
    /// sirenCooldownRemainingSeconds, activeCameraCount,
    /// activeCameras: [{index, position: [x,y,z], forward: [x,y,z]}]},
    /// cameras: [{id, label, pos, forward, yaw, active, live, broken, eligible, excluded,
    /// suspicious, tracked: {name, clientId} | null, seesLocal, progress01, progressSeconds,
    /// lastDetectionAt}], detections: [{camera, label, player, clientId, progress01}]}</c>.
    ///
    /// Host-only (null on clients): <c>progressSeconds</c> and <c>lastDetectionAt</c>, the
    /// server's detection accumulator, and the security <c>graceRemainingSeconds</c> and
    /// <c>sirenCooldownRemainingSeconds</c>. <c>progress01</c> is the host's replicated sighting
    /// ramp (#1741 Y1, 1 while the camera is locked), the same value on the host and every client.
    /// <c>pos</c>, <c>forward</c> and <c>yaw</c> are null once the camera transform is gone;
    /// <c>activeCameras</c> lists at most the first 16 active cameras that still have one,
    /// and <c>markedPlayer</c> is the marked <c>playerClientId</c> or -1.
    /// </summary>
    internal static class CctvPilotSection
    {
        private const string SectionName = "cctv";
        private const int MaxActiveCamerasReported = 16;

        /// <summary>
        /// Registers the section, or logs at debug level and does nothing when the installed
        /// Y4NGZCore predates <c>PilotState</c>.
        /// </summary>
        internal static void TryRegister(ManualLogSource log)
        {
            try
            {
                RegisterCore();
            }
            catch (Exception e) when (e is TypeLoadException || e is MissingMethodException
                || e is MissingMemberException || e is System.IO.FileNotFoundException)
            {
                log.LogDebug("PilotState unavailable (older Y4NGZCore): " + e.GetType().Name);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RegisterCore()
        {
            PilotState.Register(SectionName, Snapshot);
        }

        private static object Snapshot()
        {
            bool isHost = CctvNetworkRole.IsServer();
            float serverNow = CctvSecurityDirector.SecurityTimeSeconds();

            IReadOnlyList<CctvSecurityCameraState> registered = CctvSecurityCameraRegistry.RegisteredCameras;
            int count = registered != null ? registered.Count : 0;
            var cameras = new List<object>(count);
            var detections = new List<object>();
            var activeCameras = new List<object>();
            int activeCameraCount = 0;
            for (int i = 0; i < count; i++)
            {
                CctvSecurityCameraState state = registered[i];
                if (state == null)
                    continue;

                Transform transform = state.Transform;
                bool hasTransform = transform != null;
                float progress01 = state.DetectionProgress01(serverNow);
                bool suspicious = state.IsSuspiciousForPresentation;
                PlayerControllerB trackedPlayer = state.TrackedPlayerForPresentation;
                object tracked = null;
                if (trackedPlayer != null)
                {
                    tracked = new { name = trackedPlayer.playerUsername, clientId = trackedPlayer.actualClientId };
                    if (suspicious)
                    {
                        detections.Add(new
                        {
                            camera = state.CameraIndex,
                            label = state.Label,
                            player = trackedPlayer.playerUsername,
                            clientId = trackedPlayer.actualClientId,
                            progress01,
                        });
                    }
                }

                if (state.IsSecurityActive)
                {
                    activeCameraCount++;
                    if (hasTransform && activeCameras.Count < MaxActiveCamerasReported)
                    {
                        Vector3 position = transform.position;
                        Vector3 forward = transform.forward;
                        activeCameras.Add(new
                        {
                            index = state.CameraIndex,
                            position = new[] { position.x, position.y, position.z },
                            forward = new[] { forward.x, forward.y, forward.z },
                        });
                    }
                }

                cameras.Add(new
                {
                    id = state.CameraIndex,
                    label = state.Label,
                    pos = hasTransform ? (object)transform.position : null,
                    forward = hasTransform ? (object)transform.forward : null,
                    yaw = hasTransform ? (object)transform.eulerAngles.y : null,
                    active = state.IsSecurityActive,
                    live = state.IsDetectionLive,
                    broken = state.IsBroken,
                    eligible = state.Eligible,
                    excluded = state.SecurityExclusionReason,
                    suspicious,
                    tracked,
                    seesLocal = state.PresentationSeesLocalPlayer,
                    progress01,
                    progressSeconds = isHost ? (object)state.DetectionProgressSeconds : null,
                    lastDetectionAt = isHost ? (object)state.LastDetectionAt : null,
                });
            }

            SecurityProfile profile = CctvSecurityState.Current;
            MainframeSupport carrier = MainframeSupport.Active;
            int markedPlayer = carrier != null ? carrier.MarkedPlayerIndex : -1;
            float markRemainingSeconds = markedPlayer >= 0
                ? Mathf.Max(0f, carrier.MarkEndsAt - MainframeSupport.ServerTimeNow())
                : 0f;

            return new
            {
                isHost,
                securityDisabled = CctvSecurityDirector.IsSecurityDisabled,
                detectionSuppressed = CctvSecurityDirector.IsDetectionSuppressed,
                lockdown = CctvSupportApi.IsLockdownActive,
                alarm = new
                {
                    active = CctvSecurityDirector.IsTimedAlarmActive,
                    remainingSeconds = CctvSecurityDirector.AlarmRemainingSeconds,
                    reason = CctvSecurityDirector.AlarmReason,
                },
                security = new
                {
                    known = profile.Known,
                    active = profile.Active,
                    tier = profile.TierLetter,
                    cap = profile.CapTier,
                    heat = profile.Heat,
                    heatTier = profile.HeatTier,
                    trips = profile.Trips,
                    shutdown = profile.Shutdown,
                    securityOff = profile.SecurityOff,
                    markedPlayer,
                    markRemainingSeconds,
                    detectionAllowed = SecurityTripDirector.DetectionAllowed,
                    graceRemainingSeconds = isHost ? (object)SecurityTripDirector.GraceRemainingServer : null,
                    sirenCooldownRemainingSeconds = isHost ? (object)SecurityTripDirector.SirenCooldownRemainingServer : null,
                    activeCameraCount,
                    activeCameras,
                },
                cameras,
                detections,
            };
        }
    }
}
