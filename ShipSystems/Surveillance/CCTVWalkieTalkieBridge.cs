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
    /// <summary>How a CCTV voice transmission reaches listeners: the vanilla walkie path, or the
    /// mainframe Intercom PA played out of the facility camera speakers.</summary>
    internal enum CctvVoiceRoute : byte
    {
        Walkie = 0,
        PublicAddress = 1,
    }

    public sealed class CCTVWalkieMessage
    {
        public int Id;
        public int PlayerId;
        public bool Speaking;
        internal CctvVoiceRoute Route;

        internal static void Write(FastBufferWriter writer, CCTVWalkieMessage message)
        {
            writer.WriteValueSafe(message.Id);
            writer.WriteValueSafe(message.PlayerId);
            writer.WriteValueSafe(message.Speaking);
            writer.WriteValueSafe((byte)message.Route);
        }

        internal static CCTVWalkieMessage Read(FastBufferReader reader)
        {
            var message = new CCTVWalkieMessage();
            reader.ReadValueSafe(out message.Id);
            reader.ReadValueSafe(out message.PlayerId);
            reader.ReadValueSafe(out message.Speaking);
            reader.ReadValueSafe(out byte route);
            message.Route = (CctvVoiceRoute)route;
            return message;
        }
    }

    internal static class CCTVWalkieTalkieBridge
    {
        // v2 appended the route byte; a v1 peer never registers this name, so its frames are dropped.
        private const string CHANNEL = "cctv_walkie_v2";
        // Vanilla plays the transmission clicks off the walkie's own AudioSource at unit volume,
        // which is already attenuated by distance. This is the 2D stand-in for an operator who is
        // not holding one, so it is trimmed to roughly what a held unit sounds like in-hand.
        private const float OperatorTransmissionVolume = 0.6f;

        private static CctvMessageChannel<CCTVWalkieMessage> _message;
        // Ids already applied here, for one NGO session only (see EnsureClientSession).
        private static readonly HashSet<int> _seenIds = new HashSet<int>();
        private static readonly HashSet<int> _activeVirtualSpeakers = new HashSet<int>();
        // The walkies an operator's voice was put on, until the last operator stops.
        private static readonly HashSet<WalkieTalkie> _operatorWalkies = new HashSet<WalkieTalkie>();
        // Per process and never reset, so this process's ids never repeat (see NextId).
        private static int _nextId;
        private static CustomMessagingManager _clientSession;
        private static PlayerControllerB _listeningPlayer;
        private static bool _priorHoldingWalkieTalkie;
        private static bool _localSpeaking;
        private static CctvVoiceRoute _localRoute;
        private static AudioClip[] _startTransmissionClips;
        private static AudioClip[] _stopTransmissionClips;

        // Server only: the live walkie transmissions (start frame and NGO sender, by player) and, apart
        // from them, the one PA owner, so a late joiner gets the same state and a sender who leaves
        // stops for everyone. Scoped to one session's CustomMessagingManager (NGO makes a new one per
        // host/join).
        private static readonly CctvVoiceServerTable<CCTVWalkieMessage> _server = new CctvVoiceServerTable<CCTVWalkieMessage>();
        private static readonly List<CCTVWalkieMessage> _replay = new List<CCTVWalkieMessage>();
        private static readonly List<int> _endedPlayers = new List<int>();
        private static NetworkManager _callbacksOn;
        private static CustomMessagingManager _serverSession;

        internal static bool IsTransmitting => _localSpeaking && _localRoute == CctvVoiceRoute.Walkie;
        internal static bool IsListening => _listeningPlayer != null;

        internal static void Initialize()
        {
            if (_message != null) return;
            _message = new CctvMessageChannel<CCTVWalkieMessage>(
                CHANNEL,
                CCTVWalkieMessage.Write,
                CCTVWalkieMessage.Read,
                onServerReceived: OnServerReceived,
                onClientReceived: OnClientReceived);
        }

        internal static void Shutdown()
        {
            ExitFocus();
            DetachServerCallbacks();
            _server.Clear();
            _serverSession = null;
            _message?.Shutdown();
            _message = null;
            _seenIds.Clear();
            _clientSession = null;
            _activeVirtualSpeakers.Clear();
            _operatorWalkies.Clear();
            // The cached arrays belong to a walkie prefab from the session being torn down.
            _startTransmissionClips = null;
            _stopTransmissionClips = null;
            CctvIntercomPa.Shutdown();
        }

        internal static void EnterFocus(PlayerControllerB player)
        {
            if (player == null) return;
            Initialize();

            if (_listeningPlayer != player)
            {
                ExitFocus();
                _listeningPlayer = player;
                _priorHoldingWalkieTalkie = player.holdingWalkieTalkie;
            }

            player.holdingWalkieTalkie = true;
            UpdateVoiceEffects();
        }

        internal static void ExitFocus()
        {
            SetLocalSpeaking(false);

            if (_listeningPlayer != null)
            {
                _listeningPlayer.holdingWalkieTalkie = _priorHoldingWalkieTalkie;
                _listeningPlayer = null;
            }
            _priorHoldingWalkieTalkie = false;
            UpdateVoiceEffects();
        }

        /// <summary>Ends the local PA transmission, if any; a walkie transmission is left alone.</summary>
        internal static void StopLocalPublicAddress()
        {
            if (_localSpeaking && _localRoute == CctvVoiceRoute.PublicAddress)
                SetLocalSpeaking(false);
        }

        internal static void SetLocalSpeaking(bool speaking, CctvVoiceRoute route = CctvVoiceRoute.Walkie)
        {
            // The host's walkie switch never gates the PA.
            if (speaking && route == CctvVoiceRoute.Walkie &&
                SurveillanceBootstrap.Config != null && !SurveillanceBootstrap.Config.AllowWalkieTalkie.Value)
                return;

            PlayerControllerB player = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (player == null)
            {
                _localSpeaking = false;
                return;
            }

            if (!speaking && !_localSpeaking)
            {
                return;
            }
            if (speaking && _localSpeaking)
            {
                if (route == _localRoute && (route == CctvVoiceRoute.PublicAddress || player.speakingToWalkieTalkie))
                {
                    return;
                }
                // Keying one route ends the other first.
                if (route != _localRoute)
                {
                    SetLocalSpeaking(false);
                }
            }
            // A release ends whichever route is live; station and focus-exit callers pass the default.
            if (!speaking)
            {
                route = _localRoute;
            }

            if (speaking && route == CctvVoiceRoute.Walkie && _listeningPlayer == null)
            {
                EnterFocus(player);
            }

            _localSpeaking = speaking;
            _localRoute = route;
            var data = new CCTVWalkieMessage
            {
                Id = NextId(),
                PlayerId = (int)player.playerClientId,
                Speaking = speaking,
                Route = route,
            };

            // The PA has one owner, settled by the server: its sender applies only the server's
            // relay (the host's arrives inside SendServer), so crossed starts settle alike everywhere.
            if (route == CctvVoiceRoute.Walkie && ApplySpeaking(data, localSender: true))
                PlayLocalOperatorTransmissionSfx(speaking);

            if (_message == null)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] CCTV {route} {(speaking ? "start" : "stop")} stayed local: the voice channel is shut down.");
                return;
            }
            try
            {
                _message.SendServer(data);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] CCTV {route} {(speaking ? "start" : "stop")} stayed local: {ex.Message}");
            }
        }

        // The sender's NGO client id over a per-process counter: no two frames this process sends
        // share an id, so a stop never carries its start's id, and another sender's ids differ in
        // the high bits. NGO never reuses a client id within a session, unlike a player slot a
        // rejoiner may take over. A late-join replay resends the original frame, id included.
        private static int NextId()
        {
            NetworkManager network = NetworkManager.Singleton;
            int client = network != null ? (int)(network.LocalClientId & 0x7FF) : 0;
            _nextId = (_nextId + 1) & 0xFFFFF;
            return (client << 20) | _nextId;
        }

        private static void OnServerReceived(CCTVWalkieMessage data, ulong sender)
        {
            if (data == null) return;
            // A tampered route byte must not pass the walkie switch or be tracked as a walkie.
            if (!IsDefinedRoute(data.Route))
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] CCTV voice frame dropped: client {sender} sent undefined route {(byte)data.Route}.");
                return;
            }
            if (data.Speaking && data.Route == CctvVoiceRoute.Walkie &&
                SurveillanceBootstrap.Config != null && !SurveillanceBootstrap.Config.AllowWalkieTalkie.Value)
                return;

            if (!SenderOwnsPlayer(sender, data.PlayerId))
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] CCTV {data.Route} frame dropped: client {sender} spoke for player {data.PlayerId}.");
                return;
            }

            if (!TrackServerTransmission(data, sender))
            {
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] PA {(data.Speaking ? "start" : "stop")} from player {data.PlayerId} not relayed: " +
                    $"PA owner is {_server.PublicAddress.OwnerPlayerId}.");
                return;
            }
            try
            {
                _message?.SendClients(data);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] CCTV {data.Route} relay to clients failed: {ex.Message}");
            }
        }

        // A sender speaks only for its own player. One the vanilla client map does not hold yet keeps
        // the old unchecked relay.
        private static bool SenderOwnsPlayer(ulong sender, int playerId)
        {
            StartOfRound sor = StartOfRound.Instance;
            if (sor == null || sor.ClientPlayerList == null) return true;
            return !sor.ClientPlayerList.TryGetValue(sender, out int index) || index == playerId;
        }

        private static bool IsDefinedRoute(CctvVoiceRoute route)
        {
            return route == CctvVoiceRoute.Walkie || route == CctvVoiceRoute.PublicAddress;
        }

        /// <summary>False when the frame must not be relayed: a PA start while another player owns
        /// the PA, or a PA stop from anyone but the owner.</summary>
        private static bool TrackServerTransmission(CCTVWalkieMessage data, ulong sender)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsServer) return true;
            EnsureServerSession(network);

            if (data.Route == CctvVoiceRoute.PublicAddress)
                return _server.PublicAddress.Accept(data.PlayerId, data.Speaking, data, sender);
            _server.TrackWalkie(data.PlayerId, data.Speaking, data, sender);
            return true;
        }

        /// <summary>Server round reset: whoever owns the PA loses it, and everyone is told.</summary>
        internal static void ResetServerPublicAddress()
        {
            if (!IsCurrentServerSession(NetworkManager.Singleton)) return;
            if (_server.PublicAddress.Release(out int playerId))
                BroadcastStop(playerId, CctvVoiceRoute.PublicAddress, "round reset");
        }

        private static void EnsureServerSession(NetworkManager network)
        {
            if (!ReferenceEquals(network, _callbacksOn))
            {
                DetachServerCallbacks();
                network.OnClientConnectedCallback += OnClientConnected;
                network.OnClientDisconnectCallback += OnClientDisconnected;
                _callbacksOn = network;
            }
            if (!ReferenceEquals(network.CustomMessagingManager, _serverSession))
            {
                _server.Clear();
                _serverSession = network.CustomMessagingManager;
            }
        }

        private static void DetachServerCallbacks()
        {
            NetworkManager previous = _callbacksOn;
            _callbacksOn = null;
            if (ReferenceEquals(previous, null) || previous == null) return;
            try
            {
                previous.OnClientConnectedCallback -= OnClientConnected;
                previous.OnClientDisconnectCallback -= OnClientDisconnected;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] CCTV walkie callback detach skipped: {ex.Message}");
            }
        }

        private static bool IsCurrentServerSession(NetworkManager network)
        {
            return network != null && network.IsServer && ReferenceEquals(network.CustomMessagingManager, _serverSession);
        }

        // Late join: NGO raises this on the server after the joiner's scene sync. The joiner's
        // handler is already bound (the channel pump registers from its first frame), so one
        // targeted copy of each live walkie start and of the PA owner's start is enough; each
        // carries its original id.
        private static void OnClientConnected(ulong clientId)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (_server.IsEmpty || _message == null || !IsCurrentServerSession(network)) return;
            if (clientId == network.LocalClientId) return;

            _replay.Clear();
            _server.CollectReplay(_replay);
            for (int i = 0; i < _replay.Count; i++)
            {
                try
                {
                    _message.SendClient(clientId, _replay[i]);
                }
                catch (Exception ex)
                {
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] CCTV voice late-join replay to client {clientId} failed: {ex.Message}");
                }
            }
            _replay.Clear();
        }

        // A sender who leaves mid-transmission never sends its release: end it for everyone.
        private static void OnClientDisconnected(ulong clientId)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (_server.IsEmpty || !IsCurrentServerSession(network)) return;

            _endedPlayers.Clear();
            bool paEnded = _server.ReleaseSender(clientId, _endedPlayers, out int paPlayer);
            for (int i = 0; i < _endedPlayers.Count; i++)
                BroadcastStop(_endedPlayers[i], CctvVoiceRoute.Walkie, "leave");
            _endedPlayers.Clear();
            if (paEnded)
                BroadcastStop(paPlayer, CctvVoiceRoute.PublicAddress, "leave");
        }

        private static void BroadcastStop(int playerId, CctvVoiceRoute route, string reason)
        {
            var stop = new CCTVWalkieMessage
            {
                Id = NextId(),
                PlayerId = playerId,
                Speaking = false,
                Route = route,
            };
            try
            {
                _message?.SendClients(stop);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] CCTV {route} {reason} stop for player {playerId} failed: {ex.Message}");
            }
        }

        private static void OnClientReceived(CCTVWalkieMessage data)
        {
            // The server never relays an undefined route; ignore one all the same.
            if (data == null || !IsDefinedRoute(data.Route)) return;
            bool applied = ApplySpeaking(data, localSender: false);
            if (data.Route != CctvVoiceRoute.PublicAddress) return;
            // The PA talker's chirp waits for the server's verdict, like the rest of his PA state.
            CctvPaChirp chirp = CctvPaOwnership.TalkerChirp(applied, IsLocalPlayer(data.PlayerId), data.Speaking);
            if (chirp != CctvPaChirp.None)
                PlayLocalOperatorTransmissionSfx(chirp == CctvPaChirp.Start);
        }

        private static bool IsLocalPlayer(int playerId)
        {
            GameNetworkManager manager = GameNetworkManager.Instance;
            PlayerControllerB local = manager != null ? manager.localPlayerController : null;
            return local != null && (int)local.playerClientId == playerId;
        }

        /// <summary>Returns whether the change was actually applied; a duplicate id or an
        /// unresolvable player means nothing happened and callers must not react as if it had.</summary>
        private static bool ApplySpeaking(CCTVWalkieMessage data, bool localSender)
        {
            if (data == null) return false;
            EnsureClientSession();
            if (_seenIds.Contains(data.Id)) return false;

            StartOfRound sor = StartOfRound.Instance;
            if (sor == null || sor.allPlayerScripts == null) return false;
            if (data.PlayerId < 0 || data.PlayerId >= sor.allPlayerScripts.Length) return false;

            PlayerControllerB player = sor.allPlayerScripts[data.PlayerId];
            if (player == null) return false;
            // Seen only once it can apply: a frame dropped during scene sync must not shadow the
            // late-join replay that resends it with the same id.
            _seenIds.Add(data.Id);

            if (data.Route == CctvVoiceRoute.PublicAddress)
            {
                // The PA plays from the camera speakers: no walkie flags, virtual speakers or clicks
                // for listeners. Only a server relay gets here (the sender never applies its own).
                return CctvIntercomPa.SetOperator(data.PlayerId, data.Speaking);
            }

            player.speakingToWalkieTalkie = data.Speaking;
            if (localSender)
            {
                player.activatingItem = data.Speaking;
                if (player.playerBodyAnimator != null)
                {
                    player.playerBodyAnimator.SetBool("walkieTalkie", data.Speaking);
                }
            }

            if (data.Speaking)
            {
                _activeVirtualSpeakers.Add(data.PlayerId);
            }
            else
            {
                _activeVirtualSpeakers.Remove(data.PlayerId);
            }
            SetVirtualSpeakerState(_activeVirtualSpeakers.Count > 0);
            PlayTransmissionSfx(data.PlayerId, data.Speaking);
            UpdateVoiceEffects();
            return true;
        }

        // NGO makes a new CustomMessagingManager per host/join: ids seen in a session this client
        // left must not drop the replay of a transmission still live when it rejoins. The host's
        // own walkie apply and its relayed echo share one session, so the echo still drops.
        private static void EnsureClientSession()
        {
            NetworkManager network = NetworkManager.Singleton;
            CustomMessagingManager session = network != null ? network.CustomMessagingManager : null;
            if (ReferenceEquals(session, _clientSession)) return;
            _seenIds.Clear();
            // Whoever was talking in the session this player left never stops for them.
            _activeVirtualSpeakers.Clear();
            _operatorWalkies.Clear();
            _clientSession = session;
        }

        private static void SetVirtualSpeakerState(bool speaking)
        {
            if (WalkieTalkie.allWalkieTalkies == null) return;
            if (!speaking)
            {
                // What each holder does now, not what he did when the operator began: he may have let go of the
                // button, dropped the walkie or died since, and no later message would correct the flag.
                foreach (WalkieTalkie walkie in _operatorWalkies)
                {
                    if (walkie != null)
                    {
                        walkie.clientIsHoldingAndSpeakingIntoThis = IsHolderTalkingInto(walkie);
                    }
                }
                _operatorWalkies.Clear();
                return;
            }

            for (int i = 0; i < WalkieTalkie.allWalkieTalkies.Count; i++)
            {
                WalkieTalkie walkie = WalkieTalkie.allWalkieTalkies[i];
                if (walkie == null) continue;
                if (!walkie.isBeingUsed) continue;
                _operatorWalkies.Add(walkie);
                walkie.clientIsHoldingAndSpeakingIntoThis = speaking;
            }
        }

        // Only the walkie in his hand sends: a second one in a pocket stays quiet.
        private static bool IsHolderTalkingInto(WalkieTalkie walkie)
        {
            PlayerControllerB holder = walkie.playerHeldBy;
            return walkie.isBeingUsed && !walkie.isPocketed
                && holder != null && !holder.isPlayerDead && holder.speakingToWalkieTalkie;
        }

        private static void PlayTransmissionSfx(int playerId, bool speaking)
        {
            StartOfRound sor = StartOfRound.Instance;
            if (sor == null || WalkieTalkie.allWalkieTalkies == null) return;

            PlayerControllerB speakingPlayer = playerId >= 0 && playerId < sor.allPlayerScripts.Length
                ? sor.allPlayerScripts[playerId]
                : null;

            for (int i = 0; i < WalkieTalkie.allWalkieTalkies.Count; i++)
            {
                WalkieTalkie walkie = WalkieTalkie.allWalkieTalkies[i];
                if (walkie == null || !walkie.isBeingUsed || walkie.thisAudio == null) continue;
                if (speakingPlayer != null && walkie.playerHeldBy == speakingPlayer) continue;
                if (IsPocketedHeldWalkie(walkie)) continue;

                AudioClip[] clips = speaking ? walkie.startTransmissionSFX : walkie.stopTransmissionSFX;
                if (clips == null || clips.Length == 0) continue;
                RoundManager.PlayRandomClip(walkie.thisAudio, clips);
            }
        }

        /// <summary>
        /// #578 — the transmitting end used to key up in silence. PlayTransmissionSfx deliberately
        /// skips the speaking player's own walkie, so nothing sounded the click for the operator.
        /// This plays the vanilla start/stop clips locally in 2D.
        ///
        /// It runs unconditionally, holding a walkie included, and that cannot double up: vanilla's
        /// click rides the clientIsHoldingAndSpeakingIntoThis setter, which SetVirtualSpeakerState
        /// writes to directly rather than through, and SetLocalSpeaking is only ever reached from
        /// bridge paths (station focus and the mainframe intercom) — never from vanilla ItemActivate.
        /// </summary>
        private static void PlayLocalOperatorTransmissionSfx(bool speaking)
        {
            AudioSource ui = HUDManager.Instance != null ? HUDManager.Instance.UIAudio : null;
            if (ui == null) return;

            AudioClip[] clips = ResolveTransmissionClips(speaking);
            if (clips == null || clips.Length == 0) return;

            ui.PlayOneShot(clips[UnityEngine.Random.Range(0, clips.Length)], OperatorTransmissionVolume);
        }

        /// <summary>Sources the clip arrays from any loaded walkie, falling back to the item prefab
        /// in StartOfRound's item list for a round where nobody has one spawned. The arrays are the
        /// same shared assets on every walkie, so they are cached once resolved — but a failed
        /// resolve is never cached, so a round that loads the item later still gets its clicks.</summary>
        private static AudioClip[] ResolveTransmissionClips(bool speaking)
        {
            if (_startTransmissionClips != null && _stopTransmissionClips != null)
                return speaking ? _startTransmissionClips : _stopTransmissionClips;

            if (WalkieTalkie.allWalkieTalkies != null)
            {
                for (int i = 0; i < WalkieTalkie.allWalkieTalkies.Count; i++)
                {
                    if (TryCacheTransmissionClips(WalkieTalkie.allWalkieTalkies[i]))
                        return speaking ? _startTransmissionClips : _stopTransmissionClips;
                }
            }

            StartOfRound sor = StartOfRound.Instance;
            List<Item> items = sor != null && sor.allItemsList != null
                ? sor.allItemsList.itemsList
                : null;
            if (items == null) return null;

            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (item == null || item.spawnPrefab == null) continue;
                if (TryCacheTransmissionClips(item.spawnPrefab.GetComponent<WalkieTalkie>()))
                    return speaking ? _startTransmissionClips : _stopTransmissionClips;
            }
            return null;
        }

        private static bool TryCacheTransmissionClips(WalkieTalkie walkie)
        {
            if (walkie == null) return false;
            AudioClip[] start = walkie.startTransmissionSFX;
            AudioClip[] stop = walkie.stopTransmissionSFX;
            if (start == null || start.Length == 0 || stop == null || stop.Length == 0) return false;

            _startTransmissionClips = start;
            _stopTransmissionClips = stop;
            return true;
        }

        private static bool IsPocketedHeldWalkie(WalkieTalkie walkie)
        {
            if (walkie == null || walkie.playerHeldBy == null) return false;
            GrabbableObject held = walkie.playerHeldBy.currentlyHeldObjectServer;
            if (held == null) return false;
            if (held.GetComponent<WalkieTalkie>() == null) return false;
            return walkie.isPocketed;
        }

        private static void UpdateVoiceEffects()
        {
            if (StartOfRound.Instance == null) return;
            try
            {
                StartOfRound.Instance.UpdatePlayerVoiceEffects();
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] CCTV walkie voice update skipped: {ex.Message}");
            }
        }
    }
}
