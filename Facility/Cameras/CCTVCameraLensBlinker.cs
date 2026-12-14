using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Y4NGZCompany.Facility.Cameras.Placement;
using UnityEngine;
using UnityEngine.Networking;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Facility.Shared;

namespace Y4NGZCompany.Facility.Cameras
{
    internal sealed class CCTVCameraLensBlinker : MonoBehaviour
    {
        private const string BlinkAudioDirectory = "Audio";
        private const string BlinkAudioFileName = "freesoundsxx-button-press-beep-269718.mp3";
        private const string ActivePulseAudioFileName = "analog_computer_beep_1.ogg";
        // Distinct confirmed-detection cue for non-siren locks without a drone dispatch (separate
        // from the 12s idle pulse and scan tick).
        private const string LockToneAudioFileName = "retro_computer_beep_mx_2.ogg";
        // Plays instead of the lock tone at a lock whose trip sent a drone.
        private const string DroneAlertAudioFileName = "cctv_drone_dispatch.wav";
        private const float DroneAlertVolume = 1f;
        private const float DroneAlertMinDistanceM = 5f;
        private const float DroneAlertMaxDistanceM = 40f;
        private const float DroneAlertPitch = 1f;
        private const string ActiveLoopAudioFileName = "machine_11_loop.ogg";
        private const string RotationAudioFileName = "button_mx_3.ogg";
        private const float ActivePulseIntervalSeconds = 12f;
        private const float ActiveLoopVolume = 0.35f;
        private const float ActiveLoopMinDistanceM = 2f;
        private const float ActiveLoopMaxDistanceM = 12f;
        private const float RotationSfxVolume = 0.5f;
        private const float RotationSfxMaxDistanceM = 14f;
        private const float BlinkMinIntervalSeconds = 30f;
        private const float BlinkMaxIntervalSeconds = 60f;
        // Each beep now pumps a real red spot light from the lens dot that
        // decays back to dark, instead of the old brief blackout of the dot
        // mesh (which read as the camera turning OFF at the beep). Peak
        // intensity is calibrated against the interior alarm fixture's room
        // light (config 8 x 2.25 multiplier) so it registers in HDRP without
        // washing the room red.
        private const float BlinkGlowSeconds = 0.55f;
        private const float BlinkGlowPeakIntensity = 6f;
        private const float BlinkGlowRangeM = 3.5f;
        private const float SteadyGlowIntensity = 1.25f;
        private const float SteadyGlowRangeM = 2.5f;
        private const float TipLightSpotAngleDegrees = 150f;
        private const float BlinkSfxVolume = 0.36f;
        private const float BlinkSfxMaxDistance = 9f;
        // Detection state grammar (turret-style): while the host scans a player the lens strobes
        // amber faster across the detection window (CctvLensSightingModel), locks solid red with
        // one sound when that scan trips (the drone alert after three white flashes when the trip
        // sent a drone, else the lock tone), and blinks red twice when the sighting is lost; the
        // security alarm strobes red over all of them. Inactive idle is steady red with a silent
        // occasional blink; security-active idle is steady orange with a fixed 12-second beep +
        // matching glow pulse.
        private const float AlarmStrobePeriodSeconds = 0.18f;
        // The detect/alarm strobes must read across a room, unlike the subtle
        // idle beep pulse. Playtest feedback: the alarm-fixture-matched 18
        // still went unnoticed mid-run, so the strobe deliberately overshoots
        // that calibration and washes the area amber/red. The warning ticks
        // likewise run much louder and farther than the idle beep so a player
        // who cannot see the lens still hears that they are being detected.
        private const float StrobeGlowPeakIntensity = 32f;
        private const float StrobeGlowRangeM = 10f;
        // An AudioSource caps volume at 1.0, so the tick runs at full volume with a wide
        // min-distance plateau, staying loud for the first few meters instead of rolling off
        // immediately. The lock tone uses the same volume and range.
        private const float DetectTickVolume = 1f;
        private const float DetectTickMaxDistanceM = 30f;
        private const float DetectTickMinDistanceM = 4f;
        private const float BlinkSfxMinDistance = 0.75f;
        // #563 impact feedback. A registered hit overrides every other lens state for a
        // fraction of a second with a hard white-hot flicker, which is the one signal that
        // reads instantly at melee range regardless of what the camera was doing. Fast
        // enough to be a glitch rather than a new state, and it ends by re-deriving the
        // real state rather than assuming one.
        private const float DamageFlashSeconds = 0.32f;
        private const float DamageFlashPeriodSeconds = 0.07f;
        // Cumulative damage darkens the idle lens (see ApplyIdleLens), so a camera that
        // has been beaten on but not yet destroyed reads visibly wounded from across a
        // room without a new asset or material.
        private const float DamagedIdleEmissiveFloor = 0.3f;

        // HDRP reads ONLY _EmissiveColor. Its own shader source annotates the
        // other two: "Used only to serialize the LDR and HDR emissive color in
        // the material UI, in the shader only the _EmissiveColor should be
        // used." The material inspector multiplies _EmissiveColorLDR by
        // _EmissiveIntensity and bakes the result into _EmissiveColor at
        // authoring time; at runtime nothing reads either one.
        //
        // This class used to drive the glow through _EmissiveIntensity, so
        // every intensity it set was silently discarded and _EmissiveColor was
        // left holding near-black values. The dot has therefore never actually
        // glowed in ANY state, red or amber - which is why the only amber
        // reaching the player was tip-light spill onto nearby geometry:
        // inconsistent (needs a wall close enough to catch it) and dark-only
        // (loses to ambient light).
        //
        // Intensity is now baked into the emissive colour, in HDR magnitudes
        // large enough to clear the bloom threshold so a 6 cm sphere reads as a
        // lit indicator instead of a flat-shaded bead. The ordering is what
        // keeps the states legible: inactive < active < blink peak < strobe.
        // Scale the whole ladder in-game with "Security Lens Dot Glow".
        private const float InactiveIdleEmissive = 6f;
        private const float InactiveIdlePeakEmissive = 26f;
        private const float ActiveIdleEmissive = 22f;
        private const float ActiveIdlePeakEmissive = 46f;
        private const float StrobeEmissive = 90f;

        private static readonly Color IdleGlowColor = new Color(1f, 0.08f, 0.05f, 1f);
        private static readonly Color DetectAmberColor = new Color(1f, 0.55f, 0.08f, 1f);
        private static readonly Color AlarmRedColor = new Color(1f, 0.02f, 0.02f, 1f);

        // Standby: the round's security is unknown, inactive or switched off (#1741); the lens
        // stays dark, never red, so an inactive facility reads as one. Scanning, Locked and Lost
        // come from the host's replicated sighting through CctvLensSightingModel (#1741 Y1).
        private enum LensMode { InactiveIdle, ActiveIdle, Scanning, Locked, Lost, Alarm, Standby }

        // Base colour under the glow. The dot material is HDRP/Unlit, which
        // shows this directly, so it is what the dot reads as where the
        // emissive is dimmest.
        private static readonly Color LensLitColor = new Color(0.48f, 0.012f, 0.006f, 1f);
        private static readonly Color ActiveLensLitColor = new Color(0.92f, 0.40f, 0.04f, 1f);
        // Strobe-off frames used to drop the dot back to the inactive red, so a
        // camera mid-detection flickered "hostile / not hostile". Both strobes
        // now keep a hot lit surface underneath the flash.
        private static readonly Color AlarmLensLitColor = new Color(0.85f, 0.04f, 0.03f, 1f);
        // Deliberately off-palette: neither the red idle nor the amber detect grammar, so
        // an impact flicker cannot be mistaken for a security state change.
        private static readonly Color DamageFlashColor = new Color(1f, 0.9f, 0.7f, 1f);
        private static readonly Color DamageLensLitColor = new Color(0.9f, 0.8f, 0.6f, 1f);
        // The drone alert's white flashes at a lock, kept apart from the damage pair above.
        private static readonly Color AlertFlashColor = new Color(1f, 1f, 1f, 1f);
        private static readonly Color AlertLensLitColor = new Color(0.95f, 0.95f, 0.95f, 1f);
        private static readonly int ColorId = Shader.PropertyToID("_Color");
        private static readonly int BaseColorId = Shader.PropertyToID("_BaseColor");
        private static readonly int UnlitColorId = Shader.PropertyToID("_UnlitColor");
        private static readonly int EmissiveColorId = Shader.PropertyToID("_EmissiveColor");
        // Built-in/URP spelling, for the non-HDRP fallback shaders in
        // CreateMaterial's Shader.Find chain. HDRP ignores it harmlessly.
        private static readonly int EmissionColorId = Shader.PropertyToID("_EmissionColor");

        private static AudioClip _blinkClip;
        private static bool _blinkClipLoadStarted;
        private static bool _blinkClipLoadFailed;

        private Renderer _renderer;
        private MaterialPropertyBlock _properties;
        private Light _tipLight;
        private AudioSource _audioSource;
        private AudioSource _lockAlertSource;
        private AudioSource _auxOneShotSource;
        private AudioSource _activeLoopSource;
        private AudioClip _activePulseClip;
        private AudioClip _activeLoopClip;
        private AudioClip _rotationClip;
        private AudioClip _lockToneClip;
        private AudioClip _droneAlertClip;
        private CCTVCamera _holder;
        private float _nextBlinkAt;
        private float _glowUntil;
        private LensMode _lastMode = LensMode.InactiveIdle;
        private readonly CctvLensSightingModel.Tracker _sightingTracker = new CctvLensSightingModel.Tracker();
        private bool _disabledLensApplied;
        private bool _rotationSubscribed;
        private int _lastActivePulseBucket = int.MinValue;
        private float _damageFlashUntil;
        private float _damage01;

        // #1498 B7: Playtest 6 hooked 177,822 Update calls (225 ms) across ~23 cameras. The lens
        // state machine stays per frame; the audio loop's native calls (isPlaying, volume, clip)
        // re-assert on this cadence while its wanted state is steady, and at once when it flips.
        private const float LoopSyncIntervalSeconds = 0.1f;
        private float _nextLoopSyncAt;
        private bool _activeLoopWanted;

        internal static void Attach(GameObject lens, CCTVCamera holder)
        {
            if (lens == null) return;
            CCTVCameraLensBlinker blinker = lens.GetComponent<CCTVCameraLensBlinker>();
            if (blinker == null)
                blinker = lens.AddComponent<CCTVCameraLensBlinker>();
            blinker._holder = holder;
        }

        private void Awake()
        {
            _renderer = GetComponent<Renderer>();
            _properties = new MaterialPropertyBlock();
            EnsureTipLight();
            EnsureAudioSource();
            ApplyIdleLens(LensMode.InactiveIdle, pulseStrength: 0f);
            ScheduleNextBlink();
        }

        private void Start()
        {
            EnsureBlinkClipLoading();
            FacilityAudioClipLoader.Request(this, ActivePulseAudioFileName, clip => _activePulseClip = clip);
            FacilityAudioClipLoader.Request(this, ActiveLoopAudioFileName, clip => _activeLoopClip = clip);
            FacilityAudioClipLoader.Request(this, RotationAudioFileName, clip => _rotationClip = clip);
            FacilityAudioClipLoader.Request(this, LockToneAudioFileName, clip => _lockToneClip = clip);
            // The bootstrap owns the load, so a camera destroyed mid-load cannot strand it.
            FacilityAudioClipLoader.Request(SurveillanceBootstrap.Instance != null ? (MonoBehaviour)SurveillanceBootstrap.Instance : this,
                DroneAlertAudioFileName, clip => _droneAlertClip = clip);
        }

        private void OnEnable()
        {
            SubscribeToRotationRefresh();
            if (_nextBlinkAt <= 0f)
                ScheduleNextBlink();

            _activeLoopWanted = false;
            _nextLoopSyncAt = 0f;
            // A lens enabled mid-sighting adopts it silently rather than ticking or toning.
            _sightingTracker.Reset();
            LensMode mode = ResolveMode(out _);
            _lastMode = mode;
            if (mode == LensMode.ActiveIdle)
                _lastActivePulseBucket = CurrentActivePulseBucket();
            if (_glowUntil <= 0f && IsIdleMode(mode))
                ApplyIdleLens(mode, pulseStrength: 0f);
            else if (mode == LensMode.Standby)
                ApplyDarkLens();
        }

        private void OnDisable()
        {
            UnsubscribeFromRotationRefresh();
            _glowUntil = 0f;
            if (_tipLight != null)
                _tipLight.enabled = false;
            // #716 E13: deliberately NOT the fade helper. Nothing disables this behaviour on its
            // own, so OnDisable only ever runs as teardown - an ancestor deactivating, or this
            // object being destroyed. The loop source lives on a child of this transform, so by
            // the time we get here it is already out of the active hierarchy and Unity has
            // stopped it; a volume ramp on a source that is no longer playing is inaudible, and
            // the camera is leaving the scene either way. The audible "camera goes dark" case is
            // the detection gate in UpdateActiveLoop, which does fade.
            if (_activeLoopSource != null)
                _activeLoopSource.Stop();
        }

        private void OnDestroy()
        {
            UnsubscribeFromRotationRefresh();
        }

        private void Update()
        {
            // #1498 B7: the lens state machine below stays per frame, so a detection, alarm,
            // security-state or remote-disable change reaches the lens (and the first warning
            // flash) on the frame it happens. Only the audio loop's native calls are throttled,
            // and a change in whether the loop should play bypasses that throttle at once.
            bool loopWanted = ActiveLoopWanted();
            float loopNow = Time.unscaledTime;
            if (loopWanted != _activeLoopWanted || loopNow >= _nextLoopSyncAt)
            {
                _activeLoopWanted = loopWanted;
                _nextLoopSyncAt = loopNow + LoopSyncIntervalSeconds;
                UpdateActiveLoop(loopWanted);
            }

            if (_holder != null && (_holder.IsSecurityBroken || _holder.SecurityRemotelyDisabled))
            {
                // #1741 Y1: a re-enabled lens adopts the sighting as it stands, with no stale Lost.
                _sightingTracker.Reset();
                ApplyDisabledLens();
                return;
            }

            // #563: an impact flicker outranks every security state for its duration, then
            // hands the lens back by re-deriving whatever state the camera is actually in
            // (the flash overwrote the property block, so the mode below is re-applied even
            // when it did not change).
            bool resumedFromFlash = false;
            if (_damageFlashUntil > 0f)
            {
                if (Time.unscaledTime < _damageFlashUntil)
                {
                    TickDamageFlash();
                    return;
                }

                _damageFlashUntil = 0f;
                _glowUntil = 0f;
                resumedFromFlash = true;
            }

            // #1741 Y1: resolved once per frame, because the sighting tracker inside steps.
            LensMode mode = ResolveMode(out CctvLensSightingModel.Frame sighting);
            if (mode != _lastMode || resumedFromFlash)
            {
                _glowUntil = 0f;
                if (IsIdleMode(mode))
                {
                    ApplyIdleLens(mode, pulseStrength: 0f);
                    if (mode == LensMode.ActiveIdle)
                        _lastActivePulseBucket = CurrentActivePulseBucket();
                    else
                        ScheduleNextBlink();
                }
                else if (mode == LensMode.Standby)
                {
                    ApplyDarkLens();
                }
                _lastMode = mode;
            }

            switch (mode)
            {
                case LensMode.Scanning:
                    TickScanning(in sighting);
                    return;
                case LensMode.Locked:
                    TickLocked(in sighting);
                    return;
                case LensMode.Lost:
                    TickLost(in sighting);
                    return;
                case LensMode.Alarm:
                    TickAlarm();
                    return;
                case LensMode.Standby:
                    return;
                default:
                    TickIdle(mode);
                    return;
            }
        }

        private LensMode ResolveMode(out CctvLensSightingModel.Frame sighting)
        {
            sighting = default;
            if (_holder == null || _holder.IsSecurityBroken)
            {
                _sightingTracker.Reset();
                return LensMode.InactiveIdle;
            }

            if (!Y4NGZCompany.Facility.Security.SecurityTripDirector.DetectionAllowed)
            {
                _sightingTracker.Reset();
                return LensMode.Standby;
            }

            Y4NGZCompany.Facility.Security.CctvSecurityCameraState state =
                Y4NGZCompany.Facility.Security.CctvSecurityCameraRegistry.Find(_holder);
            // #563: IsDetectionLive, not IsSecurityActive. A camera whose detection sweep
            // is suppressed (Containment Breach) is still in the
            // rotation and still sweeping, but it cannot detect anyone — so its lens must
            // read inactive red rather than the amber "I am watching you" idle, and it
            // must fall through before the alarm branch below.
            if (state == null || state.IsBroken || !state.IsDetectionLive)
            {
                _sightingTracker.Reset();
                return LensMode.InactiveIdle;
            }

            bool alarm = Y4NGZCompany.Facility.Security.CctvSecurityDirector.IsTimedAlarmActive ||
                Y4NGZCompany.Facility.Security.MainframeProtocolDirector.IsProtocolAlarmVisualActive;
            // #1741 Y1: the alarm outranks the sighting, but the tracker still steps under it, so a
            // scan cycle or a lock that passes during the alarm is taken silently.
            sighting = _sightingTracker.Step(
                Y4NGZCompany.Facility.Security.CctvSecurityDirector.SecurityTimeSeconds(),
                Time.unscaledTime,
                state.SightingOnsetAt,
                state.SightingWindowSeconds,
                state.SightingLockUntil,
                state.SightingDroneAlert,
                alarm);
            switch (sighting.Mode)
            {
                case CctvLensSightingModel.SightingMode.Alarm:
                    return LensMode.Alarm;
                case CctvLensSightingModel.SightingMode.Locked:
                    return LensMode.Locked;
                case CctvLensSightingModel.SightingMode.Scanning:
                    return LensMode.Scanning;
                case CctvLensSightingModel.SightingMode.Lost:
                    return LensMode.Lost;
                default:
                    return LensMode.ActiveIdle;
            }
        }

        private void TickIdle(LensMode mode)
        {
            float now = Time.unscaledTime;
            if (_glowUntil > 0f)
            {
                float remaining = _glowUntil - now;
                if (remaining <= 0f)
                {
                    _glowUntil = 0f;
                    ApplyIdleLens(mode, pulseStrength: 0f);
                    if (mode == LensMode.InactiveIdle)
                        ScheduleNextBlink();
                }
                else
                {
                    ApplyIdleLens(mode, Mathf.Clamp01(remaining / BlinkGlowSeconds));
                }

                return;
            }

            if (mode == LensMode.ActiveIdle)
            {
                int pulseBucket = CurrentActivePulseBucket();
                if (_lastActivePulseBucket == int.MinValue)
                    _lastActivePulseBucket = pulseBucket;
                else if (pulseBucket != _lastActivePulseBucket)
                {
                    _lastActivePulseBucket = pulseBucket;
                    PulseActiveLens(now);
                }
                return;
            }

            if (now >= _nextBlinkAt)
                BlinkInactive(now);
        }

        // #1741 Y1: amber scan strobe on the host's server-time phase, accelerating across the
        // detection window, with a single-layer tick pitching up on each of the onset's first
        // flashes — the player-readable "you are being detected, break line of sight" window.
        private void TickScanning(in CctvLensSightingModel.Frame sighting)
        {
            SetLens(DetectAmberColor, sighting.LensOn ? 1f : 0f, StrobeGlowPeakIntensity, StrobeGlowRangeM, ActiveLensLitColor);
            if (sighting.PlayTick)
                PlayBlinkSfx(sighting.TickPitch, 1f, DetectTickVolume, DetectTickMaxDistanceM, DetectTickMinDistanceM,
                    CctvLensSightingModel.ScanTickLayers);
        }

        // The scan tripped and locked this camera: solid red until the lock ends, with one distinct
        // sound + confirmation flash on every non-siren lock (3-flash white burst + drone dispatch cue
        // when a drone was sent, or 2-flash white confirmation + lock tone when no drone was sent).
        private void TickLocked(in CctvLensSightingModel.Frame sighting)
        {
            bool white = sighting.AlertFlashWhite || sighting.LockConfirmFlash;
            SetLens(white ? AlertFlashColor : AlarmRedColor, 1f, StrobeGlowPeakIntensity, StrobeGlowRangeM,
                white ? AlertLensLitColor : AlarmLensLitColor);
            if (sighting.PlayDroneAlert)
                PlayDroneAlert();
            else if (sighting.PlayLockTone)
                PlayLockTone();
        }

        // #1741 Y1: the sighting ended: two slow, silent red blinks, then idle.
        private void TickLost(in CctvLensSightingModel.Frame sighting)
        {
            SetLens(AlarmRedColor, sighting.LensOn ? 1f : 0f, StrobeGlowPeakIntensity, StrobeGlowRangeM, AlarmLensLitColor);
        }

        // Fast red strobe for the alarm duration; the siren fixtures carry the
        // audio so the lens stays silent here.
        private void TickAlarm()
        {
            bool on = Mathf.Repeat(Time.unscaledTime, AlarmStrobePeriodSeconds) < AlarmStrobePeriodSeconds * 0.5f;
            SetLens(AlarmRedColor, on ? 1f : 0.2f, StrobeGlowPeakIntensity, StrobeGlowRangeM, AlarmLensLitColor);
        }

        /// <summary>
        /// #563: called by <see cref="CctvBreakableCamera"/> on every registered hit.
        /// <paramref name="damage01"/> is cumulative damage as a 0..1 fraction of the
        /// camera's health, which persists as a darkened lens after the flicker ends.
        /// </summary>
        internal void FlashDamage(float damage01)
        {
            _damageFlashUntil = Time.unscaledTime + DamageFlashSeconds;
            _damage01 = Mathf.Clamp01(Mathf.Max(_damage01, damage01));
        }

        // Hard, fast, off-palette flicker. Deliberately reuses SetLens so the dot mesh
        // and the spot light move together exactly as they do for the security strobes.
        private void TickDamageFlash()
        {
            bool on = Mathf.Repeat(Time.unscaledTime, DamageFlashPeriodSeconds)
                < DamageFlashPeriodSeconds * 0.5f;
            SetLens(
                DamageFlashColor,
                on ? 1f : 0.05f,
                StrobeGlowPeakIntensity,
                StrobeGlowRangeM,
                on ? DamageLensLitColor : LensLitColor);
        }

        private void BlinkInactive(float now)
        {
            // Inactive cameras retain their subtle visual idle blink but are silent.
            _glowUntil = now + BlinkGlowSeconds;
            ApplyIdleLens(LensMode.InactiveIdle, pulseStrength: 1f);
        }

        private void PulseActiveLens(float now)
        {
            _glowUntil = now + BlinkGlowSeconds;
            ApplyIdleLens(LensMode.ActiveIdle, pulseStrength: 1f);
            PlayActivePulseSfx();
        }

        private static int CurrentActivePulseBucket()
        {
            return Mathf.FloorToInt(
                Y4NGZCompany.Facility.Security.CctvSecurityDirector.SecurityTimeSeconds()
                / ActivePulseIntervalSeconds);
        }

        private static bool IsIdleMode(LensMode mode)
        {
            return mode == LensMode.InactiveIdle || mode == LensMode.ActiveIdle;
        }

        // Broken and remotely disabled cameras keep their prop visible, but the
        // lens dot and tip light read dead — no blink, beep, glow, or machine loop.
        private void ApplyDisabledLens()
        {
            if (_disabledLensApplied) return;
            _disabledLensApplied = true;
            ApplyDarkLens();
        }

        private void ApplyDarkLens()
        {
            _glowUntil = 0f;

            if (_tipLight != null)
                _tipLight.enabled = false;

            if (_renderer == null)
                return;

            _renderer.GetPropertyBlock(_properties);
            _properties.SetColor(ColorId, Color.black);
            _properties.SetColor(BaseColorId, Color.black);
            _properties.SetColor(UnlitColorId, Color.black);
            _properties.SetColor(EmissiveColorId, Color.black);
            _properties.SetColor(EmissionColorId, Color.black);
            _renderer.SetPropertyBlock(_properties);
        }

        private void ApplyIdleLens(LensMode mode, float pulseStrength)
        {
            bool securityActive = mode == LensMode.ActiveIdle;
            Color color = securityActive ? CctvDetectionPalette.SecurityActiveColor : IdleGlowColor;
            float pulse = Mathf.Clamp01(pulseStrength);
            // #563: accumulated damage dims the steady lens. Applied only to the idle
            // states so an alarm or a detection strobe still reads at full strength - a
            // wounded camera is still dangerous, it just looks it.
            float damageDim = Mathf.Lerp(1f, DamagedIdleEmissiveFloor, _damage01);

            if (_tipLight != null)
            {
                _tipLight.color = color;
                _tipLight.intensity = damageDim * Mathf.Lerp(SteadyGlowIntensity, BlinkGlowPeakIntensity, pulse);
                _tipLight.range = Mathf.Lerp(SteadyGlowRangeM, BlinkGlowRangeM, pulse);
                _tipLight.enabled = true;
            }

            if (_renderer == null)
                return;

            Color surface = securityActive ? ActiveLensLitColor : LensLitColor;
            float emissive = securityActive
                ? Mathf.Lerp(ActiveIdleEmissive, ActiveIdlePeakEmissive, pulse)
                : Mathf.Lerp(InactiveIdleEmissive, InactiveIdlePeakEmissive, pulse);
            Color glow = color * (emissive * damageDim * GlowMultiplier());
            _renderer.GetPropertyBlock(_properties);
            _properties.SetColor(ColorId, surface);
            _properties.SetColor(BaseColorId, surface);
            _properties.SetColor(UnlitColorId, surface);
            _properties.SetColor(EmissiveColorId, glow);
            _properties.SetColor(EmissionColorId, glow);
            _renderer.SetPropertyBlock(_properties);
        }

        // strength 1 -> 0: real light pulse from the dot plus a matching
        // emissive flare on the dot mesh itself. surface is the lit colour the
        // mesh falls back to between flashes, so a strobing camera never reads
        // as an inactive one on the dark half of the cycle.
        private void SetLens(Color color, float strength, float peakIntensity, float rangeM, Color surface)
        {
            if (_tipLight != null)
            {
                _tipLight.color = color;
                _tipLight.intensity = peakIntensity * strength;
                _tipLight.range = rangeM;
                _tipLight.enabled = strength > 0.001f;
            }

            if (_renderer == null)
                return;

            // Emissive flare on the dot mesh scales with the strobe so the dot
            // itself carries the escalation, not just the spill light. The
            // floor keeps the dark half of a strobe cycle reading as a hot
            // camera rather than an inactive one.
            float emissive = StrobeEmissive * Mathf.Max(0.05f, strength);
            Color glow = color * (emissive * GlowMultiplier());
            _renderer.GetPropertyBlock(_properties);
            _properties.SetColor(ColorId, surface);
            _properties.SetColor(BaseColorId, surface);
            _properties.SetColor(UnlitColorId, surface);
            _properties.SetColor(EmissiveColorId, glow);
            _properties.SetColor(EmissionColorId, glow);
            _renderer.SetPropertyBlock(_properties);
        }

        private static float GlowMultiplier()
        {
            return Mathf.Max(0f, SurveillanceBootstrap.Config?.SecurityLensDotGlow?.Value ?? 1f);
        }

        private void ScheduleNextBlink()
        {
            _nextBlinkAt = Time.unscaledTime + UnityEngine.Random.Range(BlinkMinIntervalSeconds, BlinkMaxIntervalSeconds);
        }

        private void SubscribeToRotationRefresh()
        {
            if (_rotationSubscribed)
                return;
            Y4NGZCompany.Facility.Security.CctvSecurityDirector.RotationRefreshed += OnRotationRefreshed;
            _rotationSubscribed = true;
        }

        private void UnsubscribeFromRotationRefresh()
        {
            if (!_rotationSubscribed)
                return;
            Y4NGZCompany.Facility.Security.CctvSecurityDirector.RotationRefreshed -= OnRotationRefreshed;
            _rotationSubscribed = false;
        }

        private void OnRotationRefreshed()
        {
            if (_holder == null || _holder.IsSecurityBroken || _holder.SecurityRemotelyDisabled)
                return;
            if (_rotationClip == null)
                return;

            EnsureAuxOneShotSource();
            _auxOneShotSource.PlayOneShot(_rotationClip, RotationSfxVolume);
        }

        private bool ActiveLoopWanted()
        {
            // #563: the machine hum is the audible half of the amber active-idle lens, so
            // it follows the same live-detection gate.
            return _holder != null
                && _holder.IsDetectionLive
                && !_holder.IsSecurityBroken
                && !_holder.SecurityRemotelyDisabled;
        }

        private void UpdateActiveLoop(bool shouldPlay)
        {
            if (!shouldPlay || _activeLoopClip == null)
            {
                // #716 E13: sustained hum, so a camera going dark winds it down rather than
                // cutting it mid-cycle.
                if (_activeLoopSource != null && _activeLoopSource.isPlaying)
                    CctvAudioFade.StopLoop(_activeLoopSource);
                return;
            }

            EnsureActiveLoopSource();
            // #716 E13: detection coming back inside the wind-down ramp has to claim the source
            // back, or the ramp still in flight would stop the loop this call just restarted.
            CctvAudioFade.CancelFade(_activeLoopSource);
            _activeLoopSource.volume = ActiveLoopVolume;
            if (_activeLoopSource.clip != _activeLoopClip)
                _activeLoopSource.clip = _activeLoopClip;
            if (!_activeLoopSource.isPlaying)
                _activeLoopSource.Play();
        }

        private void EnsureActiveLoopSource()
        {
            if (_activeLoopSource != null)
                return;

            GameObject loopObject = new GameObject("SecurityActiveMachineLoop");
            loopObject.transform.SetParent(transform, worldPositionStays: false);
            _activeLoopSource = loopObject.AddComponent<AudioSource>();
            _activeLoopSource.playOnAwake = false;
            _activeLoopSource.loop = true;
            _activeLoopSource.spatialBlend = 1f;
            _activeLoopSource.volume = ActiveLoopVolume;
            _activeLoopSource.rolloffMode = AudioRolloffMode.Linear;
            _activeLoopSource.minDistance = ActiveLoopMinDistanceM;
            _activeLoopSource.maxDistance = ActiveLoopMaxDistanceM;
            _activeLoopSource.dopplerLevel = 0f;
            _activeLoopSource.priority = 165;
        }

        private void PlayActivePulseSfx()
        {
            if (_activePulseClip == null)
                return;

            EnsureAuxOneShotSource();
            _auxOneShotSource.PlayOneShot(_activePulseClip, BlinkSfxVolume);
        }

        // Confirmed-detection lock cue on a dedicated fixed-spatialization AudioSource so neither
        // the final scan tick nor idle/rotation beeps can clobber or be clobbered by its pitch/range.
        private void PlayLockTone()
        {
            AudioClip clip = _lockToneClip != null ? _lockToneClip : _activePulseClip;
            if (clip == null)
                return;

            EnsureLockAlertSource();
            _lockAlertSource.pitch = CctvLensSightingModel.LockTonePitch;
            _lockAlertSource.PlayOneShot(clip, DetectTickVolume);
        }

        private void PlayDroneAlert()
        {
            if (_droneAlertClip == null)
                return;

            EnsureLockAlertSource();
            _lockAlertSource.pitch = DroneAlertPitch;
            _lockAlertSource.PlayOneShot(_droneAlertClip, DroneAlertVolume);
        }

        private void EnsureLockAlertSource()
        {
            if (_lockAlertSource != null)
                return;

            GameObject lockObject = new GameObject("SecurityLockAlertAudio");
            lockObject.transform.SetParent(transform, worldPositionStays: false);
            _lockAlertSource = lockObject.AddComponent<AudioSource>();
            _lockAlertSource.playOnAwake = false;
            _lockAlertSource.loop = false;
            _lockAlertSource.spatialBlend = 1f;
            _lockAlertSource.volume = 1f;
            _lockAlertSource.minDistance = DroneAlertMinDistanceM;
            _lockAlertSource.maxDistance = DroneAlertMaxDistanceM;
            _lockAlertSource.rolloffMode = AudioRolloffMode.Linear;
            _lockAlertSource.dopplerLevel = 0f;
            _lockAlertSource.priority = 152;
        }

        private void EnsureAuxOneShotSource()
        {
            if (_auxOneShotSource != null)
                return;

            GameObject auxObject = new GameObject("SecurityAuxOneShotAudio");
            auxObject.transform.SetParent(transform, worldPositionStays: false);
            _auxOneShotSource = auxObject.AddComponent<AudioSource>();
            _auxOneShotSource.playOnAwake = false;
            _auxOneShotSource.loop = false;
            _auxOneShotSource.spatialBlend = 1f;
            _auxOneShotSource.volume = 1f;
            _auxOneShotSource.minDistance = BlinkSfxMinDistance;
            _auxOneShotSource.maxDistance = RotationSfxMaxDistanceM;
            _auxOneShotSource.rolloffMode = AudioRolloffMode.Linear;
            _auxOneShotSource.dopplerLevel = 0f;
            _auxOneShotSource.pitch = 1f;
            _auxOneShotSource.priority = 162;
        }
        private void EnsureTipLight()
        {
            if (_tipLight == null)
                _tipLight = GetComponent<Light>();
            if (_tipLight == null)
            {
                // The old code only looked for a pre-existing Light (there never
                // was one on the bundled dot) and zeroed its cullingMask, so the
                // beep had no light source at all. Create a real one.
                GameObject lightGo = new GameObject("LensBlinkLight");
                lightGo.transform.SetParent(transform, worldPositionStays: false);
                lightGo.transform.localPosition = Vector3.zero;
                lightGo.transform.localRotation = Quaternion.identity;
                _tipLight = lightGo.AddComponent<Light>();
            }

            // Both lens-dot attachment paths make the dot's +Z point out of
            // the camera head (the bundled path uses LookRotation(forward));
            // the identity child rotation therefore keeps all status light
            // in front of the housing instead of leaking onto the mount wall.
            _tipLight.type = LightType.Spot;
            _tipLight.spotAngle = TipLightSpotAngleDegrees;
            _tipLight.color = new Color(1f, 0.08f, 0.05f, 1f);
            _tipLight.intensity = 0f;
            _tipLight.range = BlinkGlowRangeM;
            _tipLight.shadows = LightShadows.None;
            _tipLight.enabled = false;
        }

        private void EnsureAudioSource()
        {
            if (_audioSource == null)
                _audioSource = GetComponent<AudioSource>();
            if (_audioSource == null)
                _audioSource = gameObject.AddComponent<AudioSource>();

            _audioSource.playOnAwake = false;
            _audioSource.loop = false;
            _audioSource.spatialBlend = 1f;
            _audioSource.volume = DetectTickVolume;
            _audioSource.minDistance = DetectTickMinDistanceM;
            _audioSource.maxDistance = DetectTickMaxDistanceM;
            _audioSource.rolloffMode = AudioRolloffMode.Linear;
            _audioSource.dopplerLevel = 0f;
            _audioSource.priority = 156;
        }

        private void PlayBlinkSfx(float pitch, float volumeScale, float sourceVolume, float maxDistanceM, float minDistanceM, int layers)
        {
            EnsureBlinkClipLoading();
            if (_audioSource == null || _blinkClip == null)
                return;

            // Dedicated scan-tick source: keep spatialization fixed so voices already ringing never shift range.
            _audioSource.pitch = pitch * UnityEngine.Random.Range(0.97f, 1.03f);
            float scaledVolume = Mathf.Clamp01(sourceVolume * volumeScale);
            for (int i = 0; i < Mathf.Max(1, layers); i++)
                _audioSource.PlayOneShot(_blinkClip, scaledVolume);
        }

        private void EnsureBlinkClipLoading()
        {
            if (_blinkClip != null || _blinkClipLoadStarted || _blinkClipLoadFailed)
                return;

            string path = ResolveBlinkAudioPath();
            if (string.IsNullOrEmpty(path))
            {
                _blinkClipLoadFailed = true;
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][CameraVisual] Blink audio missing: {BlinkAudioFileName}");
                return;
            }

            _blinkClipLoadStarted = true;
            StartCoroutine(LoadBlinkClip(path));
        }

        private IEnumerator LoadBlinkClip(string path)
        {
            using (UnityWebRequest request = UnityWebRequestMultimedia.GetAudioClip(new Uri(path).AbsoluteUri, AudioType.MPEG))
            {
                yield return request.SendWebRequest();
                if (request.result != UnityWebRequest.Result.Success)
                {
                    _blinkClipLoadFailed = true;
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][CameraVisual] Failed loading blink audio '{path}': {request.error}");
                    yield break;
                }

                AudioClip clip = DownloadHandlerAudioClip.GetContent(request);
                if (clip == null)
                {
                    _blinkClipLoadFailed = true;
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][CameraVisual] Blink audio decoded null: {path}");
                    yield break;
                }

                clip.name = "LethalCCTV_CameraTipBlink";
                _blinkClip = clip;
                SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV][CameraVisual] Loaded camera blink audio from '{path}'.");
            }
        }

        private static string ResolveBlinkAudioPath()
        {
            string pluginDir = null;
            try
            {
                pluginDir = Path.GetDirectoryName(typeof(SurveillanceBootstrap).Assembly.Location);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][CameraVisual] Blink audio plugin-dir resolve failed: {ex.Message}");
            }

            if (string.IsNullOrEmpty(pluginDir)) return null;

            string nested = Path.Combine(pluginDir, BlinkAudioDirectory, BlinkAudioFileName);
            if (File.Exists(nested)) return nested;

            string flat = Path.Combine(pluginDir, BlinkAudioFileName);
            return File.Exists(flat) ? flat : null;
        }
    }
}
