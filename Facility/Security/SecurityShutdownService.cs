using System;
using UnityEngine;
using UnityEngine.Events;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Facility.Mainframe;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// Physical effects of a security shutdown (#1741): doors, facility power and the drone
    /// despawn hold. The shutdown flag itself is written by <see cref="SecurityTripDirector"/>.
    ///
    /// Host: <see cref="BeginServer"/> closes every big door first and cuts the power half a second
    /// later, because vanilla power-off visually opens a closed big door
    /// (TerminalAccessibleObject.OnPowerSwitch); <see cref="SecurityShutdownPatches"/> then keep the
    /// doors shut, the power off and the breaker levers still while the shutdown holds.
    /// <see cref="EndServer"/> restores the power half a second later by vanilla's breaker rule
    /// (<see cref="SecurityPowerRule.RestoresAtEnd"/>): only when no breaker lever is down and the
    /// apparatus is still in, and only when the shutdown cut a power that was on, or refused a
    /// power-on vanilla would have run. The delay lets the cleared flag reach every client before
    /// the vanilla power-on RPC, which the client-side guards would otherwise refuse.
    ///
    /// Every peer: interior facility feeds show signal lost while the replicated flag holds
    /// (<see cref="JamsFeed"/>), a peer that first sees the round already shut down (a late
    /// joiner) turns its own lights off, since vanilla never replays the power state, and when
    /// the flag clears with the power staying off the big doors take vanilla's unpowered state.
    /// Every peer also follows vanilla's facility power switches (<see cref="FacilityPowerOn"/>)
    /// so a siren pulse's restore knows whether to relight (<see cref="KeepsLightsOff"/>).
    /// </summary>
    internal static class SecurityShutdownService
    {
        private const float PowerSwitchDelaySeconds = 0.5f;

        private static bool _held;
        private static bool _powerWasOnAtBegin;
        private static bool _refusedPowerOn;
        private static float _powerOffAt = -1f;
        private static float _powerRestoreAt = -1f;
        private static bool _hostPowerOn = true;
        private static bool _restoringPower;
        private static bool _cuttingPower;

        private static readonly UnityAction<bool> PowerSwitchListener = OnVanillaPowerSwitch;
        private static RoundManager _powerEventsRound;
        private static bool _facilityPowerOn = true;

        private static bool _feedsJammed;
        private static bool _sawProfileWithoutShutdown;
        private static bool _lateJoinLightsApplied;
        private static bool _shutdownSeen;

        /// <summary>
        /// Every peer: the carrier's live shutdown flag. Read from the network variables rather
        /// than <see cref="CctvSecurityState.Current"/> so a vanilla RPC processed in the same batch
        /// as the flag's update already sees the new value.
        /// </summary>
        internal static bool IsHeld
        {
            get
            {
                MainframeSupport carrier = MainframeSupport.Active;
                return carrier != null && carrier.ReadProfile().Shutdown;
            }
        }

        /// <summary>Every peer: big doors stay closed and refuse to open.</summary>
        internal static bool DoorsLocked
        {
            get
            {
                MainframeSupport carrier = MainframeSupport.Active;
                return carrier != null && carrier.ShutdownDoorsLocked && carrier.ReadProfile().Shutdown;
            }
        }

        /// <summary>Power and lights may come back: no shutdown holds, or <see cref="EndServer"/>'s own restore.</summary>
        internal static bool AllowsPowerOn => _restoringPower || !IsHeld;

        /// <summary>
        /// Every peer: the facility power as vanilla last switched it (RoundManager.onPowerSwitch,
        /// invoked on every peer by PowerSwitchOnClientRpc/PowerSwitchOffClientRpc,
        /// RoundManager.cs:2721,2743, and by the power-off level start, RoundManager.cs:951,3323).
        /// A siren pulse's blackout does not count: it only switches the lights.
        /// </summary>
        internal static bool FacilityPowerOn => _facilityPowerOn;

        /// <summary>Host: <see cref="EndServer"/> has scheduled the power restore. Always false on a client.</summary>
        internal static bool PowerRestorePending => _powerRestoreAt >= 0f;

        private const float BreakerMissRetrySeconds = 2f;
        private static BreakerBox _breaker;
        private static float _breakerMissUntil;

        // The interior's breaker box, kept while it exists. Light pulses and tile reactions read
        // KeepsLightsOff, so a miss (an interior without one) is not searched again for a moment.
        private static BreakerBox FindBreaker()
        {
            if (_breaker != null && _breaker.isActiveAndEnabled)
                return _breaker;
            if (Time.unscaledTime < _breakerMissUntil)
                return null;

            _breaker = UnityEngine.Object.FindObjectOfType<BreakerBox>();
            _breakerMissUntil = _breaker == null ? Time.unscaledTime + BreakerMissRetrySeconds : 0f;
            return _breaker;
        }

        /// <summary>
        /// Every peer: a siren pulse's restore leaves the facility lights dark. The shutdown holds, or
        /// the power stays off (<see cref="SecurityPowerRule.LightsStayOff"/>): the apparatus is out,
        /// a breaker lever is down, or the power is off with no restore of this host's on its way.
        /// The lights then come back with vanilla's own lights-on (SecurityShutdownPatches).
        /// </summary>
        internal static bool KeepsLightsOff
        {
            get
            {
                if (IsHeld)
                    return true;

                RoundManager round = RoundManager.Instance;
                if (round == null)
                    return false;

                BreakerBox breaker = FindBreaker();
                return SecurityPowerRule.LightsStayOff(round.powerOffPermanently, breaker != null,
                    breaker != null ? breaker.leversSwitchedOff : 0, _facilityPowerOn, PowerRestorePending);
            }
        }

        /// <summary>Every peer: whether a held shutdown swaps this camera's feed for signal lost (<see cref="CctvFeedJamRule"/>).</summary>
        internal static bool JamsFeed(CCTVCamera camera)
        {
            return camera != null && CctvFeedJamRule.Jams(CctvSecurityState.Current.Shutdown, camera.OwningTile != null,
                camera.IsExteriorEntranceFeed, camera.IsShipHullFeed);
        }

        /// <summary>Host: tracks the facility power through every vanilla <c>RoundManager.SwitchPower</c> that runs.</summary>
        internal static void RecordHostPowerSwitch(RoundManager round, bool on)
        {
            _hostPowerOn = on && !round.powerOffPermanently;
            // A later power-off that is not the shutdown's own cut (a breaker lever going back down)
            // supersedes a refused power-on: vanilla would have the power off again.
            if (!on && !_cuttingPower)
                _refusedPowerOn = false;
        }

        /// <summary>
        /// Host: the hold refused a <c>SwitchPower(true)</c>, for instance BreakerBox.SwitchBreaker's
        /// power-on when the last lever went up (BreakerBox.cs:68-71). Vanilla would have run it unless
        /// the apparatus is out (RoundManager.cs:2695), so <see cref="EndServer"/> owes it back.
        /// </summary>
        internal static void RecordRefusedPowerOn(RoundManager round)
        {
            if (!round.powerOffPermanently)
                _refusedPowerOn = true;
        }

        internal static void BeginServer()
        {
            if (!CctvNetworkRole.IsServer() || _held)
                return;

            RoundManager round = RoundManager.Instance;
            if (round == null)
            {
                CctvModuleConfig.Log?.LogWarning(
                    "[MoonContracts.CctvSecurity] SECURITY_SHUTDOWN skipped: no RoundManager.");
                return;
            }

            _held = true;
            // A restore still pending from an earlier shutdown means the power was on before it.
            _powerWasOnAtBegin = _powerRestoreAt >= 0f || _hostPowerOn;
            _refusedPowerOn = false;
            _powerRestoreAt = -1f;

            MainframeSupport carrier = MainframeSupport.Active;
            bool lockDoors = carrier != null && carrier.ShutdownDoorsLocked;
            int doors = lockDoors ? CloseBigDoorsServer() : 0;
            _powerOffAt = Time.unscaledTime + PowerSwitchDelaySeconds;
            SetDroneHoldDespawn(true);
            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.CctvSecurity] SECURITY_SHUTDOWN_BEGIN doorsLocked={lockDoors} doorsClosed={doors} powerWasOn={_powerWasOnAtBegin} permanentPowerOff={round.powerOffPermanently}");
        }

        internal static void EndServer()
        {
            if (!CctvNetworkRole.IsServer())
                return;

            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier != null)
                carrier.SetShutdownDoorsLockedServer(false);

            if (!_held)
                return;

            _held = false;
            bool powerCut = _powerOffAt < 0f;
            _powerOffAt = -1f;
            bool refusedPowerOn = _refusedPowerOn;
            _refusedPowerOn = false;
            RoundManager round = RoundManager.Instance;
            BreakerBox breaker = FindBreaker();
            bool restore = round != null && SecurityPowerRule.RestoresAtEnd(powerCut, _powerWasOnAtBegin, refusedPowerOn,
                round.powerOffPermanently, breaker != null, breaker != null ? breaker.leversSwitchedOff : 0);
            if (restore)
                _powerRestoreAt = Time.unscaledTime + PowerSwitchDelaySeconds;
            SetDroneHoldDespawn(false);
            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.CctvSecurity] SECURITY_SHUTDOWN_END restorePower={restore} powerWasCut={powerCut} " +
                $"powerWasOn={_powerWasOnAtBegin} refusedPowerOn={refusedPowerOn} leversOff={(breaker != null ? breaker.leversSwitchedOff : 0)} " +
                $"permanentPowerOff={(round != null && round.powerOffPermanently)}");
        }

        internal static void Tick()
        {
            TrackVanillaPowerSwitches();
            if (_powerOffAt >= 0f || _powerRestoreAt >= 0f)
                TickPowerServer();

            SecurityProfile profile = CctvSecurityState.Current;
            if (profile.Known && !profile.Shutdown)
                _sawProfileWithoutShutdown = true;

            if (profile.Shutdown)
                _shutdownSeen = true;
            else if (_shutdownSeen)
            {
                _shutdownSeen = false;
                UnpowerBigDoorsIfPowerStaysOff();
            }

            if (profile.Shutdown != _feedsJammed)
            {
                _feedsJammed = profile.Shutdown;
                QuadCameraAssignment.RefreshSignalLostFeeds();
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts.CctvSecurity] SECURITY_SHUTDOWN_FEEDS jammed={_feedsJammed}");
            }

            if (profile.Shutdown && !_sawProfileWithoutShutdown && !_lateJoinLightsApplied && !CctvNetworkRole.IsServer())
                ApplyLateJoinLightsOff();
        }

        internal static void ResetRound()
        {
            if (_held && CctvNetworkRole.IsServer())
                SetDroneHoldDespawn(false);

            _held = false;
            _powerWasOnAtBegin = false;
            _refusedPowerOn = false;
            _powerOffAt = -1f;
            _powerRestoreAt = -1f;
            _hostPowerOn = true;
            _restoringPower = false;
            _cuttingPower = false;
            // A new level starts powered; vanilla's power-off start switches it off again.
            _facilityPowerOn = true;
            _sawProfileWithoutShutdown = false;
            _lateJoinLightsApplied = false;
            _shutdownSeen = false;
            // _feedsJammed is left alone: Tick rebinds the feeds when the next profile disagrees.
        }

        private static void TickPowerServer()
        {
            RoundManager round = RoundManager.Instance;
            if (round == null || !round.IsServer)
            {
                _powerOffAt = -1f;
                _powerRestoreAt = -1f;
                return;
            }

            float now = Time.unscaledTime;
            if (_powerOffAt >= 0f && now >= _powerOffAt)
            {
                _powerOffAt = -1f;
                _cuttingPower = true;
                try
                {
                    round.SwitchPower(on: false);
                }
                finally
                {
                    _cuttingPower = false;
                }
                CctvModuleConfig.Log?.LogInfo(
                    "[MoonContracts.CctvSecurity] SECURITY_SHUTDOWN_POWER on=False");
            }

            if (_powerRestoreAt >= 0f && now >= _powerRestoreAt)
            {
                _powerRestoreAt = -1f;
                _restoringPower = true;
                try
                {
                    round.SwitchPower(on: true);
                }
                finally
                {
                    _restoringPower = false;
                }
                // Vanilla keeps the power off once the apparatus is pulled (RoundManager.SwitchPower).
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts.CctvSecurity] SECURITY_SHUTDOWN_POWER on={!round.powerOffPermanently} permanentPowerOff={round.powerOffPermanently}");
            }
        }

        // Every peer: subscribes to the current RoundManager's power event once; a new lobby's
        // RoundManager gets a fresh subscription and starts powered.
        private static void TrackVanillaPowerSwitches()
        {
            RoundManager round = RoundManager.Instance;
            if (ReferenceEquals(round, _powerEventsRound))
                return;

            if (!ReferenceEquals(_powerEventsRound, null))
                _powerEventsRound.onPowerSwitch.RemoveListener(PowerSwitchListener);
            _powerEventsRound = round;
            _facilityPowerOn = true;
            if (!ReferenceEquals(round, null))
                round.onPowerSwitch.AddListener(PowerSwitchListener);
        }

        private static void OnVanillaPowerSwitch(bool on)
        {
            _facilityPowerOn = on;
        }

        private static void ApplyLateJoinLightsOff()
        {
            _lateJoinLightsApplied = true;
            // Stands in for the shutdown's power cut, which this peer never received.
            _facilityPowerOn = false;
            RoundManager round = RoundManager.Instance;
            if (round == null)
                return;

            round.TurnOnAllLights(on: false);
            CctvModuleConfig.Log?.LogInfo(
                "[MoonContracts.CctvSecurity] SECURITY_SHUTDOWN_LATE_JOIN lights=off");
        }

        // Every peer, on the shutdown's falling edge. A locked big door skipped vanilla's power-off
        // (SecurityShutdownPatches.OnPowerSwitchPrefix), so it is still powered and closed; that is
        // only so when the facility power was on when the shutdown began. The host's EndServer then
        // restores the power unless vanilla holds it off (SecurityPowerRule.HeldOffByVanilla: the
        // apparatus is out - LungProp.DisconnectFromMachinery sets RoundManager.powerOffPermanently
        // and RoundManager.SwitchPower then sends no power-on, RoundManager.cs:2693-2698 - or a
        // breaker lever is down - BreakerBox.SwitchBreaker powers on only at leversSwitchedOff <= 0,
        // BreakerBox.cs:66-77). With the same test here, a powered door is unpowered exactly when the
        // power stays off: TerminalAccessibleObject.OnPowerSwitch(false) greys the code, opens a
        // closed door and drops terminal control. A door that was already unpowered at the begin
        // takes the same call as a no-op. BreakerBox.isPowerOn is not the test: every
        // TurnOnAllLights(false) clears it (RoundManager.cs:2765), including this shutdown's own cut.
        private static void UnpowerBigDoorsIfPowerStaysOff()
        {
            RoundManager round = RoundManager.Instance;
            if (round == null)
                return;

            BreakerBox breaker = FindBreaker();
            bool leversDown = breaker != null && breaker.leversSwitchedOff > 0;
            if (!SecurityPowerRule.HeldOffByVanilla(round.powerOffPermanently, breaker != null,
                    breaker != null ? breaker.leversSwitchedOff : 0))
                return;

            TerminalAccessibleObject[] objects = UnityEngine.Object.FindObjectsByType<TerminalAccessibleObject>(FindObjectsSortMode.None);
            int doors = 0;
            for (int i = 0; i < objects.Length; i++)
            {
                TerminalAccessibleObject door = objects[i];
                if (door == null || !door.isBigDoor)
                    continue;

                door.OnPowerSwitch(false);
                doors++;
            }

            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.CctvSecurity] SECURITY_SHUTDOWN_DOORS unpowered={doors} permanentPowerOff={round.powerOffPermanently} leversDown={leversDown}");
        }

        private static int CloseBigDoorsServer()
        {
            TerminalAccessibleObject[] objects = UnityEngine.Object.FindObjectsByType<TerminalAccessibleObject>(FindObjectsSortMode.None);
            int doors = 0;
            for (int i = 0; i < objects.Length; i++)
            {
                TerminalAccessibleObject door = objects[i];
                if (door == null || !door.isBigDoor)
                    continue;

                door.SetDoorOpenServerRpc(false);
                doors++;
            }

            return doors;
        }

        private static void SetDroneHoldDespawn(bool hold)
        {
            if (!SecurityResponders.TryGet(SecurityResponseKind.Drone, out ISecurityResponder responder) || responder == null)
                return;

            try
            {
                responder.SetHoldDespawn(hold);
            }
            catch (Exception ex)
            {
                CctvModuleConfig.Log?.LogWarning(
                    $"[MoonContracts.CctvSecurity] Drone responder SetHoldDespawn({hold}) failed: {ex.GetType().Name}: {ex.Message}");
            }
        }
    }
}
