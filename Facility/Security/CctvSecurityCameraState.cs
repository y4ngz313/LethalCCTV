using UnityEngine;

namespace Y4NGZCompany.Facility.Security
{
    public sealed class CctvSecurityCameraState
    {
        public readonly int CameraIndex;
        public readonly Component CameraComponent;
        public readonly Transform Transform;
        public readonly string Label;

        public bool HasAlarmFixture;
        public bool IsSecurityActive;
        public bool IsBroken;
        public bool IsSuspicious;
        public float DetectionProgressSeconds;
        public float LastDetectionAt;
        public float LastSelectedAt;
        public GameNetcodeStuff.PlayerControllerB TrackedPlayer;
        public bool PresentationIsSuspicious;
        public GameNetcodeStuff.PlayerControllerB PresentationTrackedPlayer;

        // The host's sighting of this camera, server time, 0 for none. The host writes them in the
        // detection sweep; a client copies them from the MainframeSupport sighting list every tick.
        // They say HOW FAR a scan has got; the Presentation* probe fields below still say WHO this
        // peer sees. SightingDroneAlert is written and cleared with SightingLockUntil: true while a
        // lock whose trip sent a drone runs.
        public float SightingOnsetAt;
        public float SightingWindowSeconds;
        public float SightingLockUntil;
        public bool SightingDroneAlert;

        // Host only, server time, 0 for none: the lock end of this camera's last counted detection
        // trip while a trip cooldown applies. Until then the camera accrues no detection and trips
        // nothing. It outlives the lock when the camera leaves the active set, so a camera that
        // rejoins before it ends gets that same lock back.
        public float TripCooldownUntil;

        // Whether this client's sweep saw the *local* player in the cone, which is
        // not the same question as "is the local player the tracked player":
        // PresentationTrackedPlayer is only the nearest visible crew member, while
        // the alarm this camera is filling is per-camera, not per-player. A personal
        // alert keyed on the tracked player alone goes dark for the second person
        // standing in the same cone, who is just as detected.
        public bool PresentationSeesLocalPlayer;

        /// <summary>
        /// Non-null when a standing rule keeps this camera out of the security rotation for the
        /// round (#735: <see cref="CctvMainEntranceTileRule.ExclusionReason"/>). Unlike a broken
        /// camera it still streams and aims; it simply never hunts.
        /// </summary>
        public string SecurityExclusionReason;

        public bool Eligible => CameraComponent != null && Transform != null && !IsBroken && HasAlarmFixture
            && string.IsNullOrEmpty(SecurityExclusionReason);

        /// <summary>
        /// The presentation-facing "is this camera hunting me right now" flag (#563).
        ///
        /// IsSecurityActive alone answers only "is this camera in the rotation", and the
        /// director has a suppression state — Containment Breach — that stops the detection
        /// sweep while deliberately leaving the active set rotating. A lens, cone or HUD arc
        /// keyed on IsSecurityActive therefore keeps advertising a threat that cannot fire.
        /// Everything that *presents* detection
        /// reads this; the rotation and sweep motion itself still reads IsSecurityActive,
        /// because suppressed cameras are supposed to keep sweeping.
        /// </summary>
        public bool IsDetectionLive => IsSecurityActive && !CctvSecurityDirector.IsDetectionSuppressed;
        public bool IsSuspiciousForPresentation => PresentationIsSuspicious || IsSuspicious;
        public GameNetcodeStuff.PlayerControllerB TrackedPlayerForPresentation => PresentationTrackedPlayer ?? TrackedPlayer;
        public bool IsSpottingLocalPlayerForPresentation => PresentationSeesLocalPlayer && IsSuspiciousForPresentation;

        public CctvSecurityCameraState(int cameraIndex, Component cameraComponent, Transform transform, string label)
        {
            CameraIndex = cameraIndex;
            CameraComponent = cameraComponent;
            Transform = transform;
            Label = string.IsNullOrWhiteSpace(label) ? $"CAM_{cameraIndex:D2}" : label;
        }

        internal void ClearSuspicion()
        {
            ClearAuthoritativeSuspicion();
            ClearPresentationSuspicion();
        }

        // Ends a scan's onset; a lock runs to its own end (the director clears it on the paths
        // that take the camera out of the hunt).
        internal void ClearAuthoritativeSuspicion()
        {
            IsSuspicious = false;
            DetectionProgressSeconds = 0f;
            TrackedPlayer = null;
            SightingOnsetAt = 0f;
        }

        internal void ClearSighting()
        {
            SightingOnsetAt = 0f;
            SightingWindowSeconds = 0f;
            SightingLockUntil = 0f;
            SightingDroneAlert = false;
        }

        internal void ClearPresentationSuspicion()
        {
            PresentationIsSuspicious = false;
            PresentationTrackedPlayer = null;
            PresentationSeesLocalPlayer = false;
        }

        internal void SetPresentationSuspicion(
            GameNetcodeStuff.PlayerControllerB player,
            bool seesLocalPlayer)
        {
            PresentationIsSuspicious = player != null;
            PresentationTrackedPlayer = player;
            PresentationSeesLocalPlayer = player != null && seesLocalPlayer;
        }

        // 0..1 fraction of the detection window for presentation (lens strobe, warning beam, HUD
        // arc), from the host's sighting alone, so the host and every client read the same value
        // at the same server time (#1741 Y1). A running lock reads 1. Pass
        // CctvSecurityDirector.SecurityTimeSeconds().
        public float DetectionProgress01(float serverNow)
        {
            if (SightingLockUntil > serverNow)
                return 1f;
            if (SightingOnsetAt > 0f && SightingWindowSeconds > 0f)
                return Mathf.Clamp01((serverNow - SightingOnsetAt) / SightingWindowSeconds);
            return 0f;
        }

        // #1741 Y1: keeps a running lock. RotateActiveSet clears every camera this way before it
        // picks the new set, and a camera it keeps keeps its lock; the director clears the lock of
        // a camera that leaves the set.
        internal void ClearActive()
        {
            IsSecurityActive = false;
            ClearSuspicion();
        }

        internal void MarkBroken()
        {
            IsBroken = true;
            ClearActive();
            ClearSighting();
        }
    }
}
