using System;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Facility.Mainframe;
namespace Y4NGZCompany.Facility.Security
{
    public static class CctvSecurityDirector
    {
        private const float DetectionSweepIntervalSeconds = 0.1f;

        private static readonly List<CctvSecurityCameraState> Cameras = new List<CctvSecurityCameraState>();
        private static readonly List<int> ActiveIndexBuffer = new List<int>();
        private static float _nextRotationAt;
        private static bool? _lastAllCamerasPassive;
        private static bool? _lastDetectionAllowed;
        private static float _lastDetectionSweepAt = -1f;
        private static float _alarmEndsAt;
        private static string _alarmReason;
        private static bool _securityDisabledByMeltdown;
        private static bool _securityAlarmOwnsMainframeAlarm;

        // Per-frame memo for IsDetectionSuppressed (#563). Every lens, cone and HUD arc
        // asks the same question every frame, and one of its terms is a reflection probe.
        private static int _detectionSuppressedFrame = -1;
        private static bool _detectionSuppressedCached;

        internal static event Action RotationRefreshed;

        // Named for the effect rather than one cause: a facility meltdown and a round whose
        // security profile is unknown, inactive or switched off (#1741) suppress
        // detection-driven security identically, and everything downstream (the beam, the
        // beep, the spotting arc, the alarm fixtures) reads IsSecurityActive /
        // IsSuspiciousForPresentation and so falls out of this gate.
        public static bool IsSecurityDisabled =>
            _securityDisabledByMeltdown || !SecurityTripDirector.DetectionAllowed;
        public static bool IsTimedAlarmActive
        {
            get
            {
                MainframeSupport active = MainframeSupport.Active;
                return active != null ? active.IsSecurityAlarmActive : SecurityTimeSeconds() < _alarmEndsAt;
            }
        }

        internal const string BurstReason = "SECURITY BURST";
        internal const float BurstSeconds = 3f;
        internal static bool IsBurstAlarmActive => IsTimedAlarmActive && AlarmReason == BurstReason;
        internal static bool IsDisruptiveAlarmActive => IsTimedAlarmActive && AlarmReason != BurstReason;

        public static float AlarmRemainingSeconds
        {
            get
            {
                MainframeSupport active = MainframeSupport.Active;
                return active != null ? active.SecurityAlarmRemaining : Mathf.Max(0f, _alarmEndsAt - SecurityTimeSeconds());
            }
        }

        /// <summary>
        /// True whenever <see cref="Tick"/> will NOT reach <see cref="TickDetection"/> this
        /// frame — the single answer to "is any camera actually detecting right now".
        ///
        /// The conditions are exactly the early returns in Tick: the feature and passive
        /// switches, the meltdown and security-profile disable, and Containment Breach
        /// suppression. The last leaves the active set intact (cameras keep rotating and
        /// rendering), so presentation also needs this separate detection gate.
        ///
        /// Cached per frame because presentation reads it from several MonoBehaviour
        /// Update/LateUpdate loops per camera and the Containment Breach probe is a
        /// reflection call through ContractsBridge.
        /// </summary>
        public static bool IsDetectionSuppressed
        {
            get
            {
                int frame = Time.frameCount;
                if (_detectionSuppressedFrame == frame)
                    return _detectionSuppressedCached;

                _detectionSuppressedFrame = frame;
                CctvSecurityConfig config = CctvSecurityConfig.Current;
                _detectionSuppressedCached =
                    !config.Enabled
                    || config.AllCamerasPassive
                    || IsSecurityDisabled
                    || IsContainmentBreachContractActive();
                return _detectionSuppressedCached;
            }
        }

        public static string AlarmReason
        {
            get
            {
                MainframeSupport active = MainframeSupport.Active;
                return active != null ? active.SecurityAlarmReason : _alarmReason ?? string.Empty;
            }
        }

        internal static void ResetRound()
        {
            ClearAllSightings();
            Cameras.Clear();
            _nextRotationAt = 0f;
            _lastAllCamerasPassive = null;
            _lastDetectionAllowed = null;
            ResetDetectionSweepClock();
            _securityDisabledByMeltdown = false;
            _detectionSuppressedFrame = -1;
            _detectionSuppressedCached = false;
            CctvAlarmAwarenessPing.ResetRound();
            CctvMainEntranceTileRule.ResetRound();
            ClearSecurityAlarmTimer(turnOffMainframeIfOwned: true);
        }

        internal static void OnCamerasRegistered(IReadOnlyList<CctvSecurityCameraState> cameras)
        {
            Cameras.Clear();
            if (cameras != null)
            {
                for (int i = 0; i < cameras.Count; i++)
                    if (cameras[i] != null)
                        Cameras.Add(cameras[i]);
            }

            PruneSightingsServer();

            if (Cameras.Count == 0)
            {
                _nextRotationAt = 0f;
                ResetDetectionSweepClock();
                return;
            }

            if (_nextRotationAt <= 0f)
                RotateActiveSet(force: true, now: SecurityTimeSeconds());
        }

        internal static void Tick()
        {
            CctvSecurityConfig config = CctvSecurityConfig.Current;
            float now = SecurityTimeSeconds();
            bool detectionAllowed = SecurityTripDirector.DetectionAllowed;
            // #1741: SECURITY OFF (or the profile going away) ends a running lockdown drill and
            // the alarm's gate hold, as the pre-#1741 hack did. Every peer takes this edge from
            // the replicated profile; the cancel only touches local event and light state.
            if (_lastDetectionAllowed == true && !detectionAllowed)
                MainframeProtocolDirector.CancelForSecurityDisable();

            if (_lastAllCamerasPassive != config.AllCamerasPassive || _lastDetectionAllowed != detectionAllowed)
            {
                _detectionSuppressedFrame = -1;
                RotateActiveSet(force: true, now: now);
                ResetDetectionSweepClock();
            }

            if (!config.Enabled || IsSecurityDisabled || config.AllCamerasPassive)
            {
                ClearAllHostileCameraState();
                ClearSecurityAlarmTimer(turnOffMainframeIfOwned: true);
                ResetDetectionSweepClock();
                return;
            }

            bool isServer = CctvNetworkRole.IsServer();
            if (isServer && _alarmEndsAt > 0f && now >= _alarmEndsAt)
                ClearSecurityAlarmTimer(turnOffMainframeIfOwned: true);

            if (isServer && _alarmEndsAt > now && !_securityAlarmOwnsMainframeAlarm && MainframeSupport.Active != null && !MainframeSupport.Active.IsAlarmOn)
            {
                MainframeSupport.Active.SetAlarmServerSide(true);
                _securityAlarmOwnsMainframeAlarm = true;
            }

            StartAlarmBlackoutIfNeeded(config);

            if (isServer)
            {
                CctvAlarmAwarenessPing.Tick(now);
                if (now >= _nextRotationAt)
                    RotateActiveSet(force: false, now: now);
            }
            else
            {
                SyncReplicatedActiveSet(announceRotation: true);
                SyncReplicatedSightings();
            }

            // Containment Breach suppresses hostile CCTV security at the source:
            // cameras keep rotating and rendering (and the wave-pulse strobe still
            // reads on active lenses), but the detection sweep never runs and no
            // suspicion survives, so nothing can raise a detection alarm. Runs
            // identically on every machine off the shared contract state.
            if (IsContainmentBreachContractActive())
            {
                ClearAllSuspicionState();
                ResetDetectionSweepClock();
                return;
            }

            TickDetection(Time.unscaledTime);
        }

        private static bool IsContainmentBreachContractActive()
        {
            return ContractsBridge.IsContainmentBreachContractActive();
        }

        // Clears detection/suspicion on every camera without touching the active
        // set, so lenses drop any detection presentation but keep sweeping.
        private static void ClearAllSuspicionState()
        {
            bool isServer = CctvNetworkRole.IsServer();
            for (int i = 0; i < Cameras.Count; i++)
            {
                CctvSecurityCameraState state = Cameras[i];
                if (state == null) continue;
                state.ClearPresentationSuspicion();
                if (isServer)
                    state.ClearAuthoritativeSuspicion();
            }

            ClearAllSightings(resetTrips: false);
        }

        // Temporary suppression clears the wire and presentation, but proves no loss of sight.
        private static void ClearAllSightings(bool resetTrips = true)
        {
            for (int i = 0; i < Cameras.Count; i++)
            {
                CctvSecurityCameraState state = Cameras[i];
                if (state == null) continue;
                state.ClearSighting();
                if (!resetTrips) continue;
                state.CountedPlayers = null;
                state.TripCooldownUntil = 0f;
                state.RespotCooldownUntil = 0f;
            }

            if (!CctvNetworkRole.IsServer()) return;
            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier != null)
                carrier.ClearSightingsServer();
        }

        internal static int CalculateActiveCameraCount(int eligibleCount, CctvSecurityConfig config)
        {
            if (eligibleCount <= 0 || !config.Enabled || config.AllCamerasPassive) return 0;

            char riskTier = ContractsBridge.GetCurrentRiskTier();
            if (TryResolveTierRatio(config, riskTier, out float tierRatio))
            {
                // A ratio of zero is the operator saying "no hostile cameras on this
                // tier", not "as few as possible". The ActiveCameraMin floor below would
                // otherwise turn it back into one live camera and there would be no way
                // to configure a tier off. Checked before the floor, both here and on the
                // legacy path.
                if (tierRatio <= 0f) return 0;

                int tierCount = Mathf.Max(
                    config.ActiveCameraMin,
                    Mathf.CeilToInt(eligibleCount * tierRatio));
                // Risk-tier balance is a percentage of the full pool. The legacy
                // ActiveCameraMax cap applies only to the unknown-tier fallback.
                return Mathf.Clamp(tierCount, 0, eligibleCount);
            }

            if (config.ActiveCameraRatio <= 0f) return 0;

            int byRatio = Mathf.CeilToInt(eligibleCount * config.ActiveCameraRatio);
            int withMin = Mathf.Max(config.ActiveCameraMin, byRatio);
            int withMax = Mathf.Min(config.ActiveCameraMax, withMin);
            return Mathf.Clamp(withMax, 0, eligibleCount);
        }

        private static bool TryResolveTierRatio(CctvSecurityConfig config, char riskTier, out float ratio)
        {
            switch (char.ToUpperInvariant(riskTier))
            {
                // D only reaches here when Security Enabled - Risk D is turned on: with it off,
                // config.Enabled is already false and CalculateActiveCameraCount
                // returns 0 before asking for a ratio.
                case 'D': ratio = config.ActiveCameraRatioRiskD; return true;
                case 'C': ratio = config.ActiveCameraRatioRiskC; return true;
                case 'B': ratio = config.ActiveCameraRatioRiskB; return true;
                case 'A': ratio = config.ActiveCameraRatioRiskA; return true;
                case 'S': ratio = config.ActiveCameraRatioRiskS; return true;
                default: ratio = config.ActiveCameraRatio; return false;
            }
        }

        /// <summary>
        /// The siren, one of the trip responses <see cref="SecurityTripDirector"/> runs (#1741):
        /// the timed security alarm, the mainframe alarm it drives, the blackout, and one
        /// awareness ping at <paramref name="camera"/> when the alarm engages.
        /// </summary>
        internal static void RefreshAlarmTimer(Component camera, string reason)
        {
            if (!CctvNetworkRole.IsServer()) return;
            bool hasPosition = TryResolveCameraPosition(camera, out Vector3 position);
            SoundAlarm(reason, DescribeCamera(camera), hasPosition, position);
        }

        /// <summary>The siren for a trip with no camera behind it (a mainframe trip); the
        /// awareness ping goes off at <paramref name="position"/>.</summary>
        internal static void SoundAlarmAt(Vector3 position, string reason, string source)
        {
            SoundAlarm(reason, source, hasPingPosition: true, pingPosition: position);
        }

        private static void SoundAlarm(string reason, string source, bool hasPingPosition, Vector3 pingPosition)
        {
            if (!CctvNetworkRole.IsServer()) return;
            // Containment Breach: the security alarm system is inactive for the
            // contract's duration — no trip may start or refresh the timed alarm. The
            // wave-start pulse is purely presentational and never routes through here.
            if (IsContainmentBreachContractActive()) return;

            CctvSecurityConfig config = CctvSecurityConfig.Current;
            if (config.AllCamerasPassive) return;

            // Engage edge, evaluated before the timer is written: a refresh while the
            // alarm is still ringing must not re-ping. One ping per alarm episode.
            bool burst = reason == BurstReason;
            if (burst && IsTimedAlarmActive) return;
            bool engageSiren = !burst && !IsDisruptiveAlarmActive;
            float duration = burst ? BurstSeconds : config.AlarmDurationSeconds;
            _alarmEndsAt = SecurityTimeSeconds() + duration;
            _alarmReason = string.IsNullOrWhiteSpace(reason) ? "SECURITY CAMERA" : reason;
            MainframeSupport activeMainframe = MainframeSupport.Active;
            if (activeMainframe != null)
            {
                activeMainframe.SetSecurityAlarmServerSide(_alarmEndsAt, _alarmReason);
                bool alreadyOwned = _securityAlarmOwnsMainframeAlarm;
                bool alreadyOn = activeMainframe.IsAlarmOn;
                if (alreadyOwned || !alreadyOn)
                {
                    activeMainframe.SetAlarmServerSide(true);
                    _securityAlarmOwnsMainframeAlarm = true;
                }
                else
                {
                    _securityAlarmOwnsMainframeAlarm = false;
                }
            }
            else
            {
                _securityAlarmOwnsMainframeAlarm = false;
            }
            StartAlarmBlackoutIfNeeded(config);
            CctvModuleConfig.Log?.LogInfo($"[MoonContracts.CctvSecurity] Alarm refreshed reason='{_alarmReason}' camera='{source}' duration={duration:0.0}s.");

            if (engageSiren && hasPingPosition)
                CctvAlarmAwarenessPing.EmitForAlarmEngage(pingPosition, source, config);
        }

        private static bool TryResolveCameraPosition(Component camera, out Vector3 position)
        {
            CctvSecurityCameraState state = CctvSecurityCameraRegistry.Find(camera);
            Transform transform = state?.Transform ?? (camera != null ? camera.transform : null);
            if (transform == null)
            {
                position = Vector3.zero;
                return false;
            }

            position = transform.position;
            return true;
        }

        internal static void SilenceSecurityAlarm()
        {
            if (!CctvNetworkRole.IsServer()) return;
            ClearSecurityAlarmTimer(turnOffMainframeIfOwned: true);
        }

        internal static void ReleaseMainframeAlarmOwnership()
        {
            _securityAlarmOwnsMainframeAlarm = false;
        }

        // FacilityMeltdown's apparatus pull, via FacilityMeltdownCompat. Meltdown raises
        // its listener from inside its own ClientRpc, so this runs on every client and
        // each machine gates its own presentation — no netcode of ours involved.
        //
        // Safe to run everywhere: ClearSecurityAlarmTimer keeps its mainframe writes
        // behind CctvNetworkRole.IsServer, ClearAllHostileCameraState is local camera state, and
        // CancelForSecurityDisable only tears down local event state and restores the
        // local light pulse.
        //
        // The alarm *fixtures* are deliberately not silenced here. They stop being
        // security indicators and become meltdown warning lights instead, which
        // InteriorAlarmFixture handles on its own meltdown branch.
        internal static void OnFacilityMeltdownStarted()
        {
            if (_securityDisabledByMeltdown) return;

            _securityDisabledByMeltdown = true;
            ClearSecurityAlarmTimer(turnOffMainframeIfOwned: true);
            ClearAllHostileCameraState();
            MainframeProtocolDirector.CancelForSecurityDisable();
            CctvModuleConfig.Log?.LogInfo("[MoonContracts.CctvSecurity] Facility meltdown started; hostile CCTV security disabled for the round.");
        }

        internal static void OnCameraBroken(CctvSecurityCameraState state)
        {
            if (state == null || state.IsBroken) return;
            bool wasActive = state.IsSecurityActive;
            Transform transform = state.Transform;
            Vector3 position = transform != null ? transform.position : Vector3.zero;
            state.MarkBroken();
            OnCameraEligibilityChanged(state);

            // D-A2: breaking an active camera is a security trip at the camera, not a siren of its own.
            if (wasActive && transform != null && CctvNetworkRole.IsServer())
                SecurityTripDirector.ReportCameraSabotageServer(state.CameraComponent, position);
        }

        // Remote shutdown via CctvSupportApi.TryDisableCamera (Field Mechanic hack).
        // Same terminal state as sabotage minus the security trip: a hack takes the
        // camera down quietly.
        internal static void OnCameraRemotelyDisabled(CctvSecurityCameraState state)
        {
            if (state == null || state.IsBroken) return;
            state.MarkBroken();
            OnCameraEligibilityChanged(state);
        }

        internal static void OnCameraEligibilityChanged(CctvSecurityCameraState state)
        {
            if (state == null) return;
            if (!state.Eligible)
                state.ClearActive();

            CctvSecurityConfig config = CctvSecurityConfig.Current;
            if (!config.Enabled || IsSecurityDisabled)
            {
                ClearAllHostileCameraState();
                return;
            }

            RotateActiveSet(force: true, now: SecurityTimeSeconds());
        }

        private static void RotateActiveSet(bool force, float now)
        {
            CctvSecurityConfig config = CctvSecurityConfig.Current;
            _lastAllCamerasPassive = config.AllCamerasPassive;
            _lastDetectionAllowed = SecurityTripDirector.DetectionAllowed;
            _nextRotationAt = now + config.RotationSeconds;
            if (!config.Enabled || config.AllCamerasPassive || IsSecurityDisabled)
            {
                ClearAllHostileCameraState();
                return;
            }

            // #735: the main-entrance tile's camera never joins the rotation. Applied here, on
            // every rotation, because the dungeon and supplementary cameras can both arrive
            // after registration; the rule caches per round so this is a no-op after the first
            // successful pass.
            CctvMainEntranceTileRule.Apply(Cameras);

            // #1741: the host picks the set and replicates it; a client shows exactly that
            // set rather than re-deriving it from a seed and a clock it may not share.
            if (!CctvNetworkRole.IsServer())
            {
                SyncReplicatedActiveSet(announceRotation: false);
                // #1741 Y1: the sightings with the set, so a lens that steps before the next Tick
                // adopts a running scan or lock silently instead of ticking or toning for it.
                SyncReplicatedSightings();
                return;
            }

            var eligible = new List<CctvSecurityCameraState>();
            for (int i = 0; i < Cameras.Count; i++)
                if (Cameras[i] != null && Cameras[i].Eligible)
                    eligible.Add(Cameras[i]);

            int count = CalculateActiveCameraCount(eligible.Count, config);
            bool inGrace = SecurityTripDirector.IsInGraceServer;
            for (int i = 0; i < Cameras.Count; i++)
            {
                CctvSecurityCameraState state = Cameras[i];
                if (state == null) continue;

                // #1741 Y1: ClearActive restarts the camera's detection from zero, so a scan it was
                // running restarts too, at a fresh onset, rather than ending: a camera the rotation
                // keeps sends that as one change and its lens keeps scanning, and the next sweep
                // ends it if the player is gone. No camera scans in a grace.
                float onsetAt = state.SightingOnsetAt;
                GameNetcodeStuff.PlayerControllerB tracked = state.TrackedPlayer;
                state.ClearActive();
                if (onsetAt > 0f && !inGrace)
                {
                    state.SightingOnsetAt = Mathf.Max(0.001f, now);
                    if (tracked != null)
                        state.SightingWindowSeconds =
                            config.DetectionSeconds * CctvSupportApi.ResolveDetectionTimeMultiplier(tracked);
                }
            }

            if (count > 0)
            {
                int seed = BuildRotationSeed(force, now);
                eligible.Sort((a, b) => ScoreForRotation(a, seed, now).CompareTo(ScoreForRotation(b, seed, now)));
                for (int i = 0; i < count && i < eligible.Count; i++)
                {
                    eligible[i].IsSecurityActive = true;
                    eligible[i].LastSelectedAt = now;
                }
            }

            // #1741 Y1: a camera that left the set loses its sighting and lock. One the rotation
            // kept keeps a running lock until it ends, and a scan restarted above. One that rejoins
            // inside its trip cooldown is locked again until the cooldown ends.
            for (int i = 0; i < Cameras.Count; i++)
            {
                CctvSecurityCameraState state = Cameras[i];
                if (state == null) continue;
                if (!state.IsSecurityActive)
                {
                    state.ClearSighting();
                }
                else if (state.TripCooldownUntil > Mathf.Max(now, state.SightingLockUntil))
                {
                    state.SightingOnsetAt = 0f;
                    state.SightingLockUntil = state.TripCooldownUntil;
                    state.SightingDroneAlert = false;
                }
                PublishSightingServer(state, now);
            }

            PublishActiveSet();
            if (!force)
                RotationRefreshed?.Invoke();
        }

        private static void PublishActiveSet()
        {
            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier == null) return;

            ActiveIndexBuffer.Clear();
            for (int i = 0; i < Cameras.Count; i++)
                if (Cameras[i] != null && Cameras[i].IsSecurityActive)
                    ActiveIndexBuffer.Add(Cameras[i].CameraIndex);
            carrier.WriteActiveCamerasServer(ActiveIndexBuffer);
        }

        // Client side of the replicated active set. A change between two non-empty sets is
        // the host's rotation, so the lenses get the same rotation cue the host's do.
        private static void SyncReplicatedActiveSet(bool announceRotation)
        {
            MainframeSupport carrier = MainframeSupport.Active;
            bool published = carrier != null && carrier.ActiveCamerasPublished;
            bool changed = false;
            bool hadActive = false;
            bool hasActive = false;
            for (int i = 0; i < Cameras.Count; i++)
            {
                CctvSecurityCameraState state = Cameras[i];
                if (state == null) continue;

                bool active = published && state.Eligible && carrier.IsCameraActiveReplicated(state.CameraIndex);
                hadActive |= state.IsSecurityActive;
                hasActive |= active;
                if (state.IsSecurityActive == active) continue;

                changed = true;
                if (active)
                    state.IsSecurityActive = true;
                else
                    state.ClearActive();
            }

            if (announceRotation && changed && hadActive && hasActive)
                RotationRefreshed?.Invoke();
        }

        // #1741 Y1: client side of the replicated sightings. Each state takes its camera's entry,
        // or zeros when there is none or no carrier, so a late joiner's first tick fills them all.
        private static void SyncReplicatedSightings()
        {
            MainframeSupport carrier = MainframeSupport.Active;
            for (int i = 0; i < Cameras.Count; i++)
            {
                CctvSecurityCameraState state = Cameras[i];
                if (state == null) continue;

                if (carrier != null && carrier.TryGetSighting(state.CameraIndex, out CctvSightingEntry entry))
                {
                    state.SightingOnsetAt = entry.OnsetAt;
                    state.SightingWindowSeconds = entry.WindowSeconds;
                    state.SightingLockUntil = entry.LockUntil;
                    state.SightingDroneAlert = entry.DroneAlert;
                    state.ReplicatedExcludedSlots = entry.ExcludedSlots;
                }
                else
                {
                    state.ClearSighting();
                }
            }
        }

        /// <summary>
        /// #1741 Y1: the host's one write path for a camera's sighting. An expired lock with no
        /// onset is dropped here, and the carrier skips a write that changes nothing, so a caller
        /// may publish on every sweep and the list still changes once per edge.
        /// </summary>
        private static void PublishSightingServer(CctvSecurityCameraState state, float serverNow)
        {
            if (state.SightingOnsetAt <= 0f && state.SightingLockUntil <= serverNow)
                state.ClearSighting();

            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier != null)
                carrier.WriteSightingServer(state.CameraIndex, state.SightingOnsetAt, state.SightingWindowSeconds,
                    state.SightingLockUntil, state.SightingDroneAlert, state.ScanExclusions());
        }

        /// <summary>
        /// A counted camera-detection trip locks the camera that tripped until
        /// <paramref name="graceEndsAt"/> or <paramref name="cooldownEndsAt"/>, whichever is later
        /// (server time): the scan stops and the lens holds solid. While a trip cooldown applies
        /// (<paramref name="cooldownEndsAt"/> still ahead) the camera accrues no detection and trips
        /// nothing until that same lock end; inside the grace no camera does anyway.
        /// <paramref name="droneAlert"/> is true when the trip sent a drone, so the lock plays the
        /// drone alert instead of the lock tone on every peer. A trip whose response disabled
        /// security (a meltdown) locks nothing. <see cref="SecurityTripDirector"/> calls it only for
        /// a counted detection trip; sabotage and mainframe trips never lock. Host only.
        /// </summary>
        internal static void LockCameraServer(Component camera, float graceEndsAt, float cooldownEndsAt, bool droneAlert)
        {
            if (camera == null || !CctvNetworkRole.IsServer() || IsSecurityDisabled) return;
            float serverNow = SecurityTimeSeconds();
            float lockUntil = Mathf.Max(graceEndsAt, cooldownEndsAt);
            if (lockUntil <= serverNow) return;

            for (int i = 0; i < Cameras.Count; i++)
            {
                CctvSecurityCameraState state = Cameras[i];
                if (state == null || state.CameraComponent != camera) continue;

                state.TripCooldownUntil = cooldownEndsAt > serverNow ? lockUntil : 0f;
                state.RespotCooldownUntil = 0f;
                state.ClearSuspicion();
                state.SightingLockUntil = lockUntil;
                state.SightingDroneAlert = droneAlert;
                PublishSightingServer(state, serverNow);
                return;
            }
        }

        // #1741 Y1: an entry whose camera left the registry would otherwise outlive it on the wire.
        private static void PruneSightingsServer()
        {
            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier == null || !CctvNetworkRole.IsServer()) return;

            for (int i = carrier.SightingCount - 1; i >= 0; i--)
            {
                int cameraIndex = carrier.SightingAt(i).CameraIndex;
                if (!HasCamera(cameraIndex))
                    carrier.WriteSightingServer(cameraIndex, 0f, 0f, 0f, false);
            }
        }

        private static bool HasCamera(int cameraIndex)
        {
            for (int i = 0; i < Cameras.Count; i++)
                if (Cameras[i] != null && Cameras[i].CameraIndex == cameraIndex)
                    return true;
            return false;
        }

        private static int ScoreForRotation(CctvSecurityCameraState state, int seed, float now)
        {
            unchecked
            {
                int value = state.CameraIndex * 73856093 ^ seed * 19349663;
                float recentSelectionWindow = CctvSecurityConfig.Current.RotationSeconds * (2f / 3f);
                if (state.LastSelectedAt > 0f && now - state.LastSelectedAt < recentSelectionWindow)
                    value += 100000000;
                return value;
            }
        }

        private static int BuildRotationSeed(bool force, float now)
        {
            int mapSeed = StartOfRound.Instance != null ? StartOfRound.Instance.randomMapSeed : 0;
            float rotationSeconds = Mathf.Max(1f, CctvSecurityConfig.Current.RotationSeconds);
            int bucket = Mathf.FloorToInt(now / rotationSeconds);
            return mapSeed ^ (bucket * 397) ^ (force ? 0x4C0C : 0);
        }

        private static void TickDetection(float now)
        {
            if (_lastDetectionSweepAt < 0f || now < _lastDetectionSweepAt)
            {
                _lastDetectionSweepAt = now;
                RunDetectionSweep(0f, now);
                return;
            }

            float elapsed = Mathf.Max(0f, now - _lastDetectionSweepAt);
            if (elapsed < DetectionSweepIntervalSeconds)
                return;

            _lastDetectionSweepAt = now;
            RunDetectionSweep(elapsed, now);
        }

        private const float UncountedTripRespotCooldownSeconds = 1.5f;

        private static void RunDetectionSweep(float elapsed, float now)
        {
            CctvSecurityConfig config = CctvSecurityConfig.Current;
            bool isServer = CctvNetworkRole.IsServer();
            float serverNow = SecurityTimeSeconds();
            MainframeSupport carrier = MainframeSupport.Active;
            // A counted trip opens a grace window in which no camera accrues or lights hostile presentation.
            bool inGrace = isServer
                ? SecurityTripDirector.IsInGraceServer
                : (carrier != null && carrier.GraceEndsAt > serverNow);
            for (int i = 0; i < Cameras.Count; i++)
            {
                CctvSecurityCameraState state = Cameras[i];
                if (state == null || !state.IsSecurityActive || !state.Eligible)
                {
                    state?.ClearPresentationSuspicion();
                    if (isServer && state != null)
                    {
                        state.ClearAuthoritativeSuspicion();
                        PublishSightingServer(state, serverNow);
                    }
                    continue;
                }

                bool inCooldownOrLock = state.SightingLockUntil > serverNow ||
                    (isServer && (state.TripCooldownUntil > serverNow || state.RespotCooldownUntil > serverNow));
                // Only the host opens a scan. An idle client must not keep warning the player
                // after a counted sighting's lock expires. A cooling host still observes breaks.
                bool canScan = !inGrace && !inCooldownOrLock && (isServer || state.SightingOnsetAt > 0f);
                int excludedBefore = state.CountedPlayers?.Count ?? 0;
                if (!CctvDetectionProbe.TryFindVisiblePlayer(
                        state, now, canScan, out GameNetcodeStuff.PlayerControllerB player, out bool sawLocalPlayer))
                {
                    state.ClearPresentationSuspicion();
                    if (isServer)
                    {
                        if (canScan)
                            state.DecayDetectionOutOfSight(elapsed);
                        else
                            state.ClearAuthoritativeSuspicion();
                        PublishSightingServer(state, serverNow);
                    }
                    continue;
                }

                state.SetPresentationSuspicion(player, sawLocalPlayer);
                if (!isServer) continue;

                bool freshOnsetThisSweep = state.SightingOnsetAt <= 0f;
                state.TrackedPlayer = player;
                state.IsSuspicious = true;
                state.LastDetectionAt = now;

                // Chameleon-style companion upgrades stretch the detection window per player.
                float multiplier = CctvSupportApi.ResolveDetectionTimeMultiplier(player);
                if (freshOnsetThisSweep)
                {
                    // If partial progress remains from a brief LOS break, resume after the 0.5s warning grace;
                    // otherwise start a fresh 0.5s warning grace + scan window from serverNow.
                    float backdate = state.DetectionProgressSeconds > 0f
                        ? CctvSecurityCameraState.InitialSightingGraceSeconds + state.DetectionProgressSeconds * multiplier
                        : state.SightingGraceElapsedSeconds;
                    state.SightingOnsetAt = Mathf.Max(0.001f, serverNow - backdate);
                    state.SightingWindowSeconds = config.DetectionSeconds * multiplier;
                    state.SightingLockUntil = 0f;
                    state.SightingDroneAlert = false;
                    PublishSightingServer(state, serverNow);
                }
                else
                {
                    // A player can become eligible again while another player's scan continues.
                    if (excludedBefore != (state.CountedPlayers?.Count ?? 0))
                        PublishSightingServer(state, serverNow);
                    float remainingGrace = CctvSecurityCameraState.InitialSightingGraceSeconds - state.SightingGraceElapsedSeconds;
                    float scanStep = elapsed;
                    if (remainingGrace > 0f)
                    {
                        float graceConsumed = Mathf.Min(remainingGrace, scanStep);
                        state.SightingGraceElapsedSeconds += graceConsumed;
                        scanStep -= graceConsumed;
                    }

                    if (scanStep > 0f)
                        state.DetectionProgressSeconds += scanStep / multiplier;
                }

                if (state.DetectionProgressSeconds >= config.DetectionSeconds)
                {
                    bool counted = SecurityTripDirector.ReportCameraDetectionServer(state.CameraComponent, player);
                    // A meltdown the trip's response started has already cleared every camera.
                    if (IsSecurityDisabled)
                        return;

                    if (counted)
                        state.RecordTrip(player);
                    state.ClearSuspicion();
                    inGrace = SecurityTripDirector.IsInGraceServer;
                    if (counted && inGrace)
                    {
                        // Clear suspicion on sibling cameras already visited earlier in this sweep so
                        // their red warning cones, HUD arcs, and scan blinks stop on the exact trip tick.
                        for (int j = 0; j < i; j++)
                        {
                            CctvSecurityCameraState sibling = Cameras[j];
                            if (sibling == null) continue;
                            sibling.ClearSuspicion();
                            PublishSightingServer(sibling, serverNow);
                        }
                    }
                    else if (!counted && state.SightingLockUntil <= serverNow)
                    {
                        state.RespotCooldownUntil = serverNow + UncountedTripRespotCooldownSeconds;
                        state.SightingLockUntil = 0f;
                        state.SightingDroneAlert = false;
                        PublishSightingServer(state, serverNow);
                    }
                    else if (state.SightingLockUntil <= serverNow)
                    {
                        PublishSightingServer(state, serverNow);
                    }
                }
            }
        }

        private static void ClearSecurityAlarmTimer(bool turnOffMainframeIfOwned)
        {
            bool ownedMainframeAlarm = _securityAlarmOwnsMainframeAlarm;
            _alarmEndsAt = 0f;
            _alarmReason = null;
            _securityAlarmOwnsMainframeAlarm = false;

            MainframeSupport activeMainframe = MainframeSupport.Active;
            if (activeMainframe != null && CctvNetworkRole.IsServer())
            {
                activeMainframe.ClearSecurityAlarmServerSide();
                if (turnOffMainframeIfOwned && ownedMainframeAlarm)
                    activeMainframe.SetAlarmServerSide(false);
            }
        }

        private static void ClearAllHostileCameraState()
        {
            for (int i = 0; i < Cameras.Count; i++)
                if (Cameras[i] != null)
                    Cameras[i].ClearActive();

            ClearAllSightings(resetTrips: IsSecurityDisabled);
            if (!CctvNetworkRole.IsServer()) return;
            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier != null)
                carrier.ClearActiveCamerasServer();
        }

        private static void ResetDetectionSweepClock()
        {
            _lastDetectionSweepAt = -1f;
        }

        private static void StartAlarmBlackoutIfNeeded(CctvSecurityConfig config)
        {
            if (!IsDisruptiveAlarmActive) return;
            CctvSecurityLightPulse.StartPulse(Mathf.Max(config.AlarmBlackoutSeconds, AlarmRemainingSeconds));
        }

        private static string DescribeCamera(Component camera)
        {
            CctvSecurityCameraState state = CctvSecurityCameraRegistry.Find(camera);
            return state != null ? state.Label : "<unknown>";
        }

        internal static float SecurityTimeSeconds()
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && manager.IsListening)
                return (float)manager.ServerTime.Time;
            return Time.unscaledTime;
        }
    }
}
