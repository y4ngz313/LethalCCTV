using System;
using System.Collections.Generic;
using System.Text;
using GameNetcodeStuff;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Facility.Interior;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCompany.RoundSetup;
namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// Round security profile, heat and trip ladder. The host rolls the profile once
    /// per landing, counts trips into heat and runs each counted trip's rung of responses;
    /// every peer publishes the replicated profile each frame. Everything the host keeps here
    /// is per round; only the once-per-session log latches and the debug force for later
    /// landings outlive a reset.
    /// </summary>
    internal static class SecurityTripDirector
    {
        private const string LogPrefix = "[MoonContracts.CctvSecurity] ";
        private const string CameraSirenReason = "SECURITY CAMERA";
        private const string MainframeSirenReason = "SECURITY EVENT";
        private const int DefaultCapTier = 4;

        private static readonly SecurityResponseKind[] ResponseKinds =
            (SecurityResponseKind[])Enum.GetValues(typeof(SecurityResponseKind));
        private static readonly HashSet<string> LoggedUnknownKinds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static bool _missingDroneLogged;

        // Host round state. _heat is null until this round's roll.
        private static SecurityHeatModel _heat;
        private static SecurityResponseLadder _ladder;
        private static bool _active;
        private static string _tierLetter = "?";
        private static int _capTier = DefaultCapTier;
        private static bool _shutdown;
        private static bool _securityOff;
        private static int _writtenHeat;
        private static int _heatTier;
        private static float _sirenEndsAt;
        private static bool _burstNeedsDecay;
        private static float _sirenCooldownUntil;
        // The meltdown response asks FacilityMeltdown at most once per round; the failure it got, if any.
        private static bool _meltdownAsked;
        private static string _meltdownFailure;
        // #1760 W14-B: set by the first host tick with the ship landed after this round's roll.
        private static bool _landingRechecked;
        // Host debug force for a later landing's roll (true = on). Outside the round state: the
        // SetShipReadyToLand reset runs in orbit, after a value for the next landing may be set.
        internal static readonly RoundSetupForce<bool> ForcedSecurity = new RoundSetupForce<bool>();
        // The force this round's roll or SetNow applied: true on, false off, null none.
        private static bool? _forcedThisRound;

        internal static bool DetectionAllowed
        {
            get
            {
                SecurityProfile profile = CctvSecurityState.Current;
                return profile.Known && profile.Active && !profile.SecurityOff;
            }
        }

        /// <summary>Host only: the force this round's roll or a debug SetNow applied, null for none.</summary>
        internal static bool? ForcedThisRoundServer => _forcedThisRound;

        /// <summary>True on the host while this round is forced on; it passes the host's Security Enabled switches.</summary>
        internal static bool ForcedOnThisRoundServer => _forcedThisRound == true && CctvNetworkRole.IsServer();

        internal static bool HasRolledServer => _heat != null;
        internal static bool ActiveServer => _active;
        internal static bool SecurityOffServer => _securityOff;

        internal static bool IsInGraceServer => _heat != null && _heat.InGrace(MainframeSupport.ServerTimeNow());

        /// <summary>Host only; zero on clients and outside a grace window.</summary>
        internal static float GraceRemainingServer => _heat != null ? _heat.GraceRemaining(MainframeSupport.ServerTimeNow()) : 0f;

        /// <summary>Host only; zero on clients and when no siren cooldown is running.</summary>
        internal static float SirenCooldownRemainingServer =>
            _sirenCooldownUntil > 0f ? Mathf.Max(0f, _sirenCooldownUntil - MainframeSupport.ServerTimeNow()) : 0f;

        internal static void RollProfileServer(int spawnedStashes, bool stashesEnabled)
        {
            if (!CctvNetworkRole.IsServer())
                return;

            if (_heat != null)
            {
                Log($"SECURITY_PROFILE already rolled this round (tier={_tierLetter} active={Flag(_active)}); the repeat roll is ignored.");
                return;
            }

            // A forced value replaces the no-contract skip, the Security Enabled switches and the
            // draw. A moon that never takes a contract otherwise never gets security: the roll keeps
            // its bookkeeping (repeat guard, published inactive profile) without the lottery.
            bool forced = ForcedSecurity.TryUse(out bool forcedOn);
            _forcedThisRound = forced ? forcedOn : (bool?)null;
            SelectableLevel level = ResolveCurrentLevel();
            bool noContractMoon = !forced && level != null && ContractsBridge.IsNoContractLevel(level);
            char tier = ContractsBridge.GetCurrentRiskTier();
            string tierLetter = CctvSecurityConfig.ResolveTierLetter(tier);
            bool enabled = !noContractMoon && CctvSecurityConfig.ResolveEnabledForTier(tier);
            float chance = enabled ? CctvSecurityConfig.ResolveActiveChanceForTier(tier) : 0f;
            int seed = InteriorSupportSpawner.BuildSecurityLotterySeed();
            string ladderText = CctvSecurityConfig.ResolveTripResponsesForTier(tier) ?? string.Empty;

            _active = forced ? forcedOn : enabled && SecurityLottery.RollActive(seed, chance);
            _tierLetter = tierLetter;
            _capTier = SecurityLottery.CapTierForStashCount(spawnedStashes, stashesEnabled);
            _ladder = SecurityResponseLadder.Parse(ladderText);
            _heat = new SecurityHeatModel(
                CctvSecurityConfig.HeatGraceSeconds,
                CctvSecurityConfig.HeatDecayDelaySeconds,
                CctvSecurityConfig.HeatDecayPerSecond);
            _shutdown = false;
            _securityOff = false;
            _heatTier = 0;
            LogUnknownKinds(tierLetter);

            if (MainframeSupport.Active == null)
                CctvModuleConfig.Log?.LogWarning(LogPrefix + "SECURITY_PROFILE has no MainframeSupport carrier; clients will read the profile as unknown.");
            WriteProfile();
            if (noContractMoon)
            {
                Log($"SECURITY_PROFILE skipped: no-contract moon {level.PlanetName}; security stays inactive.");
                return;
            }

            string forcedText = forced ? (forcedOn ? " forced=on" : " forced=off") : string.Empty;
            Log($"SECURITY_PROFILE tier={tierLetter} active={Flag(_active)}{forcedText} chance={chance:0.##} seed={seed} stashes={spawnedStashes} cap={_capTier} ladder={ladderText}");
        }

        // The landed level, resolved as InteriorSupportSpawner's selection seed resolves it.
        private static SelectableLevel ResolveCurrentLevel()
        {
            StartOfRound start = StartOfRound.Instance;
            if (start != null && start.currentLevel != null)
                return start.currentLevel;

            RoundManager round = RoundManager.Instance;
            return round != null ? round.currentLevel : null;
        }

        internal static bool ReportTripServer(ulong playerClientId, Vector3 position, SecurityTripOrigin origin)
        {
            return ReportTrip(playerClientId, position, origin, null, out _);
        }

        /// <summary>A camera's detection reached its threshold on <paramref name="player"/>. The
        /// siren, if the rung has one, sounds at that camera. A counted trip locks that camera until
        /// the grace it opened or the camera's own trip cooldown ends, whichever is later, as a drone
        /// alert when its rung sent a drone. Returns true when the trip was counted.</summary>
        internal static bool ReportCameraDetectionServer(Component camera, PlayerControllerB player)
        {
            if (player == null)
                return false;

            if (!ReportTrip(player.playerClientId, player.transform.position, SecurityTripOrigin.Camera, camera, out bool droneSent))
                return false;

            float now = MainframeSupport.ServerTimeNow();
            CctvSecurityDirector.LockCameraServer(camera, now + _heat.GraceRemaining(now),
                now + CctvSecurityConfig.CameraTripCooldownSeconds, droneSent);
            return true;
        }

        /// <summary>D-A2: breaking an active camera trips at the camera, charged to the nearest
        /// living player inside the facility.</summary>
        internal static void ReportCameraSabotageServer(Component camera, Vector3 cameraPosition)
        {
            if (!CctvNetworkRole.IsServer())
                return;

            if (!TryFindNearestInsidePlayer(cameraPosition, out PlayerControllerB player))
            {
                Log("SECURITY_TRIP_IGNORED origin=Camera reason=no-player-inside (camera sabotage).");
                return;
            }

            ReportTrip(player.playerClientId, cameraPosition, SecurityTripOrigin.Camera, camera, out _);
        }

        internal static void ApplySecurityOffServer()
        {
            if (!CctvNetworkRole.IsServer() || _securityOff)
                return;

            bool wasShutdown = _shutdown;
            _securityOff = true;
            _shutdown = false;
            if (_heat != null)
                _heat.Zero();
            _heatTier = 0;
            WriteProfile();

            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier != null)
            {
                carrier.SetShutdownDoorsLockedServer(false);
                carrier.ClearActiveCamerasServer();
                carrier.ClearSightingsServer();
            }

            CctvSecurityDirector.SilenceSecurityAlarm();
            _sirenEndsAt = 0f;
            _burstNeedsDecay = false;
            _sirenCooldownUntil = 0f;

            for (int i = 0; i < ResponseKinds.Length; i++)
            {
                if (!SecurityResponders.TryGet(ResponseKinds[i], out ISecurityResponder responder) || responder == null)
                    continue;

                try
                {
                    responder.RecallAll();
                }
                catch (Exception ex)
                {
                    CctvModuleConfig.Log?.LogWarning($"{LogPrefix}SECURITY_OFF recall of {ResponseKinds[i]} failed: {ex}");
                }
            }

            SecurityShutdownService.EndServer();
            SecurityMarkService.ClearServer();
            Log($"SECURITY_OFF heat=0 trips={(_heat != null ? _heat.Trips : 0)} wasShutdown={Flag(wasShutdown)}");
        }

        /// <summary>Host debug: security on for the rest of this rolled round with Security Off
        /// cleared. What SECURITY OFF switched off in the world (hazards, the used mainframe action,
        /// recalled drones) stays as it is.</summary>
        internal static void ApplySecurityOnServer()
        {
            if (!CctvNetworkRole.IsServer() || _heat == null)
                return;

            _active = true;
            _securityOff = false;
            _forcedThisRound = true;
            WriteProfile();
            Log($"SECURITY_FORCED_ON tier={_tierLetter} heat={_writtenHeat} trips={_heat.Trips}");
        }

        /// <summary>Host debug: this rolled round is forced off, which ends the host's Security
        /// Enabled pass. An active round gets SECURITY OFF; an inactive or already-off round stays
        /// as it is.</summary>
        internal static void ApplyForcedOffServer()
        {
            if (!CctvNetworkRole.IsServer() || _heat == null)
                return;

            _forcedThisRound = false;
            if (_active && !_securityOff)
                ApplySecurityOffServer();
        }

        internal static void Tick()
        {
            MainframeSupport carrier = MainframeSupport.Active;
            CctvSecurityState.Publish(carrier != null ? carrier.ReadProfile() : SecurityProfile.Unknown);

            if (_heat == null || !CctvNetworkRole.IsServer())
                return;

            if (!_landingRechecked)
                RecheckNoContractAfterLanding();

            float now = MainframeSupport.ServerTimeNow();
            UpdateSirenCooldown(now);
            if (!_active || _securityOff)
                return;

            TickHeat(now);
            int heat = Mathf.FloorToInt(_heat.Heat);
            if (heat != _writtenHeat)
                WriteProfile();

            int tier = _heat.HeatTier;
            if (tier == _heatTier)
                return;

            _heatTier = tier;
            Log($"SECURITY_HEAT heat={heat} tier={tier}");
        }

        internal static void ResetRound()
        {
            _heat = null;
            _ladder = null;
            _active = false;
            _tierLetter = "?";
            _capTier = DefaultCapTier;
            _shutdown = false;
            _securityOff = false;
            _writtenHeat = 0;
            _heatTier = 0;
            _sirenEndsAt = 0f;
            _burstNeedsDecay = false;
            _sirenCooldownUntil = 0f;
            _meltdownAsked = false;
            _meltdownFailure = null;
            _landingRechecked = false;
            _forcedThisRound = null;
            CctvSecurityState.Reset();
        }

        // The roll can run before touchdown, and Core's special-moon rule only sees a drop-off desk
        // while the ship is landed, so the first visit to a desk-only moon can roll active. The
        // first landed tick asks again once and turns an active profile inactive, unless the round
        // is forced on.
        private static void RecheckNoContractAfterLanding()
        {
            StartOfRound start = StartOfRound.Instance;
            if (start == null || !start.shipHasLanded)
                return;

            _landingRechecked = true;
            if (!_active || _forcedThisRound == true)
                return;

            SelectableLevel level = ResolveCurrentLevel();
            if (level == null || !ContractsBridge.IsNoContractLevel(level))
                return;

            _active = false;
            WriteProfile();
            Log($"SECURITY_PROFILE downgraded: no-contract moon {level.PlanetName} seen after landing; security now inactive.");
        }

        // droneSent: a drone response of the rung is on its way to the trip.
        private static bool ReportTrip(ulong playerClientId, Vector3 position, SecurityTripOrigin origin, Component sirenSource,
            out bool droneSent)
        {
            droneSent = false;
            if (!CctvNetworkRole.IsServer())
                return false;

            if (_heat == null || !_active || _securityOff)
            {
                Log($"SECURITY_TRIP_IGNORED origin={origin} player={playerClientId} reason={(_securityOff ? "security-off" : "inactive")}");
                return false;
            }

            // A passive camera or a Containment Breach contract never charges a camera trip,
            // detection or sabotage alike, as the pre-#1741 alarm refused them. Mainframe trips
            // still count; the siren itself keeps refusing during Containment Breach.
            if (origin == SecurityTripOrigin.Camera)
            {
                string cameraGate = CctvSecurityConfig.Current.AllCamerasPassive ? "passive"
                    : ContractsBridge.IsContainmentBreachContractActive() ? "containment-breach"
                    : null;
                if (cameraGate != null)
                {
                    Log($"SECURITY_TRIP_IGNORED origin={origin} player={playerClientId} reason={cameraGate}");
                    return false;
                }
            }

            float now = MainframeSupport.ServerTimeNow();
            // A failure can precede the frame tick after a hitch. Observe decay before
            // the trip rounds heat back up to a tier boundary.
            if (_burstNeedsDecay)
                TickHeat(now);
            if (!_heat.TryTrip(now, _capTier, out int tier))
            {
                Log($"SECURITY_TRIP_IGNORED origin={origin} player={playerClientId} reason=grace remaining={_heat.GraceRemaining(now):0.0}s");
                return false;
            }

            _heatTier = tier;
            WriteProfile();

            IReadOnlyList<SecurityResponseKind> rung = _ladder.RungKinds(tier);
            Log($"SECURITY_TRIP origin={origin} player={playerClientId} heat={Mathf.FloorToInt(_heat.Heat)} tier={tier} cap={_capTier} trips={_heat.Trips} rung={JoinKinds(rung)}");

            for (int i = 0; i < rung.Count; i++)
            {
                try
                {
                    var context = new SecurityTripContext(playerClientId, position, origin, tier, _capTier,
                        rung[i] == SecurityResponseKind.Investigate);
                    droneSent |= Respond(rung[i], in context, now, sirenSource);
                }
                catch (Exception ex)
                {
                    CctvModuleConfig.Log?.LogWarning($"{LogPrefix}SECURITY_RESPONSE kind={rung[i]} failed: {ex}");
                }
            }

            return true;
        }

        private static void TickHeat(float now)
        {
            _heat.Tick(now);
            if (_heat.Heat < 75f)
                _burstNeedsDecay = false;
        }

        // True when the response sent a drone toward the trip.
        private static bool Respond(SecurityResponseKind kind, in SecurityTripContext context, float now, Component sirenSource)
        {
            switch (kind)
            {
                case SecurityResponseKind.Warning:
                    return false;
                case SecurityResponseKind.Investigate:
                    bool sent = false;
                    try
                    {
                        sent = DispatchDrone(in context);
                        return sent;
                    }
                    finally
                    {
                        if (!sent)
                            IncidentCue(context.Position, alert: false);
                    }
                case SecurityResponseKind.Alert:
                    CctvAlarmAwarenessPing.EmitLocalAlert(context.Position);
                    IncidentCue(context.Position, alert: true);
                    return false;
                case SecurityResponseKind.Burst:
                    SoundBurst(context.Position, now);
                    return false;
                case SecurityResponseKind.Drone:
                    return DispatchDrone(in context);
                case SecurityResponseKind.Mark:
                    SecurityMarkService.MarkServer(context.PlayerClientId, context.HeatTier);
                    return false;
                case SecurityResponseKind.Siren:
                    SoundSiren(context.Origin, context.Position, sirenSource, now);
                    return false;
                case SecurityResponseKind.Shutdown:
                    BeginShutdown();
                    return false;
                case SecurityResponseKind.Meltdown:
                    StartMeltdownOrShutdown();
                    return false;
            }

            return false;
        }

        internal static void IncidentCue(Vector3 position, bool alert)
        {
            Log(alert ? "SECURITY_ALERT range=16m" : "SECURITY_INVESTIGATE unavailable, local fallback");
            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier != null && carrier.IsSpawned)
                carrier.IncidentCueClientRpc(position, alert);
        }

        private static bool DispatchDrone(in SecurityTripContext context)
        {
            if (SecurityResponders.TryGet(SecurityResponseKind.Drone, out ISecurityResponder drone) && drone != null)
                return drone.Dispatch(in context);

            if (_missingDroneLogged)
                return false;

            _missingDroneLogged = true;
            Log("SECURITY_RESPONSE kind=Drone skipped: no drone responder is registered (logged once per session).");
            return false;
        }

        private static void SoundBurst(Vector3 position, float now)
        {
            UpdateSirenCooldown(now);
            if (_burstNeedsDecay || now < _sirenCooldownUntil || CctvSecurityDirector.IsTimedAlarmActive)
            {
                Log($"SECURITY_BURST_SKIPPED needsDecay={Flag(_burstNeedsDecay)} cooldown={SirenCooldownRemainingServer:0.0}s");
                return;
            }

            CctvSecurityDirector.SoundAlarmAt(position, CctvSecurityDirector.BurstReason, "TRIP");
            if (CctvSecurityDirector.IsBurstAlarmActive)
            {
                _burstNeedsDecay = true;
                _sirenEndsAt = now + CctvSecurityDirector.BurstSeconds;
            }
        }

        private static void SoundSiren(SecurityTripOrigin origin, Vector3 position, Component sirenSource, float now)
        {
            UpdateSirenCooldown(now);
            if (now < _sirenCooldownUntil)
            {
                Log($"SECURITY_SIREN_SKIPPED cooldown={_sirenCooldownUntil - now:0.0}s");
                return;
            }

            string reason = origin == SecurityTripOrigin.Camera ? CameraSirenReason : MainframeSirenReason;
            if (sirenSource != null)
                CctvSecurityDirector.RefreshAlarmTimer(sirenSource, reason);
            else
                CctvSecurityDirector.SoundAlarmAt(position, reason, origin == SecurityTripOrigin.Mainframe ? "MAINFRAME" : "TRIP");

            if (CctvSecurityDirector.IsTimedAlarmActive)
                _sirenEndsAt = now + CctvSecurityDirector.AlarmRemainingSeconds;
        }

        private static void UpdateSirenCooldown(float now)
        {
            if (CctvSecurityDirector.IsTimedAlarmActive)
            {
                _sirenEndsAt = now + CctvSecurityDirector.AlarmRemainingSeconds;
                return;
            }

            if (_sirenEndsAt <= 0f)
                return;

            // A late tick must not extend the cooldown. An explicit silence may end it early.
            float endedAt = Mathf.Min(now, _sirenEndsAt);
            _sirenEndsAt = 0f;
            float cooldown = CctvSecurityConfig.Current.AlarmCooldownSeconds;
            if (cooldown <= 0f || _securityOff)
                return;

            _sirenCooldownUntil = endedAt + cooldown;
            Log($"SECURITY_SIREN_COOLDOWN seconds={cooldown:0.#} (siren responses skip until it ends).");
        }

        // The meltdown response, in place of the shutdown on its rung and run after the rung's other
        // kinds. A running meltdown takes nothing more. Otherwise FacilityMeltdown is asked once per
        // round; when it is not installed, its start throws or no meltdown runs after it, the response
        // acts as shutdown. A started meltdown disables CCTV security through
        // CctvSecurityDirector.OnFacilityMeltdownStarted before the call returns.
        private static void StartMeltdownOrShutdown()
        {
            if (FacilityMeltdownCompat.IsMeltdownRunning)
            {
                Log("SECURITY_MELTDOWN skipped: a meltdown is already running.");
                return;
            }

            if (!_meltdownAsked)
            {
                _meltdownAsked = true;
                if (FacilityMeltdownCompat.TryStartMeltdown(SurveillancePluginInfo.PLUGIN_GUID, out _meltdownFailure))
                {
                    Log("SECURITY_MELTDOWN started");
                    return;
                }
            }

            Log($"SECURITY_MELTDOWN fallback=shutdown reason={_meltdownFailure ?? "not-running"}");
            BeginShutdown();
        }

        private static void BeginShutdown()
        {
            if (_shutdown)
                return;

            // Track 3's shutdown reads the profile flag and the door lock, so both land first.
            _shutdown = true;
            WriteProfile();
            bool lockDoors = CctvSecurityConfig.ShutdownClosesSecurityDoors;
            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier != null)
                carrier.SetShutdownDoorsLockedServer(lockDoors);

            Log($"SECURITY_SHUTDOWN doorsLocked={Flag(lockDoors)}");
            SecurityShutdownService.BeginServer();
        }

        // Writes the host state to the replicated carrier and publishes it at once, so this
        // frame's readers on the host already see the new profile.
        private static void WriteProfile()
        {
            float heat = _heat != null ? _heat.Heat : 0f;
            _writtenHeat = Mathf.FloorToInt(heat);

            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier == null)
                return;

            var profile = new SecurityProfile(
                true, _active, _tierLetter, _capTier, _heat != null ? _heat.Trips : 0, heat, _shutdown, _securityOff);
            carrier.WriteProfileServer(in profile);
            float now = MainframeSupport.ServerTimeNow();
            float graceEndsAt = _active && !_securityOff && _heat != null && _heat.InGrace(now)
                ? now + _heat.GraceRemaining(now)
                : 0f;
            carrier.WriteGraceEndsAtServer(graceEndsAt);
            CctvSecurityState.Publish(carrier.ReadProfile());
        }

        private static bool TryFindNearestInsidePlayer(Vector3 position, out PlayerControllerB nearest)
        {
            nearest = null;
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return false;

            float bestSqr = float.MaxValue;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player == null || !player.isPlayerControlled || player.isPlayerDead || !player.isInsideFactory)
                    continue;

                float sqr = (player.transform.position - position).sqrMagnitude;
                if (sqr >= bestSqr)
                    continue;

                bestSqr = sqr;
                nearest = player;
            }

            return nearest != null;
        }

        private static void LogUnknownKinds(string tierLetter)
        {
            IReadOnlyList<string> unknown = _ladder.UnknownKinds;
            for (int i = 0; i < unknown.Count; i++)
            {
                if (!LoggedUnknownKinds.Add(unknown[i]))
                    continue;

                CctvModuleConfig.Log?.LogWarning(
                    $"{LogPrefix}SECURITY_LADDER unknown response '{unknown[i]}' in Trip Responses (tier {tierLetter}) is skipped; valid kinds are warning, investigate, alert, burst, drone, mark, siren, shutdown, meltdown.");
            }
        }

        private static string JoinKinds(IReadOnlyList<SecurityResponseKind> kinds)
        {
            if (kinds.Count == 0)
                return "none";

            var text = new StringBuilder();
            for (int i = 0; i < kinds.Count; i++)
            {
                if (i > 0)
                    text.Append('+');
                text.Append(kinds[i].ToString().ToLowerInvariant());
            }

            return text.ToString();
        }

        private static string Flag(bool value) => value ? "true" : "false";

        private static void Log(string message)
        {
            CctvModuleConfig.Log?.LogInfo(LogPrefix + message);
        }
    }
}
