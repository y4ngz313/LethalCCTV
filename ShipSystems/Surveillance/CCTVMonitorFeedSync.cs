using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Shared monitor feed/power state (Vanilla, CCTV, Off) plus the operator
    /// occupancy lock, synced over a CCTV named-message channel with the same
    /// server-rebroadcast pattern as CCTVOperatorAnimSync.
    ///
    /// Rules:
    /// - The monitor starts on the vanilla display; entering CCTV switches the
    ///   shared mode to CCTV (waking mapScreen power first if it was Off).
    /// - Exiting leaves the CCTV feed up; while unoccupied, the red bezel button
    ///   cycles Vanilla -&gt; CCTV -&gt; Off -&gt; Vanilla when landed, and toggles
    ///   Vanilla &lt;-&gt; Off in orbit.
    /// - Transitioning to Off exits any active local focus session, releases
    ///   CCTV monitor bindings first, and powers mapScreen off via SwitchScreenOn(false)
    ///   on every peer so currentCameraDisabled == true everywhere without CCTV
    ///   reasserting over offScreenMat.
    /// - Only one operator at a time: entry is claim-based, and both bezel
    ///   buttons are inert while the claim is held or pending.
    /// - External SwitchScreenOn calls (radar target switch, terminal switch,
    ///   orbit transition, power surge) reconcile local/server mode cleanly.
    /// - Late joiners receive a targeted 3-attempt live-state replay from the
    ///   host and also pull state once localPlayerController is bound (after
    ///   StartOfRound.Start) and when CCTV ownership syncs, so an Off (or
    ///   mid-round CCTV) monitor stays synchronized even on slow joins.
    /// - Ship leave / orbit / disconnect resets the mode to Vanilla and clears
    ///   the claim.
    /// </summary>
    internal static class CCTVMonitorFeedSync
    {
        private const string CHANNEL = "y4ngz_cctv_feed_v1";

        private const byte KindRequestClaim = CctvFeedSyncAuthority.KindRequestClaim;
        private const byte KindRequestRelease = CctvFeedSyncAuthority.KindRequestRelease;
        private const byte KindRequestToggle = CctvFeedSyncAuthority.KindRequestToggle;
        private const byte KindState = CctvFeedSyncAuthority.KindState;
        private const byte KindRequestActiveSlot = CctvFeedSyncAuthority.KindRequestActiveSlot;
        private const byte KindRequestState = CctvFeedSyncAuthority.KindRequestState;
        private const byte KindRequestFeedSelection = CctvFeedSyncAuthority.KindRequestFeedSelection;
        private const byte KindOperatorAim = CctvFeedSyncAuthority.KindOperatorAim;

        private const float OperatorAimSendInterval = 1f / 12f;

        // If the state broadcast for our claim never arrives (host without the
        // channel, packet loss), fail open into the pre-lock behaviour instead
        // of leaving the button dead.
        private const float ClaimTimeoutSeconds = 1.5f;

        // Late-join targeted replay schedule: covers slow client scene loads and
        // StartOfRound.Start's SwitchMapMonitorPurpose(true) on the joiner.
        private const int LateJoinReplayAttempts = 3;
        private const float FirstLateJoinReplayDelaySeconds = 0.75f;
        private const float LateJoinReplayIntervalSeconds = 1.5f;

        private struct PendingLateJoinReplay
        {
            internal readonly ulong ClientId;
            internal float NextAttemptAt;
            internal int AttemptsRemaining;

            internal PendingLateJoinReplay(ulong clientId)
            {
                ClientId = clientId;
                NextAttemptAt = Time.realtimeSinceStartup + FirstLateJoinReplayDelaySeconds;
                AttemptsRemaining = LateJoinReplayAttempts;
            }
        }

        private static CctvMessageChannel<CCTVFeedStateMessage> _message;
        private static bool _initialized;

        // Client-visible applied state.
        private static CctvMonitorMode _monitorMode = CctvMonitorMode.Vanilla;
        private static int _operatorId = -1;
        private static bool _applyingMonitorPower;
        private static bool _suppressReleaseRequest;

        // Server-authoritative state; meaningful on the host only.
        private static readonly CctvFeedSyncAuthority _serverAuthority = new CctvFeedSyncAuthority();

        // Server late-join replay and client readiness/purchase latches.
        private static NetworkManager _subscribedNetwork;
        private static readonly List<PendingLateJoinReplay> _pendingLateJoinReplays =
            new List<PendingLateJoinReplay>(4);
        private static ManualCameraRenderer _pulledStateForMapScreen;
        private static bool _lastObservedPurchased;

        // Pending local entry claim.
        private static PlayerControllerB _claimPlayer;
        private static Action _claimConfirmed;
        private static Action<string> _claimDenied;
        private static float _claimTimeoutAt;

        internal static CctvMonitorMode MonitorMode => _monitorMode;
        internal static bool IsFeedCctv => _monitorMode == CctvMonitorMode.Cctv;
        internal static bool IsMonitorPoweredOff => _monitorMode == CctvMonitorMode.Off;
        internal static bool IsApplyingMonitorPower => _applyingMonitorPower;
        internal static bool HasOperator => _operatorId >= 0;
        internal static int OperatorId => _operatorId;
        internal static bool IsClaimPending => _claimPlayer != null;

        // The operator's currently-selected quad slot, replicated so observer
        // clients know which facility camera to keep awake (CCTVCameraThrottle).
        // It is retained after the operator releases the station, so the
        // wall keeps its last feed and CCTVCameraThrottle knows which single
        // camera to idle-render while unmanned. -1 = no known slot yet (fresh
        // round, orbit reset, or a claim whose operator has not reported one).
        private static int _remoteActiveSlot = -1;
        internal static int RemoteActiveSlot => _remoteActiveSlot;
        private static byte _remoteFeedKind = (byte)SurveillanceFeedKind.Facility;
        private static int _remoteFeedTargetId = CCTVFeedStateMessage.UnsetTargetId;
        private static short _remoteYawQuantized;
        private static short _remotePitchQuantized;
        private static ushort _remoteZoomFovQuantized;
        private static int _lastSentActiveSlot = -1;
        private static byte _lastSentFeedKind = byte.MaxValue;
        private static int _lastSentFeedTargetId = CCTVFeedStateMessage.UnsetTargetId;
        private static short _lastSentYawQuantized = short.MaxValue;
        private static short _lastSentPitchQuantized = short.MaxValue;
        private static ushort _lastSentZoomFovQuantized = ushort.MaxValue;
        private static float _nextOperatorAimSendAt;

        internal static bool IsLocalOperator
        {
            get
            {
                PlayerControllerB lp = GameNetworkManager.Instance != null
                    ? GameNetworkManager.Instance.localPlayerController
                    : null;
                return lp != null && _operatorId == (int)lp.playerClientId;
            }
        }

        internal static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;

            try
            {
                _message = new CctvMessageChannel<CCTVFeedStateMessage>(
                    CHANNEL,
                    CCTVFeedStateMessage.Write,
                    CCTVFeedStateMessage.Read,
                    onServerReceived: OnServerReceived,
                    onClientReceived: OnClientReceived);
                SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] Monitor feed sync channel '{CHANNEL}' connected.");
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Monitor feed sync unavailable (feed state stays local): {ex.Message}");
                _message = null;
            }

            // ChairExited fires at the tail of every focus cleanup (normal exit,
            // death, dungeon regen, ship phase), so the claim can never leak.
            CCTVStationEvents.ChairEntered += OnLocalChairEntered;
            CCTVStationEvents.ChairExited += OnLocalChairExited;
        }

        internal static void Shutdown()
        {
            if (!_initialized) return;
            _initialized = false;

            CCTVStationEvents.ChairEntered -= OnLocalChairEntered;
            CCTVStationEvents.ChairExited -= OnLocalChairExited;
            DetachServerCallbacks();
            _message?.Shutdown();
            _message = null;
            ResetLocal("shutdown");
        }

        internal static void Tick()
        {
            NetworkManager network = NetworkManager.Singleton;
            SyncLateJoinReplays(network);
            SyncClientStateAndPurchase(network);
            MonitorFocus.TickLocalOperatorAimSync(forceFlush: false);
            // Reassert only the lens. The host sweep owns the physical aim
            // between received poses, including while a sender is stalled.
            var bound = MonitorFocus.GetActiveCamera();
            if (bound != null && bound.IsInteriorFeed && IsObserverTarget(bound))
                RestoreObserverFov(bound);

            if (_claimPlayer == null) return;
            if (Time.unscaledTime < _claimTimeoutAt) return;

            SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Feed sync claim timed out; failing open into local entry.");
            PlayerControllerB player = _claimPlayer;
            Action confirmed = _claimConfirmed;
            ClearPendingClaim();
            ApplyState(CctvMonitorMode.Cctv, operatorId: GetPlayerId(player), "claim-timeout-failopen");
            confirmed?.Invoke();
        }

        /// <summary>
        /// True when the access button or red bezel fallback should offer CCTV entry.
        /// </summary>
        internal static bool IsEntryAvailable(out string unavailableReason)
        {
            if (!CCTVTerminalUnlockable.IsPurchased())
            {
                unavailableReason = "Requires CCTV terminal upgrade";
                return false;
            }
            if (!IsShipLandedForCctv())
            {
                unavailableReason = "Comes online once the ship has landed";
                return false;
            }
            if (HasOperator && !IsLocalOperator)
            {
                unavailableReason = "In use by another employee";
                return false;
            }
            if (MonitorFocus.IsFocused || MonitorFocus.IsEntryPoseSettleActive || IsClaimPending)
            {
                unavailableReason = string.Empty;
                return false;
            }

            unavailableReason = null;
            return true;
        }

        /// <summary>
        /// True when the red bezel button may cycle the monitor mode (Vanilla -&gt; CCTV -&gt; Off
        /// when landed, Vanilla &lt;-&gt; Off in orbit). Inert while unpurchased or while an
        /// operator holds or is claiming the station.
        /// </summary>
        internal static bool IsMonitorCycleAvailable()
        {
            return CCTVTerminalUnlockable.IsPurchased() &&
                   !HasOperator &&
                   !IsClaimPending &&
                   !MonitorFocus.IsFocused &&
                   !MonitorFocus.IsEntryPoseSettleActive;
        }

        internal static bool IsShipLandedForCctv()
        {
            StartOfRound sor = StartOfRound.Instance;
            return sor != null && sor.shipHasLanded && !sor.shipIsLeaving && !sor.inShipPhase;
        }

        /// <summary>
        /// Claim the operator slot for the local player, then invoke exactly one
        /// of the callbacks. Offline (or host) resolution is synchronous.
        /// </summary>
        internal static void RequestEntry(PlayerControllerB player, Action onConfirmed, Action<string> onDenied)
        {
            if (player == null) return;
            if (_claimPlayer != null)
                return; // a claim is already in flight

            if (HasOperator && !IsLocalOperator)
            {
                onDenied?.Invoke("Another employee is on the cameras.");
                return;
            }

            int playerId = GetPlayerId(player);
            if (playerId < 0)
            {
                onDenied?.Invoke("Player not ready.");
                return;
            }

            if (_message == null)
            {
                // No network channel: single source of truth is local.
                ApplyState(CctvMonitorMode.Cctv, operatorId: playerId, "offline-claim");
                onConfirmed?.Invoke();
                return;
            }

            _claimPlayer = player;
            _claimConfirmed = onConfirmed;
            _claimDenied = onDenied;
            _claimTimeoutAt = Time.unscaledTime + ClaimTimeoutSeconds;
            SendRequest(new CCTVFeedStateMessage { Kind = KindRequestClaim, PlayerId = playerId });
        }

        /// <summary>
        /// Called by MonitorFocus whenever the local operator's active quad slot
        /// changes while it holds the operator claim, so observer clients can keep
        /// the corresponding facility camera awake (see RemoteActiveSlot /
        /// CCTVCameraThrottle). No-ops for non-operators and off-network play.
        /// </summary>
        internal static void NotifyLocalActiveSlotChanged(int slot)
        {
            if (!IsLocalOperator) return;
            if (slot == _lastSentActiveSlot) return;
            _lastSentActiveSlot = slot;

            if (_message == null)
            {
                // Offline: no observers to replicate to, but keep the local mirror
                // consistent in case something reads RemoteActiveSlot directly.
                _remoteActiveSlot = slot;
                return;
            }

            try
            {
                _message.SendServer(new CCTVFeedStateMessage
                {
                    Kind = KindRequestActiveSlot,
                    PlayerId = _operatorId,
                    ActiveSlot = slot,
                });
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Active-slot sync stayed local: {ex.Message}");
            }
        }

        internal static void NotifyLocalFeedSelectionChanged(
            int slot,
            SurveillanceFeedKind feedKind,
            int feedTargetId,
            float yawOffsetDeg,
            float pitchOffsetDeg,
            float zoomFovDeg, bool forceSelection = false)
        {
            if (!IsLocalOperator)
                return;

            byte encodedKind = (byte)feedKind;
            short yawQ = CCTVFeedStateMessage.QuantizeAngle(yawOffsetDeg);
            short pitchQ = CCTVFeedStateMessage.QuantizeAngle(pitchOffsetDeg);
            ushort fovQ = CCTVFeedStateMessage.QuantizeFov(zoomFovDeg);

            if (!forceSelection && slot == _lastSentActiveSlot &&
                encodedKind == _lastSentFeedKind &&
                feedTargetId == _lastSentFeedTargetId &&
                yawQ == _lastSentYawQuantized &&
                pitchQ == _lastSentPitchQuantized &&
                fovQ == _lastSentZoomFovQuantized)
            {
                return;
            }

            _lastSentActiveSlot = slot;
            _lastSentFeedKind = encodedKind;
            _lastSentFeedTargetId = feedTargetId;
            _lastSentYawQuantized = yawQ;
            _lastSentPitchQuantized = pitchQ;
            _lastSentZoomFovQuantized = fovQ;
            _nextOperatorAimSendAt = Time.unscaledTime + OperatorAimSendInterval;

            if (_message == null)
            {
                _remoteActiveSlot = slot;
                _remoteFeedKind = encodedKind;
                _remoteFeedTargetId = feedTargetId;
                _remoteYawQuantized = yawQ;
                _remotePitchQuantized = pitchQ;
                _remoteZoomFovQuantized = fovQ;
                return;
            }

            try
            {
                _message.SendServer(new CCTVFeedStateMessage
                {
                    Kind = KindRequestFeedSelection,
                    PlayerId = _operatorId,
                    ActiveSlot = slot,
                    FeedKind = encodedKind,
                    FeedTargetId = feedTargetId,
                    YawQuantized = yawQ,
                    PitchQuantized = pitchQ,
                    ZoomFovQuantized = fovQ,
                });
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Feed-selection sync stayed local: {ex.Message}");
            }
        }

        internal static void TickLocalAimSend(
            int cameraIndex,
            float yawOffsetDeg,
            float pitchOffsetDeg,
            float zoomFovDeg,
            bool forceFlush)
        {
            if (!IsLocalOperator) return;
            if (!forceFlush && Time.unscaledTime < _nextOperatorAimSendAt)
                return;
            if (_message == null)
            {
                NotifyLocalFeedSelectionChanged(0, SurveillanceFeedKind.Facility, cameraIndex,
                    yawOffsetDeg, pitchOffsetDeg, zoomFovDeg);
                return;
            }

            byte encodedKind = (byte)SurveillanceFeedKind.Facility;
            short yawQ = CCTVFeedStateMessage.QuantizeAngle(yawOffsetDeg);
            short pitchQ = CCTVFeedStateMessage.QuantizeAngle(pitchOffsetDeg);
            ushort fovQ = CCTVFeedStateMessage.QuantizeFov(zoomFovDeg);

            if (!forceFlush && encodedKind == _lastSentFeedKind &&
                cameraIndex == _lastSentFeedTargetId &&
                yawQ == _lastSentYawQuantized &&
                pitchQ == _lastSentPitchQuantized &&
                fovQ == _lastSentZoomFovQuantized)
            {
                return;
            }

            _lastSentFeedKind = encodedKind;
            _lastSentFeedTargetId = cameraIndex;
            _lastSentYawQuantized = yawQ;
            _lastSentPitchQuantized = pitchQ;
            _lastSentZoomFovQuantized = fovQ;
            _nextOperatorAimSendAt = Time.unscaledTime + OperatorAimSendInterval;

            try
            {
                _message.SendServer(new CCTVFeedStateMessage
                {
                    Kind = KindOperatorAim,
                    PlayerId = _operatorId,
                    ActiveSlot = 0,
                    FeedKind = encodedKind,
                    FeedTargetId = cameraIndex,
                    YawQuantized = yawQ,
                    PitchQuantized = pitchQ,
                    ZoomFovQuantized = fovQ,
                });
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Operator aim sync stayed local: {ex.Message}");
            }
        }

        /// <summary>
        /// Red bezel button: cycle Vanilla -&gt; CCTV -&gt; Off -&gt; Vanilla when landed,
        /// or Vanilla &lt;-&gt; Off in orbit, while unoccupied.
        /// </summary>
        internal static void RequestMonitorCycle(PlayerControllerB player)
        {
            if (!IsMonitorCycleAvailable())
                return;

            int playerId = GetPlayerId(player);
            if (_message == null)
            {
                CctvMonitorMode next = CctvBezelButtonPolicy.NextMonitorMode(_monitorMode, IsShipLandedForCctv());
                ApplyState(next, _operatorId, "offline-cycle");
                return;
            }

            SendRequest(new CCTVFeedStateMessage { Kind = KindRequestToggle, PlayerId = playerId });
        }

        /// <summary>
        /// Ship left the moon / lobby ended: everyone deterministically resets to
        /// the default state (vanilla feed, no operator). Runs on every client
        /// from the same StartOfRound hooks, so no broadcast is required.
        /// </summary>
        internal static void ResetForOrbit(string reason)
        {
            bool isDisconnect = string.Equals(reason, "disconnect", StringComparison.Ordinal);
            CctvDeviceCommands.Reset();
            _serverAuthority.Reset();
            _remoteFeedKind = (byte)SurveillanceFeedKind.Facility;
            _remoteFeedTargetId = CCTVFeedStateMessage.UnsetTargetId;
            _remoteYawQuantized = 0;
            _remotePitchQuantized = 0;
            _remoteZoomFovQuantized = 0;
            ResetLocalSentFeedTracking();
            MonitorFocus.ResetFeedSelectionForOrbit();
            ClearPendingClaim();
            if (isDisconnect)
            {
                DetachServerCallbacks();
                _pulledStateForMapScreen = null;
            }

            bool allowPowerOn = !isDisconnect && CCTVShipSystemsBridge.IsShipPowerOnline();
            ApplyState(CctvMonitorMode.Vanilla, operatorId: -1, reason, activeSlot: -1, allowPowerOn: allowPowerOn);
        }

        /// <summary>
        /// Called before an external <c>ManualCameraRenderer.SwitchScreenOn(false)</c>
        /// (such as a lightning power surge) runs while CCTV owns the map screen:
        /// exits any active local focus session and releases CCTV screen bindings
        /// before vanilla or GeneralImprovements writes offScreenMat.
        /// </summary>
        internal static void PrepareForExternalPowerOff()
        {
            bool previousApplying = _applyingMonitorPower;
            _applyingMonitorPower = true;
            try
            {
                bool changed = _monitorMode != CctvMonitorMode.Off || _operatorId >= 0;
                _monitorMode = CctvMonitorMode.Off;
                _operatorId = -1;
                ResetLocalSentFeedTracking();
                if (CctvNetworkRole.IsServer())
                {
                    _serverAuthority.MonitorMode = CctvMonitorMode.Off;
                    _serverAuthority.ClearOperatorAndRevertBodycam();
                }

                ClearPendingClaim();
                ForceExitLocalFocusSuppressed("external-power-off");

                CCTVVanillaMonitorDisplay.SetCctvModeActive(false, announce: false);
                if (changed)
                {
                    CCTVVanillaMonitorButtons.InvalidateButtonState();
                    SurveillanceBootstrap.Log?.LogInfo(
                        "[LethalCCTV] Released CCTV monitor ownership before external SwitchScreenOn(false).");
                }
            }
            finally
            {
                _applyingMonitorPower = previousApplying;
            }
        }

        /// <summary>
        /// Reconciles shared monitor mode after an external <c>ManualCameraRenderer.SwitchScreenOn</c>
        /// call (radar target switch, terminal switch, orbit info transition, power surge,
        /// or ship battery blackout/restore) so CCTV never fights vanilla power changes.
        /// </summary>
        internal static void NotifyExternalMapScreenPowerChanged(bool on)
        {
            if (_applyingMonitorPower)
                return;

            CctvMonitorMode reconciled = CctvBezelButtonPolicy.ReconcileExternalPower(_monitorMode, on);
            if (CctvNetworkRole.IsServer())
            {
                CctvMonitorMode serverReconciled = CctvBezelButtonPolicy.ReconcileExternalPower(_serverAuthority.MonitorMode, on);
                if (serverReconciled != _serverAuthority.MonitorMode)
                {
                    _serverAuthority.MonitorMode = serverReconciled;
                    if (_serverAuthority.MonitorMode == CctvMonitorMode.Off)
                        _serverAuthority.ClearOperatorAndRevertBodycam();
                }
            }

            if (reconciled == _monitorMode)
                return;

            _monitorMode = reconciled;
            if (_monitorMode == CctvMonitorMode.Off)
            {
                _operatorId = -1;
                ResetLocalSentFeedTracking();
                ClearPendingClaim();
                ForceExitLocalFocusSuppressed("external-power-off");
                bool previousApplying = _applyingMonitorPower;
                _applyingMonitorPower = true;
                try
                {
                    CCTVVanillaMonitorDisplay.SetCctvModeActive(false, announce: false);
                }
                finally
                {
                    _applyingMonitorPower = previousApplying;
                }
            }

            CCTVVanillaMonitorButtons.InvalidateButtonState();
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] Reconciled monitor feed mode after external SwitchScreenOn({on}): mode={FormatMode(_monitorMode)}.");
        }

        /// <summary>
        /// Ensures the vanilla/GI map screen is powered on before CCTV binds its slots
        /// on the deferred press-contact flip path.
        /// </summary>
        internal static void EnsureMapScreenPoweredOnForCctv()
        {
            bool previousApplying = _applyingMonitorPower;
            _applyingMonitorPower = true;
            try
            {
                SetMapScreenPowerIfNeeded(on: true);
            }
            finally
            {
                _applyingMonitorPower = previousApplying;
            }
        }

        private static void OnLocalChairEntered(PlayerControllerB player)
        {
            // Safety net for entry paths that bypass RequestEntry (debug tools,
            // the standalone-terminal interactable): claim late so the bezel
            // buttons still lock and other clients still learn the feed state.
            int playerId = GetPlayerId(player);
            if (playerId < 0 || _operatorId == playerId) return;

            if (_message == null)
            {
                ApplyState(CctvMonitorMode.Cctv, operatorId: playerId, "late-claim-offline");
                return;
            }
            SendRequest(new CCTVFeedStateMessage { Kind = KindRequestClaim, PlayerId = playerId });
        }

        private static void OnLocalChairExited(PlayerControllerB player)
        {
            ReleaseLocalEntryClaim(player, "chair-exited");
        }

        internal static void ReleaseLocalEntryClaim(PlayerControllerB player, string reason)
        {
            if (_suppressReleaseRequest)
            {
                ClearPendingClaim();
                return;
            }

            int playerId = GetPlayerId(player);
            if (playerId < 0 && IsLocalOperator)
                playerId = _operatorId;

            bool hadPendingClaim = _claimPlayer != null;
            ClearPendingClaim();
            if (playerId < 0 || (_operatorId != playerId && !hadPendingClaim))
                return;

            SurveillanceBootstrap.Log?.LogDebug(
                $"[LethalCCTV] Releasing local CCTV entry claim ({reason ?? "unspecified"}) for player #{playerId}.");
            if (_message == null)
            {
                if (_operatorId == playerId)
                    ApplyState(_monitorMode, operatorId: -1, "offline-release-" + (reason ?? "unspecified"));
                return;
            }
            SendRequest(new CCTVFeedStateMessage { Kind = KindRequestRelease, PlayerId = playerId });
        }

        private static void SendRequest(CCTVFeedStateMessage message)
        {
            try
            {
                _message.SendServer(message);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Feed sync request stayed local: {ex.Message}");
                // Fail open locally so solo/offline play is never locked out.
                switch (message.Kind)
                {
                    case KindRequestClaim:
                        Action confirmed = _claimConfirmed;
                        ClearPendingClaim();
                        ApplyState(CctvMonitorMode.Cctv, operatorId: message.PlayerId, "send-failed-claim");
                        confirmed?.Invoke();
                        break;
                    case KindRequestRelease:
                        if (_operatorId == message.PlayerId)
                            ApplyState(_monitorMode, operatorId: -1, "send-failed-release");
                        break;
                    case KindRequestToggle:
                        ApplyState(
                            CctvBezelButtonPolicy.NextMonitorMode(_monitorMode, IsShipLandedForCctv()),
                            _operatorId,
                            "send-failed-cycle");
                        break;
                }
            }
        }

        private static void OnServerReceived(CCTVFeedStateMessage data, ulong sender)
        {
            StartOfRound sor = StartOfRound.Instance;
            PlayerControllerB[] players = sor != null ? sor.allPlayerScripts : null;
            CctvFeedServerAction action = _serverAuthority.ProcessServerMessage(
                data,
                sender,
                players,
                CCTVTerminalUnlockable.IsPurchased(),
                IsShipLandedForCctv());

            switch (action)
            {
                case CctvFeedServerAction.BroadcastState:
                    BroadcastState();
                    break;
                case CctvFeedServerAction.RelayAim:
                    try { _message?.SendClients(data); }
                    catch (Exception ex)
                    {
                        SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Operator aim relay failed: {ex.Message}");
                    }
                    break;
                case CctvFeedServerAction.SendSnapshotToSender:
                    SendStateToClient(sender);
                    break;
            }
        }

        private static CCTVFeedStateMessage BuildServerStateMessage()
        {
            return _serverAuthority.BuildStateMessage();
        }

        private static void BroadcastState()
        {
            try
            {
                _message?.SendClients(BuildServerStateMessage());
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Feed sync broadcast failed: {ex.Message}");
            }
        }

        private static void OnClientReceived(CCTVFeedStateMessage data)
        {
            if (data == null)
                return;

            if (data.Kind == KindOperatorAim)
            {
                if (!HasOperator || data.PlayerId != _operatorId || !IsFeedCctv) return;
                _remoteFeedKind = data.FeedKind;
                _remoteFeedTargetId = data.FeedTargetId;
                _remoteYawQuantized = data.YawQuantized;
                _remotePitchQuantized = data.PitchQuantized;
                _remoteZoomFovQuantized = data.ZoomFovQuantized;
                if (!MonitorFocus.IsFocused && !IsLocalOperator)
                {
                    var active = MonitorFocus.GetActiveCamera();
                    if (active == null || active.CameraIndex != data.FeedTargetId)
                        ApplyRemoteFeedStateToObserverIfApplicable();
                    else ApplyObserverLens(active, received: true);
                }
                return;
            }

            if (data.Kind != KindState)
                return;

            _remoteFeedKind = data.FeedKind;
            _remoteFeedTargetId = data.FeedTargetId;
            _remoteYawQuantized = data.YawQuantized;
            _remotePitchQuantized = data.PitchQuantized;
            _remoteZoomFovQuantized = data.ZoomFovQuantized;
            ApplyState(
                CctvBezelButtonPolicy.DecodeWireMode(data.FeedMode),
                data.OperatorId,
                "network-state",
                activeSlot: data.ActiveSlot);
        }

        private static void ApplyState(
            CctvMonitorMode mode,
            int operatorId,
            string reason,
            int? activeSlot = null,
            bool allowPowerOn = true)
        {
            bool modeChanged = _monitorMode != mode;
            bool operatorChanged = _operatorId != operatorId;
            _monitorMode = mode;
            _operatorId = operatorId;

            if (activeSlot.HasValue)
            {
                _remoteActiveSlot = activeSlot.Value;
            }
            // A valid slot with no operator is NOT "unmanned, nothing to
            // show": it is "the last feed left on the display". Only the explicit
            // resets (orbit, new claim, local reset) clear the slot; consumers
            // that need "is somebody seated" must read HasOperator instead.
            if (operatorId < 0)
            {
                ResetLocalSentFeedTracking();
                if (_remoteFeedKind == (byte)SurveillanceFeedKind.Bodycam)
                {
                    _remoteFeedKind = (byte)SurveillanceFeedKind.Facility;
                    _remoteFeedTargetId = CCTVFeedStateMessage.UnsetTargetId;
                }
                if (!MonitorFocus.IsFocused)
                    MonitorFocus.ResetBodycamOnUnmannedExit();
            }
            else if (mode != CctvMonitorMode.Cctv && !MonitorFocus.IsFocused)
            {
                MonitorFocus.ResetBodycamOnUnmannedExit();
            }

            if (modeChanged || operatorChanged)
            {
                CctvFeedFraming.Clear();
                CCTVVanillaMonitorButtons.InvalidateButtonState();
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] Monitor feed state applied ({reason}): mode={FormatMode(mode)} operator={(operatorId < 0 ? "none" : "#" + operatorId)}.");
            }

            if (mode == CctvMonitorMode.Off)
            {
                ClearPendingClaim();
                ForceExitLocalFocusSuppressed("monitor-power-off");
            }

            ApplyFeedToDisplayInternal(allowPowerOn);
            ResolvePendingClaim();
        }

        private static void ForceExitLocalFocusSuppressed(string reason)
        {
            if (!MonitorFocus.IsFocused && !MonitorFocus.IsEntryPoseSettleActive)
                return;

            bool previousSuppress = _suppressReleaseRequest;
            _suppressReleaseRequest = true;
            try
            {
                MonitorFocus.ForceExit(reason);
            }
            finally
            {
                _suppressReleaseRequest = previousSuppress;
            }
        }

        /// <summary>
        /// Push the current feed/power state into the display hijack and vanilla map screen.
        /// Also the reapply hook for round lifecycle events (cameras ready, monitor respawn).
        /// </summary>
        internal static void ApplyFeedToDisplay()
        {
            ApplyFeedToDisplayInternal(allowPowerOn: CCTVShipSystemsBridge.IsShipPowerOnline());
        }

        private static void ApplyFeedToDisplayInternal(bool allowPowerOn)
        {
            bool purchased = CCTVTerminalUnlockable.IsPurchased();
            bool wantCctv = _monitorMode == CctvMonitorMode.Cctv && purchased;
            bool wantOff = _monitorMode == CctvMonitorMode.Off;

            // While the local enter animation is mid-press, the claim broadcast
            // must not flip the display early — MonitorFocus completes the flip
            // at press contact (and flushes it on any early exit).
            if (wantCctv && MonitorFocus.IsStationFeedFlipPending)
                return;

            bool previousApplying = _applyingMonitorPower;
            _applyingMonitorPower = true;
            try
            {
                if (wantCctv)
                {
                    // Wake an Off mapScreen BEFORE binding CCTV so ScreenBinding captures
                    // onScreenMat, GI restores wall power, and currentCameraDisabled is false.
                    if (allowPowerOn)
                        SetMapScreenPowerIfNeeded(on: true);
                    CCTVVanillaMonitorDisplay.SetCctvModeActive(true, announce: false);
                    ApplyRemoteFeedStateToObserverIfApplicable();
                    CCTVVanillaMonitorDisplay.PrimeMonitorOwnershipNow(renderNow: false);
                }
                else
                {
                    if (_monitorMode == CctvMonitorMode.Cctv)
                        ApplyRemoteFeedStateToObserverIfApplicable();
                    // Release CCTV bindings and disable reassertion FIRST so vanilla and GI
                    // SwitchScreenOn(false) never see CCTV's runtime material or get overwritten.
                    CCTVVanillaMonitorDisplay.SetCctvModeActive(false, announce: false);
                    if (wantOff)
                        SetMapScreenPowerIfNeeded(on: false);
                    else if (purchased && allowPowerOn)
                        SetMapScreenPowerIfNeeded(on: true);
                }
            }
            finally
            {
                _applyingMonitorPower = previousApplying;
            }
        }

        private static void SetMapScreenPowerIfNeeded(bool on)
        {
            StartOfRound sor = StartOfRound.Instance;
            ManualCameraRenderer mapScreen = sor != null ? sor.mapScreen : null;
            if (mapScreen == null)
                return;

            bool currentlyOn = !mapScreen.currentCameraDisabled;
            if (currentlyOn == on)
                return;

            mapScreen.SwitchScreenOn(on);
        }

        private static void SyncClientStateAndPurchase(NetworkManager network)
        {
            bool purchased = CCTVTerminalUnlockable.IsPurchased();
            bool purchaseBecameTrue = purchased && !_lastObservedPurchased;
            _lastObservedPurchased = purchased;

            bool isRemoteClient = network != null && network.IsListening && !network.IsServer && network.IsConnectedClient;
            if (!isRemoteClient)
            {
                _pulledStateForMapScreen = null;
                if (purchaseBecameTrue)
                    ApplyFeedToDisplayInternal(allowPowerOn: CCTVShipSystemsBridge.IsShipPowerOnline());
                return;
            }

            StartOfRound sor = StartOfRound.Instance;
            ManualCameraRenderer mapScreen = sor != null ? sor.mapScreen : null;
            PlayerControllerB localPlayer = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            // Wait until localPlayerController is bound (strictly after StartOfRound.Start's
            // SwitchMapMonitorPurpose(true)) so the pull cannot be overwritten by scene init.
            // Latch only once the send succeeds so a transient registration window retries.
            if (mapScreen != null && localPlayer != null &&
                (!ReferenceEquals(mapScreen, _pulledStateForMapScreen) || purchaseBecameTrue))
            {
                if (TryPullStateFromServer())
                    _pulledStateForMapScreen = mapScreen;
            }

            if (purchaseBecameTrue)
                ApplyFeedToDisplayInternal(allowPowerOn: CCTVShipSystemsBridge.IsShipPowerOnline());
        }

        private static bool TryPullStateFromServer()
        {
            if (_message == null)
                return false;

            try
            {
                _message.SendServer(new CCTVFeedStateMessage { Kind = KindRequestState, PlayerId = -1 });
                return true;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Monitor state pull skipped: {ex.Message}");
                return false;
            }
        }

        private static void SendStateToClient(ulong clientId)
        {
            if (_message == null)
                return;

            try
            {
                _message.SendClient(clientId, BuildServerStateMessage());
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug(
                    $"[LethalCCTV] Targeted monitor state send to client {clientId} failed: {ex.Message}");
            }
        }

        private static void SyncLateJoinReplays(NetworkManager network)
        {
            bool wantAttached = network != null && network.IsListening && network.IsServer;
            if (!wantAttached)
            {
                DetachServerCallbacks();
                return;
            }

            if (!ReferenceEquals(_subscribedNetwork, network))
            {
                DetachServerCallbacks();
                network.OnClientConnectedCallback += OnClientConnected;
                network.OnClientDisconnectCallback += OnClientDisconnected;
                _subscribedNetwork = network;
            }

            if (_pendingLateJoinReplays.Count == 0 || _message == null)
                return;

            float now = Time.realtimeSinceStartup;
            for (int i = _pendingLateJoinReplays.Count - 1; i >= 0; i--)
            {
                PendingLateJoinReplay pending = _pendingLateJoinReplays[i];
                if (!network.ConnectedClients.ContainsKey(pending.ClientId))
                {
                    _pendingLateJoinReplays.RemoveAt(i);
                    continue;
                }

                if (now < pending.NextAttemptAt)
                    continue;

                SendStateToClient(pending.ClientId);

                pending.AttemptsRemaining--;
                if (pending.AttemptsRemaining <= 0)
                {
                    _pendingLateJoinReplays.RemoveAt(i);
                    continue;
                }

                pending.NextAttemptAt = now + LateJoinReplayIntervalSeconds;
                _pendingLateJoinReplays[i] = pending;
            }
        }

        private static void DetachServerCallbacks()
        {
            NetworkManager previous = _subscribedNetwork;
            _subscribedNetwork = null;
            _pendingLateJoinReplays.Clear();

            if (ReferenceEquals(previous, null) || previous == null)
                return;

            try
            {
                previous.OnClientConnectedCallback -= OnClientConnected;
                previous.OnClientDisconnectCallback -= OnClientDisconnected;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug(
                    $"[LethalCCTV] Monitor feed sync callback detach skipped: {ex.Message}");
            }
        }

        private static void OnClientConnected(ulong clientId)
        {
            if (clientId == NetworkManager.ServerClientId)
                return;

            for (int i = 0; i < _pendingLateJoinReplays.Count; i++)
            {
                if (_pendingLateJoinReplays[i].ClientId != clientId)
                    continue;

                _pendingLateJoinReplays[i] = new PendingLateJoinReplay(clientId);
                return;
            }

            _pendingLateJoinReplays.Add(new PendingLateJoinReplay(clientId));
        }

        private static void OnClientDisconnected(ulong clientId)
        {
            for (int i = _pendingLateJoinReplays.Count - 1; i >= 0; i--)
            {
                if (_pendingLateJoinReplays[i].ClientId == clientId)
                    _pendingLateJoinReplays.RemoveAt(i);
            }

            NetworkManager subscribed = _subscribedNetwork;
            if (!ReferenceEquals(subscribed, null) && subscribed != null && clientId == subscribed.LocalClientId)
            {
                DetachServerCallbacks();
                return;
            }

            StartOfRound sor = StartOfRound.Instance;
            PlayerControllerB[] players = sor != null ? sor.allPlayerScripts : null;
            if (_serverAuthority.HandleClientDisconnected(clientId, players))
                BroadcastState();
        }

        private static void ResolvePendingClaim()
        {
            if (_claimPlayer == null) return;

            int claimId = GetPlayerId(_claimPlayer);
            if (_operatorId == claimId && claimId >= 0)
            {
                Action confirmed = _claimConfirmed;
                ClearPendingClaim();
                confirmed?.Invoke();
            }
            else if (HasOperator)
            {
                Action<string> denied = _claimDenied;
                ClearPendingClaim();
                denied?.Invoke("Another employee is on the cameras.");
            }
            // No operator at all yet: state broadcast raced ahead of our claim;
            // keep waiting for the claim's own broadcast (or the timeout).
        }

        private static void ClearPendingClaim()
        {
            _claimPlayer = null;
            _claimConfirmed = null;
            _claimDenied = null;
            _claimTimeoutAt = 0f;
        }

        private static void ApplyRemoteFeedStateToObserverIfApplicable()
        {
            if (MonitorFocus.IsFocused || IsLocalOperator)
                return;
            if (_remoteFeedTargetId == CCTVFeedStateMessage.UnsetTargetId)
                return;

            SurveillanceFeedKind kind = _remoteFeedKind == (byte)SurveillanceFeedKind.Bodycam
                ? SurveillanceFeedKind.Bodycam
                : SurveillanceFeedKind.Facility;
            MonitorFocus.ApplyRemoteObserverFeedState(kind, _remoteFeedTargetId);
        }

        internal static bool IsObserverTarget(CCTVCamera camera) =>
            IsFeedCctv && !MonitorFocus.IsFocused && !IsLocalOperator &&
            _remoteFeedKind == (byte)SurveillanceFeedKind.Facility &&
            _remoteFeedTargetId != CCTVFeedStateMessage.UnsetTargetId && camera != null &&
            !camera.IsDynamicFeed && camera.CameraIndex == _remoteFeedTargetId;

        internal static void ApplyObserverLens(CCTVCamera target, bool received = false, bool selection = false)
        {
            if (!IsObserverTarget(target) || target.Cam == null) return;
            float yaw = CCTVFeedStateMessage.DequantizeAngle(_remoteYawQuantized);
            float pitch = CCTVFeedStateMessage.DequantizeAngle(_remotePitchQuantized);
            bool moved = target.AllowsOperatorRotation &&
                (Mathf.Abs(target.YawOffsetDeg - yaw) > 0.005f || Mathf.Abs(target.PitchOffsetDeg - pitch) > 0.005f);
            if (moved)
            {
                target.YawOffsetDeg = yaw;
                target.PitchOffsetDeg = pitch;
                target.ApplyOffsets(observerSnapshot: true);
            }
            if (target.AllowsOperatorRotation && received && (selection || moved))
                CctvCameraSweepMotor.NotifyManualControl(target);

            bool lensChanged = RestoreObserverFov(target);
            if (selection || lensChanged || (received && moved))
            {
                QuadCameraAssignment.RequestWakeAllSlots();
                CCTVVanillaMonitorDisplay.NotifyActiveFeedChanged();
                if (target.IsInteriorFeed)
                    CCTVVanillaMonitorDisplay.RequestObserverRefresh(target, selection || lensChanged);
            }
        }

        private static bool RestoreObserverFov(CCTVCamera target)
        {
            if (target.Cam == null) return false;
            float before = target.Cam.fieldOfView;
            if (_remoteZoomFovQuantized != 0)
                CctvFeedFraming.Show(target, CCTVFeedStateMessage.DequantizeFov(_remoteZoomFovQuantized));
            else CctvFeedFraming.Clear();
            return Mathf.Abs(before - target.Cam.fieldOfView) > 0.005f;
        }

        private static void ResetLocalSentFeedTracking()
        {
            if (!IsFeedCctv)
            {
                _remoteZoomFovQuantized = 0;
                CctvFeedFraming.Clear();
            }
            _lastSentActiveSlot = -1;
            _lastSentFeedKind = byte.MaxValue;
            _lastSentFeedTargetId = CCTVFeedStateMessage.UnsetTargetId;
            _lastSentYawQuantized = short.MaxValue;
            _lastSentPitchQuantized = short.MaxValue;
            _lastSentZoomFovQuantized = ushort.MaxValue;
            _nextOperatorAimSendAt = 0f;
        }

        private static void ResetLocal(string reason)
        {
            _serverAuthority.Reset();
            ClearPendingClaim();
            _monitorMode = CctvMonitorMode.Vanilla;
            _operatorId = -1;
            _remoteActiveSlot = -1;
            _remoteFeedKind = (byte)SurveillanceFeedKind.Facility;
            _remoteFeedTargetId = CCTVFeedStateMessage.UnsetTargetId;
            _remoteYawQuantized = 0;
            _remotePitchQuantized = 0;
            _remoteZoomFovQuantized = 0;
            ResetLocalSentFeedTracking();
            _applyingMonitorPower = false;
            _suppressReleaseRequest = false;
            _pulledStateForMapScreen = null;
            _lastObservedPurchased = false;
            SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Monitor feed state reset locally ({reason}).");
        }

        private static string FormatMode(CctvMonitorMode mode)
        {
            switch (mode)
            {
                case CctvMonitorMode.Cctv: return "cctv";
                case CctvMonitorMode.Off: return "off";
                default: return "vanilla";
            }
        }

        private static int GetPlayerId(PlayerControllerB player)
        {
            return player != null ? (int)player.playerClientId : -1;
        }
    }
}
