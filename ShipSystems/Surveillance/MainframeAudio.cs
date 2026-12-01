using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using BepInEx;
using UnityEngine;
using UnityEngine.Networking;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Facility.Security.Drone;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Central audio hub for the physical mainframe interaction. Owns a 2D one-shot AudioSource
    /// (menu/transition/hack cues), a ring of 2D typing AudioSources (see MainframeAudioPolicy for
    /// the click gate) and a dedicated 3D looping AudioSource with OccludeAudio carrying the fan
    /// hum, which runs from spawn rather than only during a session so the machine is audible as
    /// you approach it. All four sources route onto SoundManager's diagetic mixer while 2D cues
    /// remain local-only. Base scalars live in MainframeAudioPolicy and multiply by the live
    /// Mainframe Audio Volume setting.
    /// </summary>
    internal sealed class MainframeAudio : MonoBehaviour
    {
        private const string AudioSubfolder = MainframeAudioPolicy.ClipSubfolder;

        /// <summary>Extensions probed for each cue, in preference order. Short input cues ship as
        /// .wav so no decoder priming delay sits between the keypress and the beep.</summary>
        private static readonly string[] AudioExtensions = { ".wav", ".ogg", ".mp3" };

        // 3D falloff for the fan hum: full level at the console, gone a room away.
        private const float FanMinDistance = 1.5f;
        private const float FanMaxDistance = 14f;

        private AudioSource _oneShot;
        private AudioSource _fanLoopSource;

        private AudioClip _screenTransition;
        private AudioClip _powerOff;
        private AudioClip _fanLoop;
        private AudioClip _idleBeep;
        private AudioClip _hackStart;
        private AudioClip _hackSuccess;
        private AudioClip _beepIncorrect;
        private readonly AudioClip[] _beeps = new AudioClip[3];
        private readonly AudioClip[] _typeClips = new AudioClip[3];
        private readonly AudioSource[] _typingVoices = new AudioSource[MainframeAudioPolicy.TypingVoiceCount];
        private readonly MainframeTypingVoiceGate _typingGate = new MainframeTypingVoiceGate();
        private AudioClip _vanillaTypeClip;
        private bool _clipsLoaded;
        private bool _loadBatchRunning;
        private int _typeRoundRobin;
        private int _lastBeepIndex = -1;

        private bool _idleActive;
        private float _nextIdleBeepAt;

        /// <summary>Most-recently-active hub, so the interaction controller can play the lockout cue
        /// without a back-reference. Set on Awake and re-asserted when a session starts its idle
        /// ambience.</summary>
        internal static MainframeAudio Current { get; private set; }

        /// <summary>Gets (or creates as a child of <paramref name="parent"/>) the mainframe audio hub.</summary>
        internal static MainframeAudio Ensure(Transform parent)
        {
            if (parent == null)
                return null;

            MainframeAudio existing = parent.GetComponentInChildren<MainframeAudio>(true);
            if (existing != null)
                return existing;

            var go = new GameObject("MainframeAudioHub");
            go.transform.SetParent(parent, worldPositionStays: false);
            return go.AddComponent<MainframeAudio>();
        }

        private void Awake()
        {
            Current = this;
            _oneShot = gameObject.AddComponent<AudioSource>();
            ConfigureSource(_oneShot, loop: false, spatialBlend: 0f);

            // Dedicated child object keeps OccludeAudio's low-pass/reverb filters isolated to
            // the 3D fan hum so 2D local UI and typing cues stay crisp.
            var fanObject = new GameObject("MainframeFanAudio");
            fanObject.transform.SetParent(transform, worldPositionStays: false);
            _fanLoopSource = fanObject.AddComponent<AudioSource>();
            ConfigureSource(_fanLoopSource, loop: true, spatialBlend: 1f);
            _fanLoopSource.volume = ScaledVolume(MainframeAudioPolicy.FanLoopVolume);
            _fanLoopSource.minDistance = FanMinDistance;
            _fanLoopSource.maxDistance = FanMaxDistance;
            OccludeAudio occlude = fanObject.AddComponent<OccludeAudio>();
            occlude.useReverb = true;

            for (int i = 0; i < _typingVoices.Length; i++)
            {
                _typingVoices[i] = gameObject.AddComponent<AudioSource>();
                ConfigureSource(_typingVoices[i], loop: false, spatialBlend: 0f);
            }

            RouteAllSourcesToWorldMixer();
            TryResolveVanillaTypingClip();
        }

        private void OnEnable()
        {
            RouteAllSourcesToWorldMixer();
            if (CctvModuleConfig.MainframeAudioVolume != null)
                CctvModuleConfig.MainframeAudioVolume.SettingChanged += OnVolumeSettingChanged;
            StartFanLoop();
            StartLoadBatch();
        }

        private void OnDisable()
        {
            if (CctvModuleConfig.MainframeAudioVolume != null)
                CctvModuleConfig.MainframeAudioVolume.SettingChanged -= OnVolumeSettingChanged;
            // Disabling stops the load coroutine; OnEnable restarts the batch.
            _loadBatchRunning = false;
            StopIdle();
            // The fan is a sustained loop, so it winds down rather than clicking off.
            if (_fanLoopSource != null && _fanLoopSource.isPlaying)
                CctvAudioFade.StopLoop(_fanLoopSource);
        }

        private void OnDestroy()
        {
            if (CctvModuleConfig.MainframeAudioVolume != null)
                CctvModuleConfig.MainframeAudioVolume.SettingChanged -= OnVolumeSettingChanged;
            if (ReferenceEquals(Current, this))
                Current = null;
        }

        private void Update()
        {
            if (!_idleActive || _idleBeep == null)
                return;

            if (Time.unscaledTime >= _nextIdleBeepAt)
            {
                PlayOneShot(_idleBeep, MainframeAudioPolicy.IdleBeepVolume);
                ScheduleNextIdleBeep();
            }
        }

        // ---- Cue API -------------------------------------------------------

        /// <summary>Screen load/transition sweep: boot, the jump into the hacked menu after a
        /// successful hack, and each menu view change once hacked.</summary>
        internal void PlayScreenTransition() => PlayOneShot(_screenTransition, MainframeAudioPolicy.ScreenTransitionVolume);
        internal void PlayPowerOff() => PlayOneShot(_powerOff, MainframeAudioPolicy.PowerOffVolume);
        internal void PlayNavigate() => PlayOneShot(NextBeep(), MainframeAudioPolicy.NavigateVolume);
        internal void PlaySelect() => PlayOneShot(NextBeep(), MainframeAudioPolicy.SelectVolume);
        internal void PlayHackStart() => PlayOneShot(_hackStart, MainframeAudioPolicy.HackStartVolume);
        internal void PlayHackSuccess() => PlayOneShot(_hackSuccess, MainframeAudioPolicy.HackSuccessVolume);
        internal void PlayHackFail() => PlayOneShot(_beepIncorrect, MainframeAudioPolicy.HackFailVolume);

        /// <summary>Target-linked acknowledgement. Pinned to the third beep rather than the
        /// round-robin so progress reads as one consistent ack. Safe to share with the input
        /// pool: navigate/select only fire in the hacked control menu, this only in the
        /// minigame, so the two are never heard on the same screen.</summary>
        internal void PlayHackProgress() => PlayOneShot(_beeps[2] != null ? _beeps[2] : NextBeep(), MainframeAudioPolicy.HackProgressVolume);

        /// <summary>Rejected access: the trace lockout itself, and interaction attempts made
        /// while the lockout is still counting down.</summary>
        internal void PlayLockedOut() => PlayOneShot(_beepIncorrect, MainframeAudioPolicy.HackFailVolume);

        /// <summary>A keystroke click. Played on a ring of dedicated sources behind one gate, so
        /// clicks never pile up: at most <see cref="MainframeAudioPolicy.TypingVoiceCount"/> overlap and
        /// none start within <see cref="MainframeAudioPolicy.TypingMinIntervalSeconds"/> of the last.</summary>
        internal void PlayTyping()
        {
            // Until the load batch ends the bundled-or-vanilla choice is not settled; drop the click.
            if (!_clipsLoaded)
                return;

            MainframeTypingSource source = MainframeAudioPolicy.PickTypingSource(BundledTypingClipCount(), _vanillaTypeClip != null);
            if (source == MainframeTypingSource.None || !_typingGate.TryStrike(Time.unscaledTimeAsDouble, out int voice))
                return;

            AudioClip clip = source == MainframeTypingSource.Bundled ? NextBundledTypingClip() : _vanillaTypeClip;
            AudioSource typingSource = _typingVoices[voice];
            if (clip == null || typingSource == null)
                return;

            float volume = ScaledVolume(MainframeAudioPolicy.TypingVolume);
            if (volume <= 0f)
                return;

            SecurityDroneAssets.RouteToWorldMixer(typingSource);
            typingSource.Stop();
            typingSource.clip = clip;
            typingSource.volume = volume;
            typingSource.Play();
        }

        /// <summary>Round-robins the loaded Type_0x clips so consecutive clicks differ.</summary>
        private AudioClip NextBundledTypingClip()
        {
            for (int i = 0; i < _typeClips.Length; i++)
            {
                int index = (_typeRoundRobin + i) % _typeClips.Length;
                if (_typeClips[index] != null)
                {
                    _typeRoundRobin = (index + 1) % _typeClips.Length;
                    return _typeClips[index];
                }
            }

            return null;
        }

        /// <summary>Arms the periodic status blips for an active session. The fan hum is not
        /// session-scoped and keeps running either way.</summary>
        internal void StartIdle()
        {
            Current = this;
            _idleActive = true;
            ScheduleNextIdleBeep();
            StartFanLoop();
        }

        internal void StopIdle()
        {
            _idleActive = false;
        }

        // ---- Internals -----------------------------------------------------

        /// <summary>Picks a beep for input feedback, never repeating the previous one so repeated
        /// keypresses stay varied.</summary>
        private AudioClip NextBeep()
        {
            int available = 0;
            for (int i = 0; i < _beeps.Length; i++)
            {
                if (_beeps[i] != null)
                    available++;
            }

            if (available == 0)
                return null;

            for (int attempt = 0; attempt < 8; attempt++)
            {
                int index = UnityEngine.Random.Range(0, _beeps.Length);
                if (_beeps[index] == null)
                    continue;
                if (index == _lastBeepIndex && available > 1)
                    continue;

                _lastBeepIndex = index;
                return _beeps[index];
            }

            for (int i = 0; i < _beeps.Length; i++)
            {
                if (_beeps[i] != null)
                {
                    _lastBeepIndex = i;
                    return _beeps[i];
                }
            }

            return null;
        }

        private void StartFanLoop()
        {
            if (_fanLoopSource == null || _fanLoop == null)
                return;

            SecurityDroneAssets.RouteToWorldMixer(_fanLoopSource);
            float fanVolume = ScaledVolume(MainframeAudioPolicy.FanLoopVolume);

            // A re-enable landing inside the wind-down ramp must claim the source
            // back, otherwise the ramp still in flight would stop the loop it just restarted.
            CctvAudioFade.CancelFade(_fanLoopSource);
            if (_fanLoopSource.isPlaying)
            {
                _fanLoopSource.volume = fanVolume;
                return;
            }

            _fanLoopSource.clip = _fanLoop;
            _fanLoopSource.volume = fanVolume;
            _fanLoopSource.Play();
        }

        private void PlayOneShot(AudioClip clip, float volumeScale)
        {
            if (clip == null || _oneShot == null)
                return;

            float volume = ScaledVolume(volumeScale);
            if (volume <= 0f)
                return;

            SecurityDroneAssets.RouteToWorldMixer(_oneShot);
            _oneShot.PlayOneShot(clip, volume);
        }

        private void OnVolumeSettingChanged(object sender, EventArgs args)
        {
            if (_fanLoopSource != null && _fanLoopSource.isPlaying)
                _fanLoopSource.volume = ScaledVolume(MainframeAudioPolicy.FanLoopVolume);
        }

        private void RouteAllSourcesToWorldMixer()
        {
            SecurityDroneAssets.RouteToWorldMixer(_oneShot);
            SecurityDroneAssets.RouteToWorldMixer(_fanLoopSource);
            for (int i = 0; i < _typingVoices.Length; i++)
                SecurityDroneAssets.RouteToWorldMixer(_typingVoices[i]);
        }

        private static float ScaledVolume(float baseVolume)
        {
            float setting = CctvModuleConfig.MainframeAudioVolume != null
                ? CctvModuleConfig.MainframeAudioVolume.Value
                : MainframeAudioPolicy.DefaultVolumeSetting;
            return MainframeAudioPolicy.ScaleVolume(baseVolume, setting);
        }

        private void ScheduleNextIdleBeep()
        {
            _nextIdleBeepAt = Time.unscaledTime + MainframeAudioPolicy.NextIdleBeepDelay(UnityEngine.Random.value);
        }

        private static void ConfigureSource(AudioSource source, bool loop, float spatialBlend)
        {
            source.playOnAwake = false;
            source.loop = loop;
            source.spatialBlend = spatialBlend;
            source.volume = 1f;
            source.dopplerLevel = 0f;
            source.rolloffMode = AudioRolloffMode.Linear;
        }

        private void TryResolveVanillaTypingClip()
        {
            try
            {
                Terminal terminal = UnityEngine.Object.FindObjectOfType<Terminal>();
                if (terminal == null)
                    return;

                FieldInfo[] fields = terminal.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                foreach (FieldInfo field in fields)
                {
                    string name = field.Name.ToLowerInvariant();
                    bool nameHints = name.Contains("key") || name.Contains("type") || name.Contains("click");

                    if (field.FieldType == typeof(AudioClip) && nameHints)
                    {
                        if (field.GetValue(terminal) is AudioClip clip)
                        {
                            _vanillaTypeClip = clip;
                            break;
                        }
                    }
                    else if (field.FieldType == typeof(AudioClip[]) && nameHints)
                    {
                        if (field.GetValue(terminal) is AudioClip[] clips && clips.Length > 0 && clips[0] != null)
                        {
                            _vanillaTypeClip = clips[0];
                            break;
                        }
                    }
                }

                SurveillanceBootstrap.Log?.LogInfo(
                    "[LethalCCTV][MainframeAudio] Vanilla typing clip " +
                    (_vanillaTypeClip != null ? $"resolved '{_vanillaTypeClip.name}'." : "not found; using generated keystroke clicks."));
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV][MainframeAudio] Vanilla typing clip scan failed: {ex.Message}");
            }
        }

        /// <summary>Starts the load batch unless it is running or finished. A disabled hub stops its
        /// coroutine, so OnEnable calls this again and the batch resumes, skipping loaded clips.</summary>
        private void StartLoadBatch()
        {
            if (_clipsLoaded || _loadBatchRunning)
                return;

            _loadBatchRunning = true;
            StartCoroutine(LoadAllClips());
        }

        private IEnumerator LoadAllClips()
        {
            // Fan hum first: it is always-on, so it should come up before the cue set.
            yield return LoadClip("Idle_FanLoop", c => _fanLoop = c, _fanLoop);
            StartFanLoop();

            yield return LoadClip("Screen_Transition", c => _screenTransition = c, _screenTransition);
            yield return LoadClip("Menu_PowerOff", c => _powerOff = c, _powerOff);
            yield return LoadClip("Beep_01", c => _beeps[0] = c, _beeps[0]);
            yield return LoadClip("Beep_02", c => _beeps[1] = c, _beeps[1]);
            yield return LoadClip("Beep_03", c => _beeps[2] = c, _beeps[2]);
            yield return LoadClip("Beep_Incorrect", c => _beepIncorrect = c, _beepIncorrect);
            yield return LoadClip("Idle_Beep", c => _idleBeep = c, _idleBeep);
            yield return LoadClip("Hack_Start", c => _hackStart = c, _hackStart);
            yield return LoadClip("Hack_Success", c => _hackSuccess = c, _hackSuccess);
            yield return LoadClip("Type_01", c => _typeClips[0] = c, _typeClips[0]);
            yield return LoadClip("Type_02", c => _typeClips[1] = c, _typeClips[1]);
            yield return LoadClip("Type_03", c => _typeClips[2] = c, _typeClips[2]);

            _loadBatchRunning = false;
            _clipsLoaded = true;
            LogTypingSource();
        }

        /// <summary>One line naming which clip family answers keystrokes, written when the load
        /// batch finishes so it never names a winner before the bundled clips had a chance to load.</summary>
        private void LogTypingSource()
        {
            int bundled = BundledTypingClipCount();
            switch (MainframeAudioPolicy.PickTypingSource(bundled, _vanillaTypeClip != null))
            {
                case MainframeTypingSource.Bundled:
                    string dir = string.Empty;
                    for (int i = 0; i < _typeClips.Length && dir.Length == 0; i++)
                    {
                        string path = _typeClips[i] != null ? ResolveAudioPath($"Type_0{i + 1}", warnIfMissing: false) : null;
                        if (path != null)
                            dir = Path.GetDirectoryName(path);
                    }

                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV][MainframeAudio] Typing clips: bundled Type_01..03 ({bundled} loaded from '{dir}')");
                    break;
                case MainframeTypingSource.Vanilla:
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV][MainframeAudio] Typing clips: vanilla '{_vanillaTypeClip.name}' fallback (no bundled Type_0x loaded)");
                    break;
                default:
                    SurveillanceBootstrap.Log?.LogWarning(
                        "[LethalCCTV][MainframeAudio] Typing clips: none (no bundled Type_0x loaded and no vanilla clip); keystrokes are silent");
                    break;
            }
        }

        private int BundledTypingClipCount()
        {
            int count = 0;
            for (int i = 0; i < _typeClips.Length; i++)
            {
                if (_typeClips[i] != null)
                    count++;
            }

            return count;
        }

        private IEnumerator LoadClip(string baseName, Action<AudioClip> assign, AudioClip existing)
        {
            if (existing != null)
                yield break;

            string path = ResolveAudioPath(baseName);
            if (string.IsNullOrEmpty(path))
                yield break;

            using (UnityWebRequest request = UnityWebRequestMultimedia.GetAudioClip(new Uri(path).AbsoluteUri, AudioTypeFor(path)))
            {
                yield return request.SendWebRequest();
                if (request.result != UnityWebRequest.Result.Success)
                {
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][MainframeAudio] Failed loading '{path}': {request.error}");
                    yield break;
                }

                AudioClip clip = DownloadHandlerAudioClip.GetContent(request);
                if (clip != null)
                {
                    clip.name = "Mainframe_" + baseName;
                    assign?.Invoke(clip);
                }
                else
                {
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][MainframeAudio] Loaded '{path}' returned a null AudioClip.");
                }
            }
        }

        private static AudioType AudioTypeFor(string path)
        {
            string extension = Path.GetExtension(path);
            if (string.Equals(extension, ".wav", StringComparison.OrdinalIgnoreCase))
                return AudioType.WAV;
            if (string.Equals(extension, ".ogg", StringComparison.OrdinalIgnoreCase))
                return AudioType.OGGVORBIS;
            return AudioType.MPEG;
        }

        private static string ResolveAudioPath(string baseName, bool warnIfMissing = true)
        {
            string cctvAssemblyDir = Path.GetDirectoryName(typeof(MainframeAudio).Assembly.Location);
            string companyAssemblyDir = ResolveLoadedAssemblyDirectory("Y4NGZCompany")
                                        ?? Path.Combine(Paths.PluginPath, "Contracted");
            IReadOnlyList<string> roots = MainframeAudioPolicy.MainframeClipSearchRoots(
                cctvAssemblyDir, companyAssemblyDir, Paths.PluginPath, AppDomain.CurrentDomain.BaseDirectory);

            for (int i = 0; i < roots.Count; i++)
            {
                for (int e = 0; e < AudioExtensions.Length; e++)
                {
                    string candidate = Path.Combine(roots[i], baseName + AudioExtensions[e]);
                    if (File.Exists(candidate))
                        return candidate;
                }
            }

            if (warnIfMissing)
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][MainframeAudio] Audio missing: ContractAudio/{AudioSubfolder}/{baseName}.*");
            return null;
        }

        private static string ResolveLoadedAssemblyDirectory(string simpleName)
        {
            Assembly[] assemblies = AppDomain.CurrentDomain.GetAssemblies();
            for (int i = 0; i < assemblies.Length; i++)
            {
                Assembly assembly = assemblies[i];
                try
                {
                    if (!string.Equals(assembly.GetName().Name, simpleName, StringComparison.OrdinalIgnoreCase))
                        continue;

                    string location = assembly.Location;
                    if (!string.IsNullOrEmpty(location))
                        return Path.GetDirectoryName(location);
                }
                catch (Exception)
                {
                    // Dynamic assemblies may not expose a file location; keep probing.
                }
            }

            return null;
        }
    }
}
