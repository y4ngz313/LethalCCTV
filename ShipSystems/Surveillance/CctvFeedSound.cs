using System;
using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.Audio;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Feed sound: while someone operates the CCTV station, every client whose listener is near it
    /// hears what the viewed camera (or bodycam wearer's head) hears, from one speaker on the ship's
    /// monitor wall. Each client decides on its own from state it already has (the operator and
    /// the viewed feed); nothing is sent.
    ///
    /// <para>Sources near the camera ear and outside the ship are picked at
    /// <see cref="CctvFeedSoundPolicy.SelectionSeconds"/>: the nearest other players' voices,
    /// tapped from Dissonance's playback (<see cref="CctvFeedVoiceTapPatch"/>) and replayed on one
    /// speaker child each, and the nearest 3D enemy sources, whose one-shots
    /// (<see cref="CctvFeedOneShotPatch"/>) and playing clips are mirrored on the speaker. Each
    /// source plays at what a player standing at the camera would hear of it.</para>
    ///
    /// <para>Main thread. The voice tap reads <see cref="CctvFeedVoiceTapPatch.Published"/> on the
    /// audio thread.</para>
    /// </summary>
    internal static class CctvFeedSound
    {
        private const string RootName = "LethalCCTV_FeedSpeaker";
        private const string EffectsName = "LethalCCTV_FeedEffects";

        private sealed class TrackedSource
        {
            internal AudioSource Source;
            internal AnimationCurve Curve;
            internal float Gain;
            internal bool Occluded;
            internal float NextOcclusionAt;
            internal int Stamp;
            internal int LastTimeSamples;
            internal float PlayheadMovedAt;
            internal int Mirror = -1;
            internal AudioClip MirrorClip;
        }

        private sealed class EnemyEntry
        {
            internal AudioSource[] Sources;
            internal int Stamp;
        }

        private sealed class VoiceSlot
        {
            internal CctvFeedVoiceOutput Output;
            internal PlayerControllerB Player;
            internal AudioSource Voice;
            // The settings object forced 2D, kept so a release resets this exact object even after
            // vanilla handed the player a new one or the player left.
            internal PlayerVoiceIngameSettings Settings;
            internal object Playback;
            internal CctvFeedVoiceTap Tap;
            internal AnimationCurve Curve;
            internal bool Occluded;
            internal float NextOcclusionAt;
        }

        private struct ReleasingTap
        {
            internal CctvFeedVoiceTap Tap;
            internal float ReleasedAt;
        }

        // The station speaker.
        private static Transform _wall;
        private static GameObject _root;
        private static AudioSource[] _oneShots;
        private static int _nextOneShot;
        private static AudioSource[] _loopMirrors;
        private static bool[] _loopMirrorBusy;

        private static bool _running;
        private static bool _oneShotArmed;
        private static float _feedVolume = CctvFeedSoundPolicy.DefaultVolume;
        private static float _nextVolumeReadAt;
        private static float _nextSelectionAt;
        private static float _nextReconLogAt;
        private static CCTVCamera _earCamera;
        private static PlayerControllerB _earPlayer;
        private static Vector3 _ear;
        private static int _stamp;
        private static bool _shipBoundsValid;
        private static Bounds _shipBounds;
        // 0 not checked yet, 1 installed, 2 unavailable. Patches apply at plugin load.
        private static int _voiceTapState;
        private static bool _forcedVoiceLogged;

        private static readonly Dictionary<EnemyAI, EnemyEntry> EnemyEntries = new Dictionary<EnemyAI, EnemyEntry>();
        private static readonly List<EnemyAI> GoneEnemies = new List<EnemyAI>();
        private static readonly List<AudioSource> ScanSources = new List<AudioSource>();
        private static readonly float[] EnemyCandidateDistances = new float[CctvFeedSoundPolicy.MaxEnemySources];
        private static readonly int[] EnemyCandidateIds = new int[CctvFeedSoundPolicy.MaxEnemySources];
        private static readonly Dictionary<AudioSource, TrackedSource> TrackedBySource = new Dictionary<AudioSource, TrackedSource>();
        private static readonly List<TrackedSource> Tracked = new List<TrackedSource>();
        private static readonly Stack<TrackedSource> TrackedPool = new Stack<TrackedSource>();

        private static readonly VoiceSlot[] Voices = CreateVoiceSlots();
        private static readonly float[] VoiceCandidateDistances = new float[CctvFeedSoundPolicy.MaxVoices];
        private static readonly int[] VoiceCandidateIds = new int[CctvFeedSoundPolicy.MaxVoices];
        private static readonly List<ReleasingTap> Releasing = new List<ReleasingTap>();

        private static int _oneShotsMirrored;

        internal static bool OneShotArmed => _oneShotArmed;

        /// <summary>Once per frame from the purchased LateUpdate pass, on every client.</summary>
        internal static void Tick()
        {
            TickMuteHolds();

            float now = Time.unscaledTime;
            if (now >= _nextVolumeReadAt)
            {
                _nextVolumeReadAt = now + CctvFeedSoundPolicy.VolumeRefreshSeconds;
                _feedVolume = SurveillanceBootstrap.Config?.FeedAudioVolume?.Value ?? CctvFeedSoundPolicy.DefaultVolume;
            }

            StartOfRound round = StartOfRound.Instance;
            bool cctv = CCTVVanillaMonitorDisplay.IsCctvModeActive;
            bool focused = MonitorFocus.IsFocused;
            bool remote = CCTVMonitorFeedSync.HasOperator;
            bool speaker = false;
            bool hasEar = false;
            bool selectionDue = false;
            float listenerDistance = float.PositiveInfinity;
            AudioListener listener = null;
            if (cctv && (focused || remote) && _feedVolume > 0f && round != null)
            {
                speaker = EnsureSpeaker(round);
                listener = round.audioListener;
                if (speaker && listener != null)
                    listenerDistance = Vector3.Distance(listener.transform.position, _root.transform.position);
                if (CctvFeedSoundPolicy.ListenerInReach(listenerDistance, _running))
                {
                    if (now >= _nextSelectionAt)
                    {
                        _nextSelectionAt = now + CctvFeedSoundPolicy.SelectionSeconds;
                        selectionDue = true;
                        ResolveEarTarget();
                    }
                    hasEar = TryReadEar(out _ear);
                }
            }

            CctvFeedSoundBlock block = CctvFeedSoundPolicy.Evaluate(cctv, focused, remote, speaker, listenerDistance, _feedVolume, hasEar, _running);
            if (block != CctvFeedSoundBlock.None)
            {
                Stop(ReasonName(block));
                return;
            }
            if (!_running)
            {
                Start(listener);
                selectionDue = true;
            }
            if (selectionDue)
                Select(round, listener);
            UpdateGains(now);
            UpdateLoopMirrors(now);
            ReconLog(now, listener);
        }

        /// <summary>A tracked enemy source played a one-shot: replay it on the station speaker at
        /// the source's live gain times the shot's own scale.</summary>
        internal static void OnPlayOneShot(AudioSource source, AudioClip clip, float volumeScale)
        {
            if (clip == null || !TrackedBySource.TryGetValue(source, out TrackedSource tracked) || _oneShots == null)
                return;
            float gain = tracked.Gain * volumeScale;
            if (!(gain > 0f))
                return;
            AudioSource shot = TakeOneShotSource();
            if (shot == null)
                return;
            shot.pitch = source.pitch;
            shot.outputAudioMixerGroup = source.outputAudioMixerGroup;
            shot.PlayOneShot(clip, gain);
            _oneShotsMirrored++;
        }

        // The first idle one-shot source, else the next in turn: re-pitching a busy source would
        // change every shot still playing on it.
        private static AudioSource TakeOneShotSource()
        {
            for (int i = 0; i < _oneShots.Length; i++)
            {
                AudioSource idle = _oneShots[i];
                if (idle != null && !idle.isPlaying)
                    return idle;
            }
            AudioSource shot = _oneShots[_nextOneShot];
            _nextOneShot = (_nextOneShot + 1) % _oneShots.Length;
            return shot;
        }

        /// <summary>Vanilla just re-derived every remote voice. A captured voice it made 2D itself
        /// (walkie) is now heard directly here: it is let go at once, with nothing to restore. A
        /// captured voice whose objects vanilla just swapped is let go; its old objects are reset
        /// unless another player now owns them. Every other captured voice goes back to forced 2D.</summary>
        internal static void OnVoiceEffectsUpdated()
        {
            if (!_running)
                return;
            bool released = false;
            for (int i = 0; i < Voices.Length; i++)
            {
                VoiceSlot slot = Voices[i];
                if (slot.Player == null)
                    continue;
                if (Swapped(slot))
                {
                    released |= ReleaseVoice(slot, CctvFeedSoundPolicy.RestoreMuteBlocks);
                    continue;
                }
                // Vanilla skipped this player (no voice state yet), so nothing restored the forced
                // 2D: put it back here before letting the voice go.
                if (slot.Player.voicePlayerState == null)
                {
                    if (slot.Settings != null)
                        slot.Settings.set2D = false;
                    if (slot.Voice != null)
                        slot.Voice.spatialBlend = 1f;
                    released |= ReleaseVoice(slot, CctvFeedSoundPolicy.RestoreMuteBlocks);
                    continue;
                }
                if (slot.Settings != null && slot.Settings.set2D)
                {
                    released |= ReleaseVoice(slot, 0);
                    continue;
                }
                ApplyForce(slot);
            }
            if (released)
                PublishTaps();
        }

        /// <summary>Round boundary and lobby leave: stop everything, restore forced voices and drop
        /// the per-round caches.</summary>
        internal static void ResetRound()
        {
            Stop("round-reset");
            ClearCaches();
        }

        /// <summary>Plugin shutdown and the unpurchased-terminal teardown: also destroys the speaker.
        /// Released taps stay published and stop muting by themselves after their blocks.</summary>
        internal static void Shutdown()
        {
            Stop("shutdown");
            ClearCaches();
            for (int i = 0; i < Voices.Length; i++)
                Voices[i].Output = null;
            if (_root != null)
                UnityEngine.Object.Destroy(_root);
            _root = null;
            _oneShots = null;
            _loopMirrors = null;
            _loopMirrorBusy = null;
            _wall = null;
        }

        /// <summary>The station speaker's band filters, after every source and custom filter on
        /// <paramref name="speakerObject"/>.</summary>
        internal static void AddSpeakerFilters(GameObject speakerObject)
        {
            AudioHighPassFilter highPass = speakerObject.AddComponent<AudioHighPassFilter>();
            highPass.cutoffFrequency = CctvFeedSoundPolicy.HighPassCutoffHz;
            highPass.highpassResonanceQ = CctvFeedSoundPolicy.FilterResonanceQ;
            AudioLowPassFilter lowPass = speakerObject.AddComponent<AudioLowPassFilter>();
            lowPass.cutoffFrequency = CctvFeedSoundPolicy.LowPassCutoffHz;
            lowPass.lowpassResonanceQ = CctvFeedSoundPolicy.FilterResonanceQ;
        }

        private static void Start(AudioListener listener)
        {
            _running = true;
            _oneShotArmed = true;
            _root.SetActive(true);
            CctvFeedVoiceTapPatch.TakeCapturedFrames();
            _oneShotsMirrored = 0;
            _nextReconLogAt = Time.unscaledTime + CctvFeedSoundPolicy.ReconLogSeconds;
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] Feed sound ear start target={DescribeEarTarget()} listener={ListenerName(listener)}");
        }

        private static void Stop(string reason)
        {
            if (!_running)
                return;
            _running = false;
            _oneShotArmed = false;
            bool restore = false;
            for (int i = 0; i < Voices.Length; i++)
                restore |= ReleaseVoice(Voices[i], CctvFeedSoundPolicy.RestoreMuteBlocks);
            for (int i = Tracked.Count - 1; i >= 0; i--)
                Untrack(i);
            PublishTaps();
            if (restore)
                RestoreVoices();
            if (_root != null)
                _root.SetActive(false);
            StartOfRound round = StartOfRound.Instance;
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] Feed sound ear stop reason={reason} target={DescribeEarTarget()} " +
                $"listener={ListenerName(round != null ? round.audioListener : null)}");
        }

        private static void ClearCaches()
        {
            EnemyEntries.Clear();
            GoneEnemies.Clear();
            ScanSources.Clear();
            _earCamera = null;
            _earPlayer = null;
            _nextSelectionAt = 0f;
        }

        private static bool EnsureSpeaker(StartOfRound round)
        {
            if (_root != null)
                return true;
            // A speaker destroyed under a running feed takes its voice outputs with it.
            Stop("speaker-lost");
            return BuildSpeaker(round);
        }

        private static bool BuildSpeaker(StartOfRound round)
        {
            if (_wall == null)
            {
                Transform ship = round.elevatorTransform;
                _wall = ship != null ? ship.Find(MonitorWallLookup.WallShipPath) : null;
                if (_wall == null)
                    return false;
            }

            // At the centre of the wall's lower screens, where the station shows the feed; the
            // wall's own origin when that mesh is missing.
            var root = new GameObject(RootName);
            root.SetActive(false);
            root.transform.SetParent(_wall, worldPositionStays: false);
            MeshRenderer screens = MonitorWallLookup.FindScreenRendererUnderShip(MonitorWallScreen.Cube001);
            root.transform.localPosition = screens != null ? _wall.InverseTransformPoint(screens.bounds.center) : Vector3.zero;
            root.transform.localRotation = Quaternion.identity;

            // One-shots and loop mirrors share one child and its filters; each voice has its own,
            // because a filter applies to every AudioSource on its GameObject.
            var effects = new GameObject(EffectsName);
            effects.transform.SetParent(root.transform, worldPositionStays: false);
            _oneShots = new AudioSource[CctvFeedSoundPolicy.OneShotPoolSize];
            for (int i = 0; i < _oneShots.Length; i++)
            {
                AudioSource shot = effects.AddComponent<AudioSource>();
                CctvSpeakerAudio.Configure(shot, CctvFeedSoundPolicy.SpeakerLaw, CctvFeedSoundPolicy.SourcePriority);
                shot.loop = false;
                _oneShots[i] = shot;
            }
            _loopMirrors = new AudioSource[CctvFeedSoundPolicy.MaxEnemySources];
            _loopMirrorBusy = new bool[_loopMirrors.Length];
            for (int i = 0; i < _loopMirrors.Length; i++)
            {
                AudioSource mirror = effects.AddComponent<AudioSource>();
                CctvSpeakerAudio.Configure(mirror, CctvFeedSoundPolicy.SpeakerLaw, CctvFeedSoundPolicy.SourcePriority);
                _loopMirrors[i] = mirror;
            }
            AddSpeakerFilters(effects);

            for (int i = 0; i < Voices.Length; i++)
                Voices[i].Output = CctvFeedVoiceOutput.Create(root.transform, CctvFeedSoundPolicy.SourcePriority);
            _nextOneShot = 0;
            _root = root;
            return true;
        }

        // The viewed feed's target, at the selection cadence: the bound facility camera (null when
        // none is bound or it lost signal) or the living bodycam wearer.
        private static void ResolveEarTarget()
        {
            _earCamera = null;
            _earPlayer = null;
            if (MonitorFocus.IsBodycamFeedActive)
            {
                int index = MonitorFocus.ActiveBodycamFeedIndex;
                if (index >= 0
                    && OpenBodyCamsCompat.TryGetPlayerAtFeedIndex(index, out PlayerControllerB player)
                    && player != null && !player.isPlayerDead && player.gameplayCamera != null)
                    _earPlayer = player;
                return;
            }
            _earCamera = MonitorFocus.GetActiveCamera();
        }

        private static bool TryReadEar(out Vector3 ear)
        {
            if (_earPlayer != null)
            {
                if (!_earPlayer.isPlayerDead && _earPlayer.gameplayCamera != null)
                {
                    ear = _earPlayer.gameplayCamera.transform.position;
                    return true;
                }
            }
            else if (_earCamera != null)
            {
                ear = _earCamera.Cam != null ? _earCamera.Cam.transform.position : _earCamera.transform.position;
                return true;
            }
            ear = default;
            return false;
        }

        private static void Select(StartOfRound round, AudioListener listener)
        {
            _stamp++;
            Collider shipRoom = round.shipInnerRoomBounds;
            _shipBoundsValid = shipRoom != null;
            if (_shipBoundsValid)
                _shipBounds = shipRoom.bounds;
            SelectVoices(round, listener.transform.position);
            SelectEnemySources(listener.transform.position);
        }

        private static bool InShip(Vector3 position)
        {
            return _shipBoundsValid && _shipBounds.Contains(position);
        }

        private static void SelectVoices(StartOfRound round, Vector3 listenerPosition)
        {
            if (_voiceTapState == 0)
                _voiceTapState = CctvFeedVoiceTapPatch.IsInstalled() ? 1 : 2;

            int count = 0;
            PlayerControllerB[] players = round.allPlayerScripts;
            Type playbackType = CctvIntercomPaTapPatch.PlaybackType;
            if (_voiceTapState == 1 && players != null && playbackType != null)
            {
                PlayerControllerB local = GameNetworkManager.Instance != null ? GameNetworkManager.Instance.localPlayerController : null;
                int intercomOperator = CctvIntercomPa.OperatorId;
                for (int i = 0; i < players.Length; i++)
                {
                    PlayerControllerB player = players[i];
                    AudioSource voice = player != null ? player.currentVoiceChatAudioSource : null;
                    if (voice == null)
                        continue;
                    Vector3 position = voice.transform.position;
                    float distance = Vector3.Distance(_ear, position);
                    // A captured voice is 2D because it is forced here: vanilla making it 2D
                    // releases it at once (OnVoiceEffectsUpdated).
                    bool captured = IsCaptured(player);
                    bool heardDirectly = CctvFeedSoundPolicy.IsVoiceHeardDirectly(
                        !captured && IsTwoD(player, voice),
                        Vector3.Distance(listenerPosition, position),
                        voice.maxDistance,
                        captured);
                    bool candidate = CctvFeedSoundPolicy.IsVoiceCandidate(
                        player == local,
                        player.isPlayerControlled,
                        player.isPlayerDead,
                        i == intercomOperator,
                        voice.TryGetComponent(playbackType, out Component _),
                        InShip(position),
                        distance,
                        heardDirectly,
                        captured);
                    if (candidate)
                        CctvFeedSoundPolicy.InsertNearest(VoiceCandidateDistances, VoiceCandidateIds, ref count, distance, i);
                }
            }

            // Keep a slot whose player is still chosen with the same voice source; release the rest.
            bool restore = false;
            bool changed = false;
            for (int s = 0; s < Voices.Length; s++)
            {
                VoiceSlot slot = Voices[s];
                if (slot.Player == null)
                    continue;
                int kept = -1;
                for (int k = 0; k < count; k++)
                {
                    if (VoiceCandidateIds[k] >= 0 && ReferenceEquals(players[VoiceCandidateIds[k]], slot.Player))
                    {
                        kept = k;
                        break;
                    }
                }
                if (kept >= 0 && slot.Voice != null && !Swapped(slot)
                    && slot.Voice.TryGetComponent(playbackType, out Component playback) && ReferenceEquals(playback, slot.Playback))
                {
                    VoiceCandidateIds[kept] = -1;
                    continue;
                }
                restore |= ReleaseVoice(slot, CctvFeedSoundPolicy.RestoreMuteBlocks);
                changed = true;
            }
            for (int k = 0; k < count; k++)
            {
                if (VoiceCandidateIds[k] < 0)
                    continue;
                VoiceSlot free = FreeVoiceSlot();
                if (free == null)
                    break;
                BindVoice(free, players[VoiceCandidateIds[k]], playbackType);
                changed = true;
            }
            // A new tap mutes from its first callback and is published before its voice is forced,
            // so the first 2D block is already tapped and silent here.
            if (changed)
                PublishTaps();
            if (restore)
                RestoreVoices();
            for (int s = 0; s < Voices.Length; s++)
            {
                if (Voices[s].Player != null)
                    ApplyForce(Voices[s]);
            }
        }

        private static bool IsCaptured(PlayerControllerB player)
        {
            for (int s = 0; s < Voices.Length; s++)
            {
                if (ReferenceEquals(Voices[s].Player, player))
                    return true;
            }
            return false;
        }

        private static VoiceSlot FreeVoiceSlot()
        {
            for (int s = 0; s < Voices.Length; s++)
            {
                if (Voices[s].Player == null)
                    return Voices[s];
            }
            return null;
        }

        private static void BindVoice(VoiceSlot slot, PlayerControllerB player, Type playbackType)
        {
            AudioSource voice = player.currentVoiceChatAudioSource;
            voice.TryGetComponent(playbackType, out Component playback);
            slot.Player = player;
            slot.Voice = voice;
            slot.Settings = player.currentVoiceChatIngameSettings;
            slot.Playback = playback;
            slot.Tap = new CctvFeedVoiceTap(playback);
            slot.Curve = voice.rolloffMode == AudioRolloffMode.Custom
                ? voice.GetCustomCurve(AudioSourceCurveType.CustomRolloff)
                : null;
            slot.Occluded = false;
            slot.NextOcclusionAt = 0f;
            if (slot.Output != null)
                slot.Output.Bind(slot.Tap, VoiceGroup(player));
            if (!_forcedVoiceLogged)
            {
                _forcedVoiceLogged = true;
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] Feed sound captures a far voice: rolloff={voice.rolloffMode} " +
                    $"minDistance={voice.minDistance:F1} maxDistance={voice.maxDistance:F1}");
            }
        }

        // Lets a captured voice go. Its forced objects go back to 3D here unless a player vanilla
        // updates owns them (vanilla's restore sets those); the tap keeps muting muteBlocks more
        // filter callbacks, because Unity applies the restored blend on a later audio update.
        // True when vanilla's restore is due.
        private static bool ReleaseVoice(VoiceSlot slot, int muteBlocks)
        {
            if (slot.Player == null)
                return false;
            if (slot.Settings != null && !OwnedByUpdatedPlayer(slot.Settings, null))
                slot.Settings.set2D = false;
            if (slot.Voice != null && !OwnedByUpdatedPlayer(null, slot.Voice))
                slot.Voice.spatialBlend = 1f;
            if (slot.Tap != null)
            {
                slot.Tap.ReleaseMute(muteBlocks);
                if (muteBlocks > 0)
                    Releasing.Add(new ReleasingTap { Tap = slot.Tap, ReleasedAt = Time.unscaledTime });
            }
            if (slot.Output != null)
                slot.Output.Unbind();
            slot.Player = null;
            slot.Voice = null;
            slot.Settings = null;
            slot.Playback = null;
            slot.Tap = null;
            slot.Curve = null;
            return true;
        }

        // Vanilla handed the player a new voice source or settings object since this slot bound.
        private static bool Swapped(VoiceSlot slot)
        {
            return slot.Player.currentVoiceChatAudioSource != slot.Voice
                || slot.Player.currentVoiceChatIngameSettings != slot.Settings;
        }

        // A remote player vanilla's UpdatePlayerVoiceEffects sets (controlled or dead) holds this
        // settings object or voice source.
        private static bool OwnedByUpdatedPlayer(PlayerVoiceIngameSettings settings, AudioSource voice)
        {
            StartOfRound round = StartOfRound.Instance;
            PlayerControllerB[] players = round != null ? round.allPlayerScripts : null;
            if (players == null)
                return false;
            PlayerControllerB local = GameNetworkManager.Instance != null ? GameNetworkManager.Instance.localPlayerController : null;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player == null || player == local || !(player.isPlayerControlled || player.isPlayerDead))
                    continue;
                if ((settings != null && player.currentVoiceChatIngameSettings == settings)
                    || (voice != null && player.currentVoiceChatAudioSource == voice))
                    return true;
            }
            return false;
        }

        // A captured voice is beyond its range here, where Unity would virtualise it and stop its
        // filter: its own objects are forced 2D (vanilla's LateUpdate applies set2D every frame)
        // while its tap mutes it. A swapped slot is left to the next selection's release.
        private static void ApplyForce(VoiceSlot slot)
        {
            if (Swapped(slot))
                return;
            if (slot.Settings != null)
                slot.Settings.set2D = true;
            if (slot.Voice != null)
                slot.Voice.spatialBlend = 0f;
        }

        private static bool IsTwoD(PlayerControllerB player, AudioSource voice)
        {
            PlayerVoiceIngameSettings settings = player.currentVoiceChatIngameSettings;
            return (settings != null && settings.set2D) || voice.spatialBlend <= 0f;
        }

        private static void RestoreVoices()
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null)
                return;
            try
            {
                round.UpdatePlayerVoiceEffects();
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Feed sound voice restore skipped: {ex.Message}");
            }
        }

        // The group vanilla routes this player's voice to, so each listener's per-player volume,
        // mute and pitch apply; null falls back to the SFX group.
        private static AudioMixerGroup VoiceGroup(PlayerControllerB player)
        {
            SoundManager sound = SoundManager.Instance;
            if (sound == null || sound.playerVoiceMixers == null || player.playerClientId >= (ulong)sound.playerVoiceMixers.Length)
                return null;
            AudioMixerGroup group = sound.playerVoiceMixers[player.playerClientId];
            return group != null ? group : null;
        }

        // Every frame: a released tap is unpublished once its muted blocks are spent, or after
        // the timeout when its restored voice made no callback.
        private static void TickMuteHolds()
        {
            bool changed = false;
            float now = Time.unscaledTime;
            for (int i = Releasing.Count - 1; i >= 0; i--)
            {
                ReleasingTap releasing = Releasing[i];
                if (releasing.Tap.MuteBlocksLeft <= 0 || now - releasing.ReleasedAt >= CctvFeedSoundPolicy.ReleaseTimeoutSeconds)
                {
                    Releasing.RemoveAt(i);
                    changed = true;
                }
            }
            if (changed)
                PublishTaps();
        }

        private static void PublishTaps()
        {
            int count = Releasing.Count;
            for (int i = 0; i < Voices.Length; i++)
            {
                if (Voices[i].Tap != null)
                    count++;
            }
            if (count == 0)
            {
                CctvFeedVoiceTapPatch.Published = null;
                return;
            }
            var taps = new CctvFeedVoiceTap[count];
            int at = 0;
            for (int i = 0; i < Voices.Length; i++)
            {
                if (Voices[i].Tap != null)
                    taps[at++] = Voices[i].Tap;
            }
            for (int i = 0; i < Releasing.Count; i++)
                taps[at++] = Releasing[i].Tap;
            CctvFeedVoiceTapPatch.Published = taps;
        }

        private static void SelectEnemySources(Vector3 listenerPosition)
        {
            int count = 0;
            ScanSources.Clear();
            RoundManager manager = RoundManager.Instance;
            List<EnemyAI> enemies = manager != null ? manager.SpawnedEnemies : null;
            if (enemies != null)
            {
                for (int e = 0; e < enemies.Count; e++)
                {
                    EnemyAI enemy = enemies[e];
                    if (enemy == null)
                        continue;
                    if (!EnemyEntries.TryGetValue(enemy, out EnemyEntry entry))
                    {
                        entry = new EnemyEntry { Sources = enemy.GetComponentsInChildren<AudioSource>(true) };
                        EnemyEntries.Add(enemy, entry);
                    }
                    entry.Stamp = _stamp;
                    AudioSource[] sources = entry.Sources;
                    for (int s = 0; s < sources.Length; s++)
                    {
                        AudioSource source = sources[s];
                        if (source == null || !source.enabled || !source.gameObject.activeInHierarchy)
                            continue;
                        Vector3 position = source.transform.position;
                        float distance = Vector3.Distance(_ear, position);
                        bool candidate = CctvFeedSoundPolicy.IsEnemySourceCandidate(
                            source.spatialBlend,
                            source.TryGetComponent(out CctvCameraSpeaker _),
                            InShip(position),
                            distance,
                            Vector3.Distance(listenerPosition, position),
                            TrackedBySource.ContainsKey(source));
                        if (candidate && CctvFeedSoundPolicy.InsertNearest(EnemyCandidateDistances, EnemyCandidateIds, ref count, distance, ScanSources.Count))
                            ScanSources.Add(source);
                    }
                }
            }

            // An enemy gone from the list (despawned or destroyed) drops its cached sources.
            GoneEnemies.Clear();
            foreach (KeyValuePair<EnemyAI, EnemyEntry> pair in EnemyEntries)
            {
                if (pair.Key == null || pair.Value.Stamp != _stamp)
                    GoneEnemies.Add(pair.Key);
            }
            for (int i = 0; i < GoneEnemies.Count; i++)
                EnemyEntries.Remove(GoneEnemies[i]);
            GoneEnemies.Clear();
            for (int k = 0; k < count; k++)
            {
                AudioSource source = ScanSources[EnemyCandidateIds[k]];
                if (!TrackedBySource.TryGetValue(source, out TrackedSource tracked))
                {
                    tracked = TrackedPool.Count > 0 ? TrackedPool.Pop() : new TrackedSource();
                    tracked.Source = source;
                    tracked.Curve = source.rolloffMode == AudioRolloffMode.Custom
                        ? source.GetCustomCurve(AudioSourceCurveType.CustomRolloff)
                        : null;
                    tracked.Gain = 0f;
                    tracked.Occluded = false;
                    tracked.NextOcclusionAt = 0f;
                    tracked.LastTimeSamples = source.clip != null ? source.timeSamples : 0;
                    tracked.PlayheadMovedAt = float.NegativeInfinity;
                    TrackedBySource.Add(source, tracked);
                    Tracked.Add(tracked);
                }
                tracked.Stamp = _stamp;
            }
            for (int i = Tracked.Count - 1; i >= 0; i--)
            {
                if (Tracked[i].Stamp != _stamp)
                    Untrack(i);
            }
            ScanSources.Clear();
        }

        private static void Untrack(int index)
        {
            TrackedSource tracked = Tracked[index];
            ReleaseMirror(tracked);
            TrackedBySource.Remove(tracked.Source);
            int last = Tracked.Count - 1;
            Tracked[index] = Tracked[last];
            Tracked.RemoveAt(last);
            tracked.Source = null;
            tracked.Curve = null;
            TrackedPool.Push(tracked);
        }

        private static void UpdateGains(float now)
        {
            float volume = _feedVolume;
            for (int i = 0; i < Tracked.Count; i++)
            {
                TrackedSource tracked = Tracked[i];
                AudioSource source = tracked.Source;
                if (source == null)
                {
                    tracked.Gain = 0f;
                    continue;
                }
                Vector3 position = source.transform.position;
                if (now >= tracked.NextOcclusionAt)
                {
                    tracked.NextOcclusionAt = now + CctvFeedSoundPolicy.OcclusionSeconds;
                    tracked.Occluded = IsOccluded(position);
                }
                float distance = Vector3.Distance(_ear, position);
                tracked.Gain = CctvFeedSoundPolicy.Gain(source.volume, Falloff(source, tracked.Curve, distance), tracked.Occluded, volume, distance);
            }

            for (int i = 0; i < Voices.Length; i++)
            {
                VoiceSlot slot = Voices[i];
                if (slot.Player == null || slot.Output == null)
                    continue;
                AudioSource voice = slot.Voice;
                if (voice == null)
                {
                    slot.Output.Gain = 0f;
                    continue;
                }
                Vector3 position = voice.transform.position;
                if (now >= slot.NextOcclusionAt)
                {
                    slot.NextOcclusionAt = now + CctvFeedSoundPolicy.OcclusionSeconds;
                    slot.Occluded = IsOccluded(position);
                }
                float distance = Vector3.Distance(_ear, position);
                slot.Output.Gain = CctvFeedSoundPolicy.Gain(voice.volume, Falloff(voice, slot.Curve, distance), slot.Occluded, volume, distance);
            }
        }

        private static bool IsOccluded(Vector3 position)
        {
            return Physics.Linecast(_ear, position, CctvFeedSoundPolicy.OcclusionMask, QueryTriggerInteraction.Ignore);
        }

        // The source's own rolloff at the ear: what a player standing at the camera would hear.
        private static float Falloff(AudioSource source, AnimationCurve custom, float distance)
        {
            switch (source.rolloffMode)
            {
                case AudioRolloffMode.Custom:
                    float max = source.maxDistance;
                    return custom != null && max > 0f ? Mathf.Clamp01(custom.Evaluate(Mathf.Clamp01(distance / max))) : 0f;
                case AudioRolloffMode.Linear:
                    return CctvFeedSoundPolicy.LinearFalloff(distance, source.minDistance, source.maxDistance);
                default:
                    return CctvFeedSoundPolicy.LogarithmicFalloff(distance, source.minDistance, source.maxDistance);
            }
        }

        // A clip a tracked source plays with Play() keeps a loop mirror playing the same clip from
        // the same position at the live gain; it stops when the source stops or changes clip.
        private static void UpdateLoopMirrors(float now)
        {
            for (int i = 0; i < Tracked.Count; i++)
            {
                TrackedSource tracked = Tracked[i];
                AudioSource source = tracked.Source;
                AudioClip clip = source != null ? source.clip : null;
                bool playing = false;
                if (clip != null)
                {
                    int head = source.timeSamples;
                    if (head != tracked.LastTimeSamples)
                    {
                        tracked.LastTimeSamples = head;
                        tracked.PlayheadMovedAt = now;
                    }
                    playing = CctvFeedSoundPolicy.IsMainClipPlaying(source.isPlaying, true, now - tracked.PlayheadMovedAt);
                }
                if (!playing)
                {
                    ReleaseMirror(tracked);
                    continue;
                }
                if (tracked.Mirror >= 0 && !ReferenceEquals(tracked.MirrorClip, clip))
                    ReleaseMirror(tracked);
                if (tracked.Mirror < 0 && !StartMirror(tracked, source, clip))
                    continue;
                AudioSource mirror = _loopMirrors[tracked.Mirror];
                if (mirror == null)
                    continue;
                // A source that plays its clip again (Play() after the clip ended) restarts the mirror.
                if (!mirror.isPlaying)
                {
                    mirror.Play();
                    mirror.timeSamples = Mathf.Clamp(source.timeSamples, 0, Mathf.Max(0, clip.samples - 1));
                }
                mirror.volume = tracked.Gain;
                mirror.pitch = source.pitch;
            }
        }

        private static bool StartMirror(TrackedSource tracked, AudioSource source, AudioClip clip)
        {
            if (_loopMirrors == null)
                return false;
            int index = -1;
            for (int i = 0; i < _loopMirrors.Length; i++)
            {
                if (!_loopMirrorBusy[i] && _loopMirrors[i] != null)
                {
                    index = i;
                    break;
                }
            }
            if (index < 0)
                return false;

            AudioSource mirror = _loopMirrors[index];
            _loopMirrorBusy[index] = true;
            tracked.Mirror = index;
            tracked.MirrorClip = clip;
            mirror.clip = clip;
            mirror.loop = source.loop;
            mirror.pitch = source.pitch;
            mirror.outputAudioMixerGroup = source.outputAudioMixerGroup;
            mirror.volume = tracked.Gain;
            mirror.Play();
            mirror.timeSamples = Mathf.Clamp(source.timeSamples, 0, Mathf.Max(0, clip.samples - 1));
            return true;
        }

        private static void ReleaseMirror(TrackedSource tracked)
        {
            int index = tracked.Mirror;
            if (index < 0)
                return;
            tracked.Mirror = -1;
            tracked.MirrorClip = null;
            if (_loopMirrors == null)
                return;
            _loopMirrorBusy[index] = false;
            AudioSource mirror = _loopMirrors[index];
            if (mirror != null)
            {
                mirror.Stop();
                mirror.clip = null;
            }
        }

        private static void ReconLog(float now, AudioListener listener)
        {
            if (now < _nextReconLogAt)
                return;
            _nextReconLogAt = now + CctvFeedSoundPolicy.ReconLogSeconds;
            int frames = CctvFeedVoiceTapPatch.TakeCapturedFrames();
            int shots = _oneShotsMirrored;
            _oneShotsMirrored = 0;
            if (SurveillanceBootstrap.Config?.ReconLoggingEnabled?.Value != true)
                return;

            int voices = 0;
            for (int i = 0; i < Voices.Length; i++)
            {
                if (Voices[i].Player != null)
                    voices++;
            }
            int loops = 0;
            for (int i = 0; i < _loopMirrorBusy.Length; i++)
            {
                if (_loopMirrorBusy[i])
                    loops++;
            }
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] Feed sound live target={DescribeEarTarget()} voices={voices} enemySources={Tracked.Count} " +
                $"oneShots={shots} loops={loops} voiceFrames={frames} listener={ListenerName(listener)}");
        }

        private static string DescribeEarTarget()
        {
            if (_earPlayer != null)
                return "bodycam:" + _earPlayer.playerUsername;
            if (_earCamera != null)
                return _earCamera.ResolvedLabel;
            return "none";
        }

        private static string ListenerName(AudioListener listener)
        {
            return listener != null ? listener.gameObject.name : "none";
        }

        private static string ReasonName(CctvFeedSoundBlock block)
        {
            switch (block)
            {
                case CctvFeedSoundBlock.NoCctvMode: return "no-cctv-mode";
                case CctvFeedSoundBlock.NoOperator: return "no-operator";
                case CctvFeedSoundBlock.Muted: return "volume-zero";
                case CctvFeedSoundBlock.NoSpeaker: return "no-speaker";
                case CctvFeedSoundBlock.ListenerFar: return "listener-far";
                case CctvFeedSoundBlock.NoEar: return "no-ear";
                default: return block.ToString();
            }
        }

        private static VoiceSlot[] CreateVoiceSlots()
        {
            var slots = new VoiceSlot[CctvFeedSoundPolicy.MaxVoices];
            for (int i = 0; i < slots.Length; i++)
                slots[i] = new VoiceSlot();
            return slots;
        }
    }
}
