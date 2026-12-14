using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Network mirror for operator animation state. One-shot messages for
    /// enter/exit/button/slot/control/radar; while the operator steers a camera
    /// the joystick direction goes out through CctvJoystickSendGate (on a
    /// change, else a heartbeat, never per-frame).
    /// Remote clients apply the messages to an OperatorAnimSession on that
    /// player so everyone sees the operator lean in and work the console.
    /// </summary>
    internal static class CCTVOperatorAnimSync
    {
        private const string CHANNEL = "y4ngz_cctv_anim_v1";
        private const float JoystickDiagnosticInterval = 1f;
        private const float MainframeTypingSendInterval = 0.10f;
        private const float ReconcileRetrySeconds = 1.0f;
        internal const string MainframeDefaultStopTrigger = "SA_stopAnimation";

        private const byte KindEnter = 1;
        private const byte KindExit = 2;
        private const byte KindCameraControl = 3;
        private const byte KindButtonPress = 4;
        private const byte KindSelectCamera = 5;
        private const byte KindRadarLook = 6;
        private const byte KindJoystick = 7;
        private const byte KindMainframeEnter = 8;
        private const byte KindMainframeExit = 9;
        private const byte KindMainframeTyping = 10;

        private sealed class RemoteMainframeSession
        {
            public int PlayerId;
            public PlayerControllerB Player;
            public ulong MainframeNetId;
            public object OverlayHandle;
            public float StartedAt;
            public float TypingPulseUntil;
            public float TypingWeight;
            public bool WindingDown;
            public float ExitStartedAt;
        }

        private static CctvMessageChannel<CCTVOperatorAnimMessage> _message;
        private static readonly Dictionary<int, OperatorAnimSession> _remoteSessions =
            new Dictionary<int, OperatorAnimSession>();
        private static readonly Dictionary<int, RemoteMainframeSession> _remoteMainframeSessions =
            new Dictionary<int, RemoteMainframeSession>();
        private static StationReconcileGate _cctvReconcileGate;
        private static StationReconcileGate _mainframeReconcileGate;
        private static readonly List<int> _endedSessionIds = new List<int>();
        private static readonly List<int> _endedMainframeIds = new List<int>();
        private static readonly Dictionary<int, float> _nextRemoteJoystickDiagnosticAt =
            new Dictionary<int, float>();
        private static readonly HashSet<int> _remoteJoystickDiagnosticLogged = new HashSet<int>();
        private static float _nextLocalJoystickDiagnosticAt;
        private static float _nextMainframeTypingSendAt;
        private static readonly CctvJoystickSendGate _joystickSendGate = new CctvJoystickSendGate();
        private static bool _localJoystickDiagnosticLogged;

        internal static void Initialize()
        {
            if (_message != null) return;
            try
            {
                _message = new CctvMessageChannel<CCTVOperatorAnimMessage>(
                    CHANNEL,
                    CCTVOperatorAnimMessage.Write,
                    CCTVOperatorAnimMessage.Read,
                    onServerReceived: OnServerReceived,
                    onClientReceived: OnClientReceived);
                SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] Operator anim sync channel '{CHANNEL}' connected.");
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Operator anim sync unavailable (animations stay local): {ex.Message}");
                _message = null;
            }
        }

        internal static void Shutdown()
        {
            ClearAllRemoteSessions("sync-shutdown");
            _message?.Shutdown();
            _message = null;
        }

        internal static void ResetRound()
        {
            ClearAllRemoteSessions("round-reset");
        }

        private static void ClearAllRemoteSessions(string reason)
        {
            foreach (KeyValuePair<int, OperatorAnimSession> pair in _remoteSessions)
                pair.Value?.EndImmediate(reason);
            _remoteSessions.Clear();

            foreach (KeyValuePair<int, RemoteMainframeSession> pair in _remoteMainframeSessions)
                StopRemoteMainframeImmediate(pair.Value, reason, restoreFlags: true, requestStop: true);
            _remoteMainframeSessions.Clear();

            _cctvReconcileGate.Reset();
            _mainframeReconcileGate.Reset();
            _nextRemoteJoystickDiagnosticAt.Clear();
            _remoteJoystickDiagnosticLogged.Clear();
            _nextMainframeTypingSendAt = 0f;
        }

        internal static void TickRemoteHandsAfterCamera()
        {
            foreach (OperatorAnimSession session in _remoteSessions.Values)
                session?.TickRemoteOperatorPose();
        }

        internal static void Tick()
        {
            ReconcileRemoteCctvSessions();
            if (_remoteSessions.Count > 0)
            {
                _endedSessionIds.Clear();
                foreach (KeyValuePair<int, OperatorAnimSession> pair in _remoteSessions)
                {
                    OperatorAnimSession session = pair.Value;
                    if (session == null)
                    {
                        _endedSessionIds.Add(pair.Key);
                        continue;
                    }
                    session.Tick();
                    if (!session.IsActive && !session.IsWindingDown)
                        _endedSessionIds.Add(pair.Key);
                }
                for (int i = 0; i < _endedSessionIds.Count; i++)
                    _remoteSessions.Remove(_endedSessionIds[i]);
            }

            TickRemoteMainframeSessions();
        }

        /// <summary>The local operator's steering direction, sent when the send gate allows.</summary>
        internal static void TickLocalJoystickSend(OperatorAnimSession localSession)
        {
            if (_message == null || localSession == null || !localSession.IsActive)
                return;
            if (!localSession.CameraControlActive)
                return;
            if (!_joystickSendGate.TryTake(Time.unscaledTime, localSession.JoystickCommand, out sbyte x, out sbyte y))
                return;

            Send(new CCTVOperatorAnimMessage
            {
                Kind = KindJoystick,
                PlayerId = GetPlayerId(localSession.Player),
                JoyX = x,
                JoyY = y,
            });
        }

        internal static void SendEnter(PlayerControllerB player, int activeSlot)
        {
            _joystickSendGate.Reset();
            _localJoystickDiagnosticLogged = false;
            _nextLocalJoystickDiagnosticAt = 0f;
            Send(new CCTVOperatorAnimMessage { Kind = KindEnter, PlayerId = GetPlayerId(player), Arg = (byte)Mathf.Clamp(activeSlot, 0, 255) });
            ReportOperatorNoiseToBundy(player);
        }

        internal static void SendExit(PlayerControllerB player)
        {
            Send(new CCTVOperatorAnimMessage { Kind = KindExit, PlayerId = GetPlayerId(player) });
        }

        internal static void SendCameraControl(PlayerControllerB player, bool controlling)
        {
            Send(new CCTVOperatorAnimMessage { Kind = KindCameraControl, PlayerId = GetPlayerId(player), Arg = controlling ? (byte)1 : (byte)0 });
        }

        internal static void SendButtonPress(PlayerControllerB player, int buttonId)
        {
            Send(new CCTVOperatorAnimMessage { Kind = KindButtonPress, PlayerId = GetPlayerId(player), Arg = (byte)Mathf.Clamp(buttonId, 0, 255) });
        }

        internal static void SendSelectCamera(PlayerControllerB player, int slot)
        {
            Send(new CCTVOperatorAnimMessage { Kind = KindSelectCamera, PlayerId = GetPlayerId(player), Arg = (byte)Mathf.Clamp(slot, 0, 255) });
        }

        internal static void SendRadarLook(PlayerControllerB player, bool looking)
        {
            Send(new CCTVOperatorAnimMessage { Kind = KindRadarLook, PlayerId = GetPlayerId(player), Arg = looking ? (byte)1 : (byte)0 });
        }

        internal static void SendMainframeEnter(PlayerControllerB player, short yaw, ulong mainframeNetId = 0UL)
        {
            _nextMainframeTypingSendAt = 0f;
            Send(new CCTVOperatorAnimMessage
            {
                Kind = KindMainframeEnter,
                PlayerId = GetPlayerId(player),
                Yaw = yaw,
                TargetNetworkId = mainframeNetId,
            });
            ReportOperatorNoiseToBundy(player);
        }

        internal static void NotifyLocalMainframeKeystroke(PlayerControllerB player, ulong mainframeNetId = 0UL)
        {
            if (_message == null || player == null || Time.unscaledTime < _nextMainframeTypingSendAt)
                return;

            _nextMainframeTypingSendAt = Time.unscaledTime + MainframeTypingSendInterval;
            Send(new CCTVOperatorAnimMessage
            {
                Kind = KindMainframeTyping,
                PlayerId = GetPlayerId(player),
                TargetNetworkId = mainframeNetId,
            });
        }

        /// <summary>
        /// Bundy noise bus. Sitting down at the surveillance cluster is an audible,
        /// position-fixed event -- chair, buttons, mainframe chatter -- and this class is the one
        /// place that sees every operator: the local player via the Send* pair above, remote
        /// players via the Apply* pair below (the host receives those like any client). The bus
        /// discards the report on every client that does not own the Bundy AI, and its rate gate
        /// absorbs a monitor enter and a mainframe enter landing together.
        /// </summary>
        private static void ReportOperatorNoiseToBundy(PlayerControllerB player)
        {
            if (player == null)
                return;

            Y4NGZCompany.Core.Compat.BundyWorldNoiseBridge.Report(
                player.transform.position, Y4NGZCompany.Core.Compat.BundyWorldNoiseBridge.CctvStationUse, player);
        }

        internal static void SendMainframeExit(PlayerControllerB player, ulong mainframeNetId = 0UL)
        {
            Send(new CCTVOperatorAnimMessage
            {
                Kind = KindMainframeExit,
                PlayerId = GetPlayerId(player),
                TargetNetworkId = mainframeNetId,
            });
        }

        private static void Send(CCTVOperatorAnimMessage message)
        {
            if (message == null)
                return;
            if (message.PlayerId < 0)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Operator anim sync send skipped: invalid player id for {KindName(message.Kind)}.");
                return;
            }

            LogLocalSend(message, _message != null);
            if (_message == null)
                return;

            try
            {
                _message.SendServer(message);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Operator anim message stayed local: {ex.Message}");
            }
        }

        private static int GetPlayerId(PlayerControllerB player)
        {
            return player != null ? (int)player.playerClientId : -1;
        }

        private static PlayerControllerB ResolvePlayer(int playerId)
        {
            StartOfRound sor = StartOfRound.Instance;
            if (sor == null || sor.allPlayerScripts == null)
                return null;
            if (playerId < 0 || playerId >= sor.allPlayerScripts.Length)
                return null;
            return sor.allPlayerScripts[playerId];
        }

        private static void OnServerReceived(CCTVOperatorAnimMessage data, ulong sender)
        {
            if (data == null)
                return;

            PlayerControllerB[] players = StartOfRound.Instance != null ? StartOfRound.Instance.allPlayerScripts : null;
            bool requireAlive = data.Kind != KindExit && data.Kind != KindMainframeExit;
            if (!CctvFeedSyncAuthority.IsSenderMatchingPlayer(players, data.PlayerId, sender, requireAliveAndControlled: requireAlive))
                return;

            try
            {
                _message?.SendClients(data);
            }
            catch (Exception ex)
            {
                if (LogGate.Once("LethalCCTV.OperatorAnimSync.relay"))
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Operator anim sync could not relay a message to the other players; their view of the operator animation may stop updating this round.");
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Operator anim server broadcast failed: {ex.Message}");
            }
        }

        private static void OnClientReceived(CCTVOperatorAnimMessage data)
        {
            if (data == null) return;

            PlayerControllerB localPlayer = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (localPlayer != null && data.PlayerId == (int)localPlayer.playerClientId)
                return; // own loop-back

            StartOfRound sor = StartOfRound.Instance;
            if (sor == null || sor.allPlayerScripts == null) return;
            if (data.PlayerId < 0 || data.PlayerId >= sor.allPlayerScripts.Length) return;

            PlayerControllerB player = sor.allPlayerScripts[data.PlayerId];
            if (player == null) return;

            LogRemoteReceive(data);
            switch (data.Kind)
            {
                case KindEnter:
                    _cctvReconcileGate.NoteExplicitEnter(data.PlayerId);
                    ApplyRemoteEnter(data.PlayerId, player, data.Arg);
                    break;
                case KindExit:
                    _cctvReconcileGate.NoteRemoteExit(data.PlayerId, Time.unscaledTime);
                    if (_remoteSessions.TryGetValue(data.PlayerId, out OperatorAnimSession exiting))
                        exiting.BeginGracefulEnd("remote-exit");
                    _nextRemoteJoystickDiagnosticAt.Remove(data.PlayerId);
                    _remoteJoystickDiagnosticLogged.Remove(data.PlayerId);
                    break;
                case KindCameraControl:
                    GetRemoteSession(data.PlayerId)?.SetCameraControl(data.Arg != 0);
                    break;
                case KindButtonPress:
                    GetRemoteSession(data.PlayerId)?.PressButton(data.Arg, isStandUp: false);
                    break;
                case KindSelectCamera:
                    GetRemoteSession(data.PlayerId)?.SelectCamera(data.Arg);
                    break;
                case KindRadarLook:
                    GetRemoteSession(data.PlayerId)?.SetRadarLook(data.Arg != 0);
                    break;
                case KindJoystick:
                    GetRemoteSession(data.PlayerId)?.OnJoystickMoved(CctvJoystickSendGate.Decode(data.JoyX, data.JoyY));
                    break;
                case KindMainframeEnter:
                    _mainframeReconcileGate.NoteExplicitEnter(data.PlayerId);
                    ApplyRemoteMainframeEnter(data.PlayerId, player, data.TargetNetworkId);
                    break;
                case KindMainframeExit:
                    _mainframeReconcileGate.NoteRemoteExit(data.PlayerId, Time.unscaledTime);
                    ApplyRemoteMainframeExit(data.PlayerId, player, "remote-exit", immediate: false);
                    break;
                case KindMainframeTyping:
                    if (_remoteMainframeSessions.TryGetValue(data.PlayerId, out RemoteMainframeSession typingSession) &&
                        !typingSession.WindingDown)
                    {
                        typingSession.TypingPulseUntil = Time.unscaledTime + 0.42f;
                    }
                    break;
            }
        }

        private static void ApplyRemoteEnter(int playerId, PlayerControllerB player, int activeSlot)
        {
            if (player == null || player.isPlayerDead || !player.isPlayerControlled)
                return;

            if (CCTVOperatorStation.PlayerRootAnchor == null) CCTVOperatorStation.Ensure();
            if (CCTVOperatorStation.PlayerRootAnchor == null)
            {
                _cctvReconcileGate.NoteStartFailed(playerId, Time.unscaledTime);
                return;
            }

            if (_remoteSessions.TryGetValue(playerId, out OperatorAnimSession existing) && existing != null)
            {
                if (!StationReconcileGate.ShouldRestartOnExplicitEnter(
                        hasExistingSession: true,
                        existingIsActiveOrNotWindingDown: existing.IsActive))
                {
                    existing.SetActiveSlotQuiet(activeSlot);
                    return;
                }

                existing.EndImmediate("remote-reenter");
                _remoteSessions.Remove(playerId);
            }
            _nextRemoteJoystickDiagnosticAt.Remove(playerId);
            _remoteJoystickDiagnosticLogged.Remove(playerId);

            PrepareRemotePlayerForStationEnter(player);

            var session = new OperatorAnimSession(player, isLocal: false);
            if (!session.Begin())
            {
                RestoreRemotePlayerFlagsLocal(player);
                _cctvReconcileGate.NoteStartFailed(playerId, Time.unscaledTime);
                return;
            }

            _cctvReconcileGate.NoteStartSucceeded(playerId);
            session.SetActiveSlotQuiet(activeSlot);
            _remoteSessions[playerId] = session;
            SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] Remote operator anim session started for player #{playerId}.");
            ReportOperatorNoiseToBundy(player);
        }

        private static void ReconcileRemoteCctvSessions()
        {
            int localPlayerId = GetLocalPlayerId();
            bool shipLanded = CCTVMonitorFeedSync.IsShipLandedForCctv();
            bool hasOperator = CCTVMonitorFeedSync.HasOperator;
            int activeOperatorId = CCTVMonitorFeedSync.OperatorId;

            if (_remoteSessions.Count > 0)
            {
                _endedSessionIds.Clear();
                foreach (KeyValuePair<int, OperatorAnimSession> pair in _remoteSessions)
                {
                    int playerId = pair.Key;
                    OperatorAnimSession session = pair.Value;
                    PlayerControllerB player = session?.Player ?? ResolvePlayer(playerId);
                    if (session == null || player == null || player.isPlayerDead || !player.isPlayerControlled || !shipLanded)
                    {
                        session?.EndImmediate("remote-reconcile-invalid");
                        _endedSessionIds.Add(playerId);
                        continue;
                    }

                    if (session.IsActive && (!hasOperator || activeOperatorId != playerId))
                    {
                        session.BeginGracefulEnd("feed-sync-reconcile");
                    }
                }
                for (int i = 0; i < _endedSessionIds.Count; i++)
                    _remoteSessions.Remove(_endedSessionIds[i]);
            }

            int candidateId = (shipLanded && hasOperator) ? activeOperatorId : -1;
            bool hasSession = candidateId >= 0 && _remoteSessions.ContainsKey(candidateId);
            if (_cctvReconcileGate.ShouldReconcileStart(candidateId, localPlayerId, hasSession, Time.unscaledTime))
            {
                PlayerControllerB remoteOperator = ResolvePlayer(candidateId);
                if (remoteOperator != null && !remoteOperator.isPlayerDead && remoteOperator.isPlayerControlled)
                {
                    ApplyRemoteEnter(
                        candidateId,
                        remoteOperator,
                        Mathf.Max(0, CCTVMonitorFeedSync.RemoteActiveSlot));
                }
            }
        }

        private static void ApplyRemoteMainframeEnter(int playerId, PlayerControllerB player, ulong targetNetId)
        {
            if (player == null || player.isPlayerDead || !player.isPlayerControlled)
                return;

            MainframeSupport mainframe = ResolveMainframe(targetNetId);
            Transform anchor = ResolveMainframePlayerRootAnchor(mainframe);
            if (anchor == null)
            {
                _mainframeReconcileGate.NoteStartFailed(playerId, Time.unscaledTime);
                return;
            }

            if (_remoteMainframeSessions.TryGetValue(playerId, out RemoteMainframeSession existing) && existing != null)
            {
                bool activeOverlay = !existing.WindingDown && StationOverlayBridge.IsActive(existing.OverlayHandle);
                if (!StationReconcileGate.ShouldRestartOnExplicitEnter(
                        hasExistingSession: true,
                        existingIsActiveOrNotWindingDown: activeOverlay))
                {
                    if (targetNetId != 0UL)
                        existing.MainframeNetId = targetNetId;
                    return;
                }

                StopRemoteMainframeImmediate(existing, "remote-reenter", restoreFlags: false, requestStop: true);
                _remoteMainframeSessions.Remove(playerId);
            }

            float effectiveYaw = anchor.eulerAngles.y;
            short clampedYaw = (short)Mathf.RoundToInt(Mathf.Repeat(effectiveYaw, 360f));

            PrepareRemotePlayerForStationEnter(player);

            if (!StationOverlayBridge.TryStartMainframeStation(player, anchor, out object handle, out string reason))
            {
                RestoreRemotePlayerFlagsLocal(player);
                _mainframeReconcileGate.NoteStartFailed(playerId, Time.unscaledTime);
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][MainframeInteract] Remote mainframe StationOverlay start failed for player #{playerId}: {reason}.");
                return;
            }

            _mainframeReconcileGate.NoteStartSucceeded(playerId);
            var session = new RemoteMainframeSession
            {
                PlayerId = playerId,
                Player = player,
                MainframeNetId = mainframe != null ? mainframe.NetworkObjectId : targetNetId,
                OverlayHandle = handle,
                StartedAt = Time.unscaledTime,
            };
            _remoteMainframeSessions[playerId] = session;
            StationOverlayBridge.BindHands(handle, player, anchor, false, true,
                () => new StationPose(true, Time.unscaledTime - session.StartedAt,
                    session.WindingDown ? Time.unscaledTime - session.ExitStartedAt : 0f));
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][MainframeInteract] Remote mainframe StationOverlay started for player #{playerId} yaw={clampedYaw} anchor={(anchor != null ? anchor.name : "<none>")}.");
            ReportOperatorNoiseToBundy(player);
        }

        private static void ApplyRemoteMainframeExit(int playerId, PlayerControllerB player, string reason, bool immediate)
        {
            if (!_remoteMainframeSessions.TryGetValue(playerId, out RemoteMainframeSession session))
            {
                if (player != null)
                    RestoreRemoteMainframePlayerFlags(player, playerId);
                return;
            }

            if (!immediate && !session.WindingDown && session.OverlayHandle != null &&
                StationOverlayBridge.TryBeginExit(session.OverlayHandle, out _))
            {
                session.WindingDown = true;
                session.ExitStartedAt = Time.unscaledTime;
                return;
            }

            StopRemoteMainframeImmediate(session, reason, restoreFlags: true, requestStop: true);
            _remoteMainframeSessions.Remove(playerId);
        }

        private static void TickRemoteMainframeSessions()
        {
            int localPlayerId = GetLocalPlayerId();
            if (_remoteMainframeSessions.Count > 0)
            {
                _endedMainframeIds.Clear();
                foreach (KeyValuePair<int, RemoteMainframeSession> pair in _remoteMainframeSessions)
                {
                    int playerId = pair.Key;
                    RemoteMainframeSession session = pair.Value;
                    PlayerControllerB player = session?.Player ?? ResolvePlayer(playerId);
                    if (session == null || player == null || player.isPlayerDead || !player.isPlayerControlled)
                    {
                        if (session != null)
                            StopRemoteMainframeImmediate(session, "player-invalid", restoreFlags: true, requestStop: true);
                        _endedMainframeIds.Add(playerId);
                        continue;
                    }

                    if (session.WindingDown)
                    {
                        if (Time.unscaledTime - session.ExitStartedAt >= StationOverlayBridge.MainframeExitDurationSeconds ||
                            !StationOverlayBridge.IsActive(session.OverlayHandle))
                        {
                            StopRemoteMainframeImmediate(session, "graceful-exit-complete", restoreFlags: true,
                                requestStop: StationOverlayBridge.IsActive(session.OverlayHandle));
                            _endedMainframeIds.Add(playerId);
                        }
                        continue;
                    }

                    if (!StationOverlayBridge.IsActive(session.OverlayHandle))
                    {
                        StopRemoteMainframeImmediate(session, "overlay-ended", restoreFlags: true, requestStop: false);
                        _endedMainframeIds.Add(playerId);
                        continue;
                    }

                    MainframeSupport mainframe = ResolveMainframe(session.MainframeNetId);
                    if (mainframe != null && mainframe.IsSpawned &&
                        Time.unscaledTime - session.StartedAt > 0.75f &&
                        mainframe.OperatorPlayerId != playerId)
                    {
                        if (StationOverlayBridge.TryBeginExit(session.OverlayHandle, out _))
                        {
                            session.WindingDown = true;
                            session.ExitStartedAt = Time.unscaledTime;
                            continue;
                        }

                        StopRemoteMainframeImmediate(session, "occupancy-reconcile", restoreFlags: true, requestStop: true);
                        _endedMainframeIds.Add(playerId);
                        continue;
                    }

                    float idleBlend = StationOverlayBridge.BlendEntry(
                        session.OverlayHandle, Time.unscaledTime - session.StartedAt, keyboard: true);

                    float dt = Mathf.Max(Time.unscaledDeltaTime, 1f / 240f);
                    float typingTarget = (idleBlend > 0.5f && Time.unscaledTime < session.TypingPulseUntil) ? 1f : 0f;
                    float typingRate = typingTarget > session.TypingWeight ? 10f : 5f;
                    session.TypingWeight = Mathf.MoveTowards(session.TypingWeight, typingTarget, dt * typingRate);
                    StationOverlayBridge.TrySetLayerWeight(session.OverlayHandle, StationOverlayBridge.MainframeLayerTyping, session.TypingWeight);
                }

                for (int i = 0; i < _endedMainframeIds.Count; i++)
                    _remoteMainframeSessions.Remove(_endedMainframeIds[i]);
            }

            MainframeSupport activeMainframe = MainframeSupport.Active;
            int candidateOpId = -1;
            if (activeMainframe != null && activeMainframe.IsPhysicalMainframe && activeMainframe.IsSpawned &&
                activeMainframe.HasActiveOperator)
            {
                candidateOpId = activeMainframe.OperatorPlayerId;
            }

            bool hasMainframeSession = candidateOpId >= 0 && _remoteMainframeSessions.ContainsKey(candidateOpId);
            if (_mainframeReconcileGate.ShouldReconcileStart(candidateOpId, localPlayerId, hasMainframeSession, Time.unscaledTime) &&
                activeMainframe != null)
            {
                PlayerControllerB remoteOperator = ResolvePlayer(candidateOpId);
                if (remoteOperator != null && !remoteOperator.isPlayerDead && remoteOperator.isPlayerControlled)
                {
                    ApplyRemoteMainframeEnter(candidateOpId, remoteOperator, activeMainframe.NetworkObjectId);
                }
            }
        }

        private static void StopRemoteMainframeImmediate(
            RemoteMainframeSession session,
            string reason,
            bool restoreFlags,
            bool requestStop)
        {
            if (session == null)
                return;

            if (requestStop && session.OverlayHandle != null)
            {
                StationOverlayBridge.TryStop(
                    session.OverlayHandle,
                    string.Equals(reason, "sync-shutdown", StringComparison.Ordinal) ? "Shutdown" : "Interrupted");
            }
            session.OverlayHandle = null;
            session.WindingDown = false;

            if (restoreFlags)
            {
                PlayerControllerB player = session.Player ?? ResolvePlayer(session.PlayerId);
                if (player != null)
                    RestoreRemoteMainframePlayerFlags(player, session.PlayerId);
            }

            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][MainframeInteract] Remote mainframe StationOverlay exited for player #{session.PlayerId} reason='{reason ?? "unspecified"}'.");
        }

        private static void PrepareRemotePlayerForStationEnter(PlayerControllerB player)
        {
            if (player == null)
                return;

            try
            {
                // Never call Crouch(false) or UpdateSpecialAnimationValue on a non-owned player:
                // Crouch(false) broadcasts SyncCrouchingClientRpc without an ownership check, and
                // UpdateSpecialAnimationValue triggers NGO's "Only the owner can invoke a ServerRpc" error.
                player.isCrouching = false;
                if (player.playerBodyAnimator != null)
                    player.playerBodyAnimator.SetBool("crouching", false);
                player.inSpecialInteractAnimation = true;
                player.enteringSpecialAnimation = false;
                player.disableSyncInAnimation = true;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Remote station enter stance prep skipped: {ex.Message}");
            }
        }

        private static void RestoreRemotePlayerFlagsLocal(PlayerControllerB player)
        {
            if (player == null)
                return;

            try
            {
                player.inSpecialInteractAnimation = false;
                player.enteringSpecialAnimation = false;
                player.disableSyncInAnimation = false;
            }
            catch { }
        }

        private static void RestoreRemoteMainframePlayerFlags(PlayerControllerB player, int playerId)
        {
            try
            {
                player.inSpecialInteractAnimation = false;
                player.enteringSpecialAnimation = false;
                player.disableSyncInAnimation = false;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][MainframeInteract] Remote mainframe exit flag restore failed for player #{playerId}: {ex.Message}");
            }
        }

        private static int GetLocalPlayerId()
        {
            PlayerControllerB localPlayer = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            return localPlayer != null ? (int)localPlayer.playerClientId : -1;
        }

        private static MainframeSupport ResolveMainframe(ulong targetNetId)
        {
            if (targetNetId != 0UL)
            {
                NetworkManager nm = NetworkManager.Singleton;
                if (nm != null && nm.SpawnManager != null &&
                    nm.SpawnManager.SpawnedObjects.TryGetValue(targetNetId, out NetworkObject netObj) &&
                    netObj != null)
                {
                    MainframeSupport byId = netObj.GetComponent<MainframeSupport>();
                    if (byId != null && byId.IsPhysicalMainframe)
                        return byId;
                }
            }

            MainframeSupport active = MainframeSupport.Active;
            return active != null && active.IsPhysicalMainframe ? active : null;
        }

        private static Transform ResolveMainframePlayerRootAnchor(MainframeSupport mainframe)
        {
            return mainframe != null ? FindDeepChild(mainframe.transform, "MainframePlayerRootAnchor") : null;
        }

        private static Transform FindDeepChild(Transform parent, string targetName)
        {
            if (parent == null || string.IsNullOrEmpty(targetName))
                return null;
            for (int i = 0; i < parent.childCount; i++)
            {
                Transform child = parent.GetChild(i);
                if (child == null) continue;
                if (string.Equals(child.name, targetName, StringComparison.Ordinal))
                    return child;
                Transform nested = FindDeepChild(child, targetName);
                if (nested != null)
                    return nested;
            }
            return null;
        }

        internal static void ResolveVanillaTerminalAnimation(out string enterTrigger, out string stopTrigger)
        {
            enterTrigger = null;
            stopTrigger = MainframeDefaultStopTrigger;

            Terminal terminal = UnityEngine.Object.FindObjectOfType<Terminal>();
            InteractTrigger terminalTrigger = terminal != null ? terminal.GetComponent<InteractTrigger>() : null;
            if (terminalTrigger == null)
                return;

            if (!string.IsNullOrWhiteSpace(terminalTrigger.animationString))
                enterTrigger = terminalTrigger.animationString;
            if (!string.IsNullOrWhiteSpace(terminalTrigger.stopAnimationString))
                stopTrigger = terminalTrigger.stopAnimationString;
        }

        private static void TryTriggerPlayerAnimator(PlayerControllerB player, string trigger)
        {
            if (player == null || player.playerBodyAnimator == null || string.IsNullOrWhiteSpace(trigger))
                return;

            if (!AnimatorHasTrigger(player.playerBodyAnimator, trigger))
                return;
            player.playerBodyAnimator.ResetTrigger(trigger);
            player.playerBodyAnimator.SetTrigger(trigger);
        }

        private static bool AnimatorHasTrigger(Animator animator, string trigger)
        {
            if (animator == null || string.IsNullOrWhiteSpace(trigger))
                return false;

            AnimatorControllerParameter[] parameters = animator.parameters;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].type == AnimatorControllerParameterType.Trigger &&
                    string.Equals(parameters[i].name, trigger, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static OperatorAnimSession GetRemoteSession(int playerId)
        {
            return _remoteSessions.TryGetValue(playerId, out OperatorAnimSession session) && session.IsActive
                ? session
                : null;
        }

        private static void LogLocalSend(CCTVOperatorAnimMessage message, bool channelReady)
        {
            if (message.Kind == KindMainframeTyping)
                return;
            if (message.Kind == KindJoystick && !ShouldLogLocalJoystick(message))
                return;

            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] Operator anim sync SEND {FormatMessage(message)} channelReady={channelReady}.");
        }

        private static bool ShouldLogLocalJoystick(CCTVOperatorAnimMessage message)
        {
            if (message.Kind != KindJoystick)
                return true;

            if (!_localJoystickDiagnosticLogged || Time.unscaledTime >= _nextLocalJoystickDiagnosticAt)
            {
                _localJoystickDiagnosticLogged = true;
                _nextLocalJoystickDiagnosticAt = Time.unscaledTime + JoystickDiagnosticInterval;
                return true;
            }

            return false;
        }

        private static void LogRemoteReceive(CCTVOperatorAnimMessage message)
        {
            if (message.Kind == KindMainframeTyping)
                return;
            if (message.Kind == KindJoystick)
            {
                bool seen = _remoteJoystickDiagnosticLogged.Contains(message.PlayerId);
                float nextAt;
                _nextRemoteJoystickDiagnosticAt.TryGetValue(message.PlayerId, out nextAt);
                if (seen && Time.unscaledTime < nextAt)
                    return;

                _remoteJoystickDiagnosticLogged.Add(message.PlayerId);
                _nextRemoteJoystickDiagnosticAt[message.PlayerId] = Time.unscaledTime + JoystickDiagnosticInterval;
            }

            SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] Operator anim sync RECV {FormatMessage(message)}.");
        }

        private static string FormatMessage(CCTVOperatorAnimMessage message)
        {
            if (message == null)
                return "<null>";

            if (message.Kind == KindJoystick)
            {
                Vector2 joy = CctvJoystickSendGate.Decode(message.JoyX, message.JoyY);
                return $"{KindName(message.Kind)} player=#{message.PlayerId} joy=({joy.x:F2},{joy.y:F2})";
            }

            if (message.Kind == KindMainframeEnter)
                return $"{KindName(message.Kind)} player=#{message.PlayerId} yaw={message.Yaw}";

            return $"{KindName(message.Kind)} player=#{message.PlayerId} arg={message.Arg}";
        }

        private static string KindName(byte kind)
        {
            switch (kind)
            {
                case KindEnter: return "Enter";
                case KindExit: return "Exit";
                case KindCameraControl: return "CameraControl";
                case KindButtonPress: return "ButtonPress";
                case KindSelectCamera: return "SelectCamera";
                case KindRadarLook: return "RadarLook";
                case KindJoystick: return "Joystick";
                case KindMainframeEnter: return "MainframeEnter";
                case KindMainframeExit: return "MainframeExit";
                case KindMainframeTyping: return "MainframeTyping";
                default: return "Unknown(" + kind + ")";
            }
        }
    }

    /// <summary>
    /// Vanilla syncs animator parameters by index to other clients; while the
    /// operator is in a local CCTV or Mainframe station animation session,
    /// CCTVOperatorAnimSync owns the remote animation instead.
    /// </summary>
    [HarmonyPatch(typeof(PlayerControllerB), "UpdatePlayerAnimationsToOtherClients")]
    internal static class CCTVOperatorAnimSyncSuppressPatch
    {
        private static bool Prefix(PlayerControllerB __instance)
        {
            return !Y4NGZPlayerAnimationBridge.IsLocalSessionActive(__instance) &&
                   !MainframeInteractionSession.IsLocalSessionActiveFor(__instance);
        }
    }
}
