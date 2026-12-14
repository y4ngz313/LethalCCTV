using GameNetcodeStuff;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Guards remote 3rd-person station animation reconciliation (Ship CCTV and Facility Mainframe)
    /// against double-entry and post-exit re-seating races when operator occupancy state arrives
    /// one round-trip ahead of the explicit Enter/Exit animation packet.
    /// </summary>
    internal struct StationReconcileGate
    {
        internal const float ReconcileStartupGraceSeconds = 1.0f;
        internal const float PostExitCooldownSeconds = 1.0f;
        internal const float FailureRetrySeconds = 1.0f;

        private int _observedOperatorId;
        private float _observedOperatorSince;
        private int _postExitPlayerId;
        private float _postExitUntil;
        private int _retryPlayerId;
        private float _retryUntil;

        internal void Reset()
        {
            _observedOperatorId = -1;
            _observedOperatorSince = 0f;
            _postExitPlayerId = -1;
            _postExitUntil = 0f;
            _retryPlayerId = -1;
            _retryUntil = 0f;
        }

        internal static bool ShouldRestartOnExplicitEnter(bool hasExistingSession, bool existingIsActiveOrNotWindingDown)
        {
            return hasExistingSession && !existingIsActiveOrNotWindingDown;
        }

        internal void NoteExplicitEnter(int playerId)
        {
            if (_postExitPlayerId == playerId)
            {
                _postExitPlayerId = -1;
                _postExitUntil = 0f;
            }
            if (_retryPlayerId == playerId)
            {
                _retryPlayerId = -1;
                _retryUntil = 0f;
            }
        }

        internal void NoteStartSucceeded(int playerId)
        {
            if (_retryPlayerId == playerId)
            {
                _retryPlayerId = -1;
                _retryUntil = 0f;
            }
        }

        internal void NoteStartFailed(int playerId, float now)
        {
            _retryPlayerId = playerId;
            _retryUntil = now + FailureRetrySeconds;
        }

        internal void NoteRemoteExit(int playerId, float now)
        {
            _postExitPlayerId = playerId;
            _postExitUntil = now + PostExitCooldownSeconds;
        }

        internal bool ShouldReconcileStart(
            int replicatedOperatorId,
            int localPlayerId,
            bool hasRemoteSession,
            float now)
        {
            if (replicatedOperatorId < 0)
            {
                _observedOperatorId = -1;
                _observedOperatorSince = 0f;
                return false;
            }

            if (replicatedOperatorId != _observedOperatorId)
            {
                _observedOperatorId = replicatedOperatorId;
                _observedOperatorSince = now;
            }

            if (replicatedOperatorId == localPlayerId || hasRemoteSession)
                return false;

            if (_postExitPlayerId == replicatedOperatorId && now < _postExitUntil)
                return false;

            if (_retryPlayerId == replicatedOperatorId && now < _retryUntil)
                return false;

            if (now - _observedOperatorSince < ReconcileStartupGraceSeconds)
                return false;

            return true;
        }
    }

    /// <summary>
    /// Tracks a client's pending Facility Mainframe occupancy claim and guarantees that
    /// timed-out, cancelled, or unexpected server grants always emit ReleaseOperatorClaim()
    /// instead of leaving a ghost occupant on the server and remote peers.
    /// </summary>
    internal struct MainframeClientClaimTracker
    {
        internal const float DefaultTimeoutSeconds = 1.0f;

        internal bool IsClaimPending { get; private set; }
        internal int ClaimPlayerId { get; private set; }
        internal float ClaimDeadline { get; private set; }

        internal void Reset()
        {
            IsClaimPending = false;
            ClaimPlayerId = -1;
            ClaimDeadline = 0f;
        }

        internal void BeginClaim(int playerId, float now, float timeoutSeconds = DefaultTimeoutSeconds)
        {
            IsClaimPending = true;
            ClaimPlayerId = playerId;
            ClaimDeadline = now + timeoutSeconds;
        }

        internal bool TickTimeout(float now, out bool shouldSendRelease)
        {
            if (IsClaimPending && now >= ClaimDeadline)
            {
                Reset();
                shouldSendRelease = true;
                return true;
            }

            shouldSendRelease = false;
            return false;
        }

        internal void ResolveClaimResult(
            bool granted,
            int grantedOperatorId,
            int localPlayerId,
            bool hasActiveLocalSession,
            out bool shouldStartSession,
            out bool shouldSendRelease)
        {
            bool wasPendingForLocal = IsClaimPending && localPlayerId >= 0 && ClaimPlayerId == localPlayerId;
            Reset();

            if (!granted)
            {
                shouldStartSession = false;
                shouldSendRelease = false;
                return;
            }

            if (!wasPendingForLocal ||
                hasActiveLocalSession ||
                localPlayerId < 0 ||
                (grantedOperatorId >= 0 && grantedOperatorId != localPlayerId))
            {
                shouldStartSession = false;
                shouldSendRelease = !hasActiveLocalSession;
                return;
            }

            shouldStartSession = true;
            shouldSendRelease = false;
        }

        internal void ResolveReplicatedOperatorChange(
            int newOperatorId,
            int localPlayerId,
            bool hasActiveLocalSession,
            out bool shouldSendRelease)
        {
            shouldSendRelease = localPlayerId >= 0 &&
                newOperatorId == localPlayerId &&
                !IsClaimPending &&
                !hasActiveLocalSession;
        }

        internal bool Cancel(out bool shouldSendRelease)
        {
            shouldSendRelease = IsClaimPending;
            Reset();
            return shouldSendRelease;
        }
    }

    internal enum CctvFeedServerAction : byte
    {
        Ignore = 0,
        BroadcastState = 1,
        RelayAim = 2,
        SendSnapshotToSender = 3,
    }

    /// <summary>
    /// Authoritative server state, sender-to-player validation, and camera-throttle policy for
    /// Ship CCTV feed and pan/tilt/zoom replication.
    /// </summary>
    internal sealed class CctvFeedSyncAuthority
    {
        internal const byte KindRequestClaim = 1;
        internal const byte KindRequestRelease = 2;
        internal const byte KindRequestToggle = 3;
        internal const byte KindState = 4;
        internal const byte KindRequestActiveSlot = 5;
        internal const byte KindRequestState = 6;
        internal const byte KindRequestFeedSelection = 7;
        internal const byte KindOperatorAim = 8;

        internal int OperatorId = -1;
        internal CctvMonitorMode MonitorMode = CctvMonitorMode.Vanilla;
        internal int ActiveSlot = -1;
        internal byte FeedKind = (byte)SurveillanceFeedKind.Facility;
        internal int FeedTargetId = CCTVFeedStateMessage.UnsetTargetId;
        internal short YawQuantized;
        internal short PitchQuantized;
        internal ushort ZoomFovQuantized;

        internal void Reset()
        {
            OperatorId = -1;
            MonitorMode = CctvMonitorMode.Vanilla;
            ActiveSlot = -1;
            FeedKind = (byte)SurveillanceFeedKind.Facility;
            FeedTargetId = CCTVFeedStateMessage.UnsetTargetId;
            YawQuantized = 0;
            PitchQuantized = 0;
            ZoomFovQuantized = 0;
        }

        internal void ClearOperatorAndRevertBodycam(bool retainLens = false)
        {
            OperatorId = -1;
            // Only a live exit can flush the operator's manual lens. A disconnect,
            // blackout or death may leave the temporary take in the last snapshot.
            if (!retainLens) ZoomFovQuantized = 0;
            if (FeedKind == (byte)SurveillanceFeedKind.Bodycam)
            {
                FeedKind = (byte)SurveillanceFeedKind.Facility;
                FeedTargetId = CCTVFeedStateMessage.UnsetTargetId;
            }
        }

        internal bool HandleClientDisconnected(ulong clientId, PlayerControllerB[] players)
        {
            if (OperatorId < 0 || players == null)
                return false;

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB candidate = players[i];
                if (candidate != null &&
                    candidate.actualClientId == clientId &&
                    (int)candidate.playerClientId == OperatorId)
                {
                    ClearOperatorAndRevertBodycam();
                    return true;
                }
            }

            return false;
        }

        internal static PlayerControllerB FindPlayerById(PlayerControllerB[] players, int playerId)
        {
            if (players == null || playerId < 0)
                return null;

            if (playerId < players.Length)
            {
                PlayerControllerB direct = players[playerId];
                if (direct != null && (int)direct.playerClientId == playerId)
                    return direct;
            }

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB candidate = players[i];
                if (candidate != null && (int)candidate.playerClientId == playerId)
                    return candidate;
            }

            return null;
        }

        internal static bool IsSenderMatchingPlayer(
            PlayerControllerB[] players,
            int playerId,
            ulong senderClientId,
            bool requireAliveAndControlled)
        {
            PlayerControllerB player = FindPlayerById(players, playerId);
            if (player == null || player.actualClientId != senderClientId)
                return false;

            if (requireAliveAndControlled && (player.isPlayerDead || !player.isPlayerControlled))
                return false;

            return true;
        }

        internal static bool ShouldThrottleSuppressFacilityCameras(
            bool isFacilityFeedActive,
            bool isLocalFocused,
            bool hasOperator,
            bool isCctvModeActive)
        {
            if (isFacilityFeedActive)
                return false;

            return isLocalFocused || (hasOperator && isCctvModeActive);
        }

        internal CctvFeedServerAction ProcessServerMessage(
            CCTVFeedStateMessage data,
            ulong senderClientId,
            PlayerControllerB[] players,
            bool terminalPurchased,
            bool shipLanded)
        {
            if (data == null)
                return CctvFeedServerAction.Ignore;

            switch (data.Kind)
            {
                case KindRequestClaim:
                    if (!IsSenderMatchingPlayer(players, data.PlayerId, senderClientId, requireAliveAndControlled: true))
                        return CctvFeedServerAction.Ignore;
                    if (OperatorId < 0 || OperatorId == data.PlayerId)
                    {
                        OperatorId = data.PlayerId;
                        MonitorMode = CctvMonitorMode.Cctv;
                        if (ActiveSlot < 0)
                            ActiveSlot = 0;
                    }
                    return CctvFeedServerAction.BroadcastState;

                case KindRequestRelease:
                    if (OperatorId != data.PlayerId)
                        return CctvFeedServerAction.Ignore;
                    if (!IsSenderMatchingPlayer(players, data.PlayerId, senderClientId, requireAliveAndControlled: false))
                        return CctvFeedServerAction.Ignore;
                    var leaving = FindPlayerById(players, data.PlayerId);
                    ClearOperatorAndRevertBodycam(leaving.isPlayerControlled && !leaving.isPlayerDead);
                    return CctvFeedServerAction.BroadcastState;

                case KindRequestToggle:
                    if (OperatorId >= 0 || !terminalPurchased)
                        return CctvFeedServerAction.Ignore;
                    MonitorMode = CctvBezelButtonPolicy.NextMonitorMode(MonitorMode, shipLanded);
                    return CctvFeedServerAction.BroadcastState;

                case KindRequestActiveSlot:
                    if (OperatorId != data.PlayerId || ActiveSlot == data.ActiveSlot)
                        return CctvFeedServerAction.Ignore;
                    if (!IsSenderMatchingPlayer(players, data.PlayerId, senderClientId, requireAliveAndControlled: true))
                        return CctvFeedServerAction.Ignore;
                    ActiveSlot = data.ActiveSlot;
                    return CctvFeedServerAction.BroadcastState;

                case KindRequestFeedSelection:
                    if (OperatorId != data.PlayerId)
                        return CctvFeedServerAction.Ignore;
                    if (!IsSenderMatchingPlayer(players, data.PlayerId, senderClientId, requireAliveAndControlled: true))
                        return CctvFeedServerAction.Ignore;
                    ActiveSlot = data.ActiveSlot >= 0 ? data.ActiveSlot : 0;
                    FeedKind = data.FeedKind;
                    FeedTargetId = data.FeedTargetId;
                    YawQuantized = data.YawQuantized;
                    PitchQuantized = data.PitchQuantized;
                    ZoomFovQuantized = data.ZoomFovQuantized;
                    return CctvFeedServerAction.BroadcastState;

                case KindOperatorAim:
                    if (OperatorId != data.PlayerId)
                        return CctvFeedServerAction.Ignore;
                    if (!IsSenderMatchingPlayer(players, data.PlayerId, senderClientId, requireAliveAndControlled: true))
                        return CctvFeedServerAction.Ignore;
                    FeedKind = data.FeedKind;
                    FeedTargetId = data.FeedTargetId;
                    YawQuantized = data.YawQuantized;
                    PitchQuantized = data.PitchQuantized;
                    ZoomFovQuantized = data.ZoomFovQuantized;
                    return CctvFeedServerAction.RelayAim;

                case KindRequestState:
                    return CctvFeedServerAction.SendSnapshotToSender;

                default:
                    return CctvFeedServerAction.Ignore;
            }
        }

        internal CCTVFeedStateMessage BuildStateMessage()
        {
            return new CCTVFeedStateMessage
            {
                Kind = KindState,
                PlayerId = -1,
                FeedMode = (byte)MonitorMode,
                OperatorId = OperatorId,
                ActiveSlot = ActiveSlot,
                FeedKind = FeedKind,
                FeedTargetId = FeedTargetId,
                YawQuantized = YawQuantized,
                PitchQuantized = PitchQuantized,
                ZoomFovQuantized = ZoomFovQuantized,
            };
        }
    }
}
