using System;
using System.Reflection;
using System.Threading;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using UnityEngine.Audio;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCompany.ShipSystems.Surveillance;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>
    /// #1741 X4: mainframe Intercom public address. While a player holds V on the Intercom page, every
    /// other client taps that player's Dissonance playback (<see cref="CctvIntercomPaTapPatch"/>),
    /// filters it once into the published <see cref="CctvPaSession"/>, mutes the direct voice and
    /// plays the session's ring out of every <see cref="CctvCameraSpeaker"/>. The operator's own
    /// client only holds his mic open: Dissonance never plays a local voice back, so he hears nothing
    /// of himself. Every peer applies only the starts and stops the server accepted.
    ///
    /// <para>Main thread except <see cref="Capture"/>, which runs on the audio thread and touches only
    /// the session it was handed and the counters.</para>
    /// </summary>
    internal static class CctvIntercomPa
    {
        private const float LiveLogIntervalSeconds = 1f;
        private const int FallbackSampleRate = 48000;

        private static int _operatorId = -1;
        private static PlayerControllerB _operator;
        private static bool _localTransmitting;
        // The operator was seen controlled or dead since this start. A late joiner can apply the
        // replayed start before vanilla's OnPlayerConnectedClientRpc marks him controlled, so until
        // then "neither controlled nor dead" does not mean he left.
        private static bool _operatorSeen;
        // Main-thread view of the armed tap: a remote operator's voice is forced 2D and speakers play.
        private static bool _remoteArmed;
        private static float _nextLiveLog;
        private static AudioMixerGroup _speakerVoiceGroup;

        // The one reference the audio thread reads: a fresh session per start, rate change or tap
        // target, null when stopped. A published session's objects are never reset.
        private static volatile CctvPaSession _session;
        private static int _tapFrames;
        private static volatile float _tapPeak;

        // 0 not checked yet, 1 installed, 2 unavailable. Patches apply at plugin load, before any PA.
        private static int _tapState;
        private static bool _tapWarningLogged;

        private static MainframeSupport _mainframeWithSpeaker;
        private static CctvCameraSpeaker _mainframeSpeaker;

        private static bool _voiceChatModuleResolved;
        private static AccessTools.FieldRef<StartOfRound, object> _voiceChatModule;
        private static object _muteTarget;
        private static Action<bool> _setMuted;
        private static bool _muteWarningLogged;

        /// <summary>The local player is the live PA operator.</summary>
        internal static bool IsLocalTransmitting => _localTransmitting;

        /// <summary>Registered facility speakers on this client, mainframe included.</summary>
        internal static int SpeakerCount
        {
            get
            {
                EnsureMainframeSpeaker();
                return CctvCameraSpeaker.Count;
            }
        }

        internal static CctvPaSession Session => _session;

        /// <summary>The live remote operator's voice mixer group, or null (speakers use SFX).</summary>
        internal static AudioMixerGroup SpeakerVoiceGroup => _speakerVoiceGroup;

        internal static bool SpeakersShouldPlay =>
            CctvCameraSpeakerPolicy.ShouldPlay(_operatorId >= 0, _localTransmitting, _tapState == 1);

        private static bool TapInstalled
        {
            get
            {
                if (_tapState == 0)
                    _tapState = CctvIntercomPaTapPatch.IsInstalled() ? 1 : 2;
                return _tapState == 1;
            }
        }

        /// <summary>Every client, the operator included, applies here only the PA starts and stops
        /// the server accepted and relayed. True when the operator changed.</summary>
        internal static bool SetOperator(int playerId, bool speaking)
        {
            CctvPaTransition transition = CctvPaOwnership.Transition(_operatorId, playerId, speaking);
            if (transition == CctvPaTransition.None)
                return false;
            if (transition != CctvPaTransition.Start)
                Stop();
            if (transition == CctvPaTransition.Stop)
                return true;

            bool replaced = transition == CctvPaTransition.Replace;
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.allPlayerScripts == null || playerId < 0 || playerId >= round.allPlayerScripts.Length)
                return replaced;
            PlayerControllerB player = round.allPlayerScripts[playerId];
            if (player == null)
                return replaced;

            PlayerControllerB local = GameNetworkManager.Instance != null ? GameNetworkManager.Instance.localPlayerController : null;
            bool isLocal = player == local;
            _operatorId = playerId;
            _operator = player;
            _operatorSeen = false;
            _localTransmitting = isLocal;
            _nextLiveLog = Time.unscaledTime + LiveLogIntervalSeconds;

            if (!CctvCameraSpeakerPolicy.ShouldPlay(live: true, operatorIsLocal: isLocal, tapInstalled: TapInstalled))
            {
                if (!isLocal)
                    WarnTapUnavailable();
                LogTransition("start");
                return true;
            }

            Interlocked.Exchange(ref _tapFrames, 0);
            _tapPeak = 0f;
            _speakerVoiceGroup = ResolveVoiceGroup(player);
            EnsureMainframeSpeaker();
            PublishSession(PrepareTapTarget(player), AudioSettings.outputSampleRate);
            _remoteArmed = true;
            CctvCameraSpeaker.SetAllLive(true, _speakerVoiceGroup);
            LogTransition("start");
            return true;
        }

        /// <summary>Round boundary and lobby leave: the operator here stops his transmission (which
        /// tells the others), the server drops whoever owns the PA and tells everyone, and any PA
        /// heard here is dropped.</summary>
        internal static void ResetRound()
        {
            CCTVWalkieTalkieBridge.StopLocalPublicAddress();
            CCTVWalkieTalkieBridge.ResetServerPublicAddress();
            Stop();
        }

        internal static void Shutdown()
        {
            Stop();
            _mainframeWithSpeaker = null;
            _mainframeSpeaker = null;
            _muteTarget = null;
            _setMuted = null;
        }

        /// <summary>Audio thread (the tap postfix), with the session it read once: downmix, filter
        /// once, publish, then mute the direct voice on this client.</summary>
        internal static void Capture(CctvPaSession session, float[] data, int channels)
        {
            int frames = session.Capture(data, channels, out float peak);
            if (frames == 0)
                return;
            Interlocked.Add(ref _tapFrames, frames);
            if (peak > _tapPeak)
                _tapPeak = peak;
        }

        /// <summary>Vanilla re-derives every remote voice here (and may swap the operator's voice
        /// source in RefreshPlayerVoicePlaybackObjects): put the operator back to 2D, and publish a
        /// fresh session when his playback component changed.</summary>
        internal static void OnVoiceEffectsUpdated()
        {
            if (!_remoteArmed)
                return;
            if (_operator == null)
            {
                Stop();
                return;
            }

            object target = PrepareTapTarget(_operator);
            CctvPaSession session = _session;
            if (session == null || !ReferenceEquals(target, session.TapTarget))
                PublishSession(target, session != null ? session.SampleRate : AudioSettings.outputSampleRate);
        }

        internal static void OnStartOfRoundUpdate(StartOfRound round)
        {
            if (_operatorId < 0)
                return;

            if (_localTransmitting)
            {
                HoldMicOpen(round);
            }
            else if (_operator == null || OperatorLeft(_operator))
            {
                Stop();
                return;
            }

            float now = Time.unscaledTime;
            if (now < _nextLiveLog)
                return;
            _nextLiveLog = now + LiveLogIntervalSeconds;
            RefreshSampleRate();
            int frames = Interlocked.Exchange(ref _tapFrames, 0);
            float peak = _tapPeak;
            _tapPeak = 0f;
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] PA live operator={_operatorId} tapFrames={frames} tapPeak={peak:F3} " +
                $"speakersRendering={CctvCameraSpeaker.TakeRendering()}/{CctvCameraSpeaker.Count}");
        }

        private static void Stop()
        {
            if (_operatorId < 0)
                return;

            // Unpublish before anything else so the audio thread lets the voice through again.
            _session = null;
            bool wasArmed = _remoteArmed;
            _remoteArmed = false;
            _speakerVoiceGroup = null;
            CctvCameraSpeaker.SetAllLive(false, null);
            LogTransition("stop");
            _localTransmitting = false;
            _operatorId = -1;
            _operator = null;
            _operatorSeen = false;

            if (!wasArmed || StartOfRound.Instance == null)
                return;
            try
            {
                StartOfRound.Instance.UpdatePlayerVoiceEffects();
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] PA voice restore skipped: {ex.Message}");
            }
        }

        // Not controlled and not dead is a slot the operator left, once he was seen in it.
        private static bool OperatorLeft(PlayerControllerB player)
        {
            if (player.isPlayerControlled || player.isPlayerDead)
            {
                _operatorSeen = true;
                return false;
            }
            return _operatorSeen;
        }

        // Main thread, the only place PA audio state is allocated: a fresh filter, ring and scratch
        // sized for the DSP block, published with one volatile write.
        private static void PublishSession(object tapTarget, int sampleRate)
        {
            AudioSettings.GetDSPBufferSize(out int blockFrames, out int _);
            _session = new CctvPaSession(sampleRate > 0 ? sampleRate : FallbackSampleRate, tapTarget, blockFrames);
        }

        // A device change mid-hold moves the output rate under the filter's coefficients.
        private static void RefreshSampleRate()
        {
            CctvPaSession session = _session;
            int rate = AudioSettings.outputSampleRate;
            if (session == null || rate <= 0 || rate == session.SampleRate)
                return;
            SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] PA output rate {session.SampleRate} -> {rate} Hz: fresh session.");
            PublishSession(session.TapTarget, rate);
        }

        // Main thread. The voice source is forced 2D so Unity never virtualises it: a virtual source
        // gets no filter callback and the tap would go silent. Returns his Dissonance playback.
        private static object PrepareTapTarget(PlayerControllerB player)
        {
            AudioSource voice = player.currentVoiceChatAudioSource;
            Type playbackType = CctvIntercomPaTapPatch.PlaybackType;
            object target = voice != null && playbackType != null ? voice.GetComponent(playbackType) : null;

            PlayerVoiceIngameSettings settings = player.currentVoiceChatIngameSettings;
            if (settings != null)
                settings.set2D = true;
            if (voice != null)
                voice.spatialBlend = 0f;
            return target;
        }

        // The group vanilla routes this player's voice to (StartOfRound.UpdatePlayerVoiceEffects), so
        // each listener's per-player volume slider and mute (SoundManager.SetPlayerVoiceFilters) apply
        // to the PA as to his voice. Null when unavailable: the speakers keep the SFX group.
        private static AudioMixerGroup ResolveVoiceGroup(PlayerControllerB player)
        {
            SoundManager sound = SoundManager.Instance;
            if (sound == null || sound.playerVoiceMixers == null)
                return null;
            ulong slot = player.playerClientId;
            if (slot >= (ulong)sound.playerVoiceMixers.Length)
                return null;
            AudioMixerGroup group = sound.playerVoiceMixers[slot];
            return group != null ? group : null;
        }

        // Vanilla push-to-talk mutes the mic unless V or a walkie is held (StartOfRound.Update); the PA
        // holds V on a terminal page, so it reopens the mic after vanilla each frame.
        private static void HoldMicOpen(StartOfRound round)
        {
            IngamePlayerSettings settings = IngamePlayerSettings.Instance;
            if (round == null || settings == null || settings.settings == null)
                return;
            if (!settings.settings.pushToTalk || !settings.settings.micEnabled)
                return;

            object comms = ResolveVoiceChatModule(round);
            if ((comms as UnityEngine.Object) == null)
                return;
            if (!ReferenceEquals(comms, _muteTarget))
            {
                _muteTarget = comms;
                _setMuted = CreateMuteSetter(comms);
            }
            if (_setMuted == null)
                return;

            _setMuted(false);
            HUDManager hud = HUDManager.Instance;
            if (hud != null && hud.PTTIcon != null)
                hud.PTTIcon.enabled = true;
        }

        // StartOfRound.voiceChatModule is a DissonanceComms; LethalCCTV has no Dissonance reference.
        private static object ResolveVoiceChatModule(StartOfRound round)
        {
            if (!_voiceChatModuleResolved)
            {
                _voiceChatModuleResolved = true;
                try
                {
                    _voiceChatModule = AccessTools.FieldRefAccess<StartOfRound, object>("voiceChatModule");
                }
                catch (Exception ex)
                {
                    WarnMuteUnavailable($"voiceChatModule: {ex.Message}");
                }
            }
            return _voiceChatModule != null ? _voiceChatModule(round) : null;
        }

        private static Action<bool> CreateMuteSetter(object comms)
        {
            try
            {
                PropertyInfo property = comms.GetType().GetProperty("IsMuted", BindingFlags.Instance | BindingFlags.Public);
                MethodInfo setter = property != null ? property.GetSetMethod() : null;
                if (setter != null)
                    return (Action<bool>)Delegate.CreateDelegate(typeof(Action<bool>), comms, setter);
                WarnMuteUnavailable("IsMuted setter not found");
            }
            catch (Exception ex)
            {
                WarnMuteUnavailable($"IsMuted: {ex.Message}");
            }
            return null;
        }

        // The physical mainframe is a NetworkBehaviour linked into the Unity-free test project, so its
        // speaker is ensured from here rather than from its spawn.
        private static void EnsureMainframeSpeaker()
        {
            MainframeSupport mainframe = MainframeSupport.Active;
            if (mainframe == null || !mainframe.IsPhysicalMainframe)
                return;
            if (ReferenceEquals(mainframe, _mainframeWithSpeaker) && _mainframeSpeaker != null)
                return;

            _mainframeWithSpeaker = mainframe;
            _mainframeSpeaker = mainframe.GetComponentInChildren<CctvCameraSpeaker>(true);
            if (_mainframeSpeaker == null)
                _mainframeSpeaker = CctvCameraSpeaker.AttachTo(mainframe.transform);
        }

        private static void LogTransition(string phase)
        {
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] PA {phase} operator={_operatorId} local={_localTransmitting} " +
                $"speakers={CctvCameraSpeaker.Count} tap={(TapInstalled ? "installed" : "unavailable")}");
        }

        private static void WarnTapUnavailable()
        {
            if (_tapWarningLogged)
                return;
            _tapWarningLogged = true;
            SurveillanceBootstrap.Log?.LogWarning(
                "[LethalCCTV] PA unavailable: the Dissonance playback tap is not installed; the operator's voice stays vanilla.");
        }

        private static void WarnMuteUnavailable(string reason)
        {
            if (_muteWarningLogged)
                return;
            _muteWarningLogged = true;
            SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] PA cannot hold the push-to-talk mic open: {reason}");
        }
    }

    /// <summary>
    /// #1741 X4: the PA tap on Dissonance's per-player playback filter, after it has multiplied its
    /// flatline by the decoded voice. Resolved by name; skipped when the method is missing, which
    /// leaves the PA unavailable and every voice vanilla.
    /// </summary>
    [HarmonyPatch]
    internal static class CctvIntercomPaTapPatch
    {
        private const string PlaybackTypeName = "Dissonance.Audio.Playback.SamplePlaybackComponent";
        private const string FilterMethodName = "OnAudioFilterRead";

        private static MethodBase _target;

        internal static Type PlaybackType => _target != null ? _target.DeclaringType : null;

        internal static bool IsInstalled()
        {
            if (_target == null)
                return false;
            Patches info = Harmony.GetPatchInfo(_target);
            if (info == null)
                return false;
            foreach (Patch patch in info.Postfixes)
            {
                if (patch.PatchMethod != null && patch.PatchMethod.DeclaringType == typeof(CctvIntercomPaTapPatch))
                    return true;
            }
            return false;
        }

        [HarmonyPrepare]
        private static bool Prepare()
        {
            _target = Resolve();
            if (_target == null)
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] PA tap skipped: {PlaybackTypeName}.{FilterMethodName} not found.");
            return _target != null;
        }

        [HarmonyTargetMethod]
        private static MethodBase TargetMethod()
        {
            return _target ?? Resolve();
        }

        // Audio thread: one volatile read of the session, a reference compare, then only its objects.
        [HarmonyPostfix]
        private static void Postfix(object __instance, float[] data, int channels)
        {
            CctvPaSession session = CctvIntercomPa.Session;
            if (session == null || !ReferenceEquals(__instance, session.TapTarget))
                return;
            CctvIntercomPa.Capture(session, data, channels);
        }

        private static MethodBase Resolve()
        {
            Type playback = AccessTools.TypeByName(PlaybackTypeName);
            return playback != null
                ? AccessTools.Method(playback, FilterMethodName, new[] { typeof(float[]), typeof(int) })
                : null;
        }
    }

    /// <summary>#1741 X4: keeps a remote PA operator's voice 2D through vanilla's voice refresh and
    /// holds the local operator's push-to-talk mic open after vanilla's per-frame gate.</summary>
    [HarmonyPatch]
    internal static class CctvIntercomPaVoicePatches
    {
        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.UpdatePlayerVoiceEffects))]
        [HarmonyPostfix]
        private static void UpdatePlayerVoiceEffectsPostfix()
        {
            CctvIntercomPa.OnVoiceEffectsUpdated();
        }

        [HarmonyPatch(typeof(StartOfRound), "Update")]
        [HarmonyPostfix]
        private static void UpdatePostfix(StartOfRound __instance)
        {
            CctvIntercomPa.OnStartOfRoundUpdate(__instance);
        }
    }
}
