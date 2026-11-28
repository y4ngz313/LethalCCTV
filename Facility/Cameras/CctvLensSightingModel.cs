using System;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>
    /// What a security camera's lens shows for the host's replicated sighting. Scanning is an amber
    /// strobe that speeds up across the detection window, its phase a function of server time so
    /// every peer strobes in step, with at most <see cref="MaxScanTicksPerOnset"/> single-layer ticks
    /// per onset. Locked is solid red with one sound at the lock: when the host sent a drone for the
    /// trip, the drone alert and <see cref="AlertFlashCount"/> fast white flashes first; otherwise
    /// the lock tone. Lost is two slow red blinks after a sighting ends. The alarm outranks all
    /// three. UnityEngine-free so the regression harness links it.
    /// </summary>
    internal static class CctvLensSightingModel
    {
        internal const float ScanStrobeSlowSeconds = 0.5f;
        internal const float ScanStrobeFastSeconds = 0.12f;
        internal const int MaxScanTicksPerOnset = 6;
        internal const int ScanTickLayers = 1;
        internal const float ScanTickPitchMin = 1.15f;
        internal const float ScanTickPitchMax = 1.6f;
        internal const float LostBlinkOnSeconds = 0.4f;
        internal const float LostBlinkOffSeconds = 0.4f;
        internal const int LostBlinkCount = 2;
        internal const float LostSeconds = LostBlinkCount * (LostBlinkOnSeconds + LostBlinkOffSeconds);
        internal const float LockTonePitch = 0.7f;
        internal const int AlertFlashCount = 3;
        internal const float AlertFlashWhiteSeconds = 0.08f;
        internal const float AlertFlashRedSeconds = 0.08f;
        internal const float AlertBurstSeconds = AlertFlashCount * (AlertFlashWhiteSeconds + AlertFlashRedSeconds);

        internal enum SightingMode { Idle, Scanning, Locked, Lost, Alarm }

        /// <summary>One lens frame. <see cref="PlayTick"/>, <see cref="PlayLockTone"/> and
        /// <see cref="PlayDroneAlert"/> are edges, true on a single step, and at most one of the two
        /// lock sounds plays per lock. <see cref="AlertFlashWhite"/> is true only in Locked, on the
        /// steps the drone alert's burst shows white; <see cref="LensOn"/> stays true for the whole
        /// lock.</summary>
        internal struct Frame
        {
            internal SightingMode Mode;
            internal bool LensOn;
            internal float Progress01;
            internal bool PlayTick;
            internal float TickPitch;
            internal bool PlayLockTone;
            internal bool PlayDroneAlert;
            internal bool AlertFlashWhite;
        }

        internal static SightingMode Resolve(bool alarm, bool locked, bool scanning, bool lostActive)
        {
            if (alarm) return SightingMode.Alarm;
            if (locked) return SightingMode.Locked;
            if (scanning) return SightingMode.Scanning;
            return lostActive ? SightingMode.Lost : SightingMode.Idle;
        }

        /// <summary>The fraction of the window since the onset, 1 while locked: the rule of
        /// <c>CctvSecurityCameraState.DetectionProgress01</c>.</summary>
        internal static float Progress01(float serverNow, float onsetAt, float windowSeconds, float lockUntil)
        {
            if (lockUntil > serverNow) return 1f;
            if (onsetAt <= 0f || windowSeconds <= 0f) return 0f;
            return Clamp01((serverNow - onsetAt) / windowSeconds);
        }

        /// <summary>
        /// Strobe cycles since the onset. The period runs from slow (a) to fast (b) linearly with
        /// progress p = elapsed / W, so the phase is its integral, W/(b-a) ln((a + (b-a)p)/a), and
        /// cycles of the fast period past the window.
        /// </summary>
        internal static double ScanPhase(float elapsedSeconds, float windowSeconds)
        {
            const double slow = ScanStrobeSlowSeconds;
            const double fast = ScanStrobeFastSeconds;
            double elapsed = Math.Max(0.0, elapsedSeconds);
            if (windowSeconds <= 0f)
                return elapsed / fast;

            double window = windowSeconds;
            if (elapsed <= window)
                return window / (fast - slow) * Math.Log((slow + (fast - slow) * (elapsed / window)) / slow);
            return window / (fast - slow) * Math.Log(fast / slow) + (elapsed - window) / fast;
        }

        /// <summary>Lit for the first half of every strobe cycle.</summary>
        internal static bool ScanLensOn(double phase) => phase - Math.Floor(phase) < 0.5;

        /// <summary>The Lost blinks from their start: on, off, on, off, then dark.</summary>
        internal static bool LostLensOn(float lostElapsed)
        {
            if (lostElapsed < 0f || lostElapsed >= LostSeconds) return false;
            return lostElapsed % (LostBlinkOnSeconds + LostBlinkOffSeconds) < LostBlinkOnSeconds;
        }

        /// <summary>The drone alert's burst from its start: white, red, three times, then red.</summary>
        internal static bool AlertFlashWhite(float burstElapsed)
        {
            if (burstElapsed < 0f || burstElapsed >= AlertBurstSeconds) return false;
            return burstElapsed % (AlertFlashWhiteSeconds + AlertFlashRedSeconds) < AlertFlashWhiteSeconds;
        }

        internal static float TickPitch(float progress01)
            => ScanTickPitchMin + (ScanTickPitchMax - ScanTickPitchMin) * Clamp01(progress01);

        private static float Clamp01(float value) => value < 0f ? 0f : value > 1f ? 1f : value;

        /// <summary>
        /// One lens's edges across frames: the last scan cycle that ticked, the last lock that
        /// sounded, the drone alert's burst and when Lost began. The burst and Lost run on this
        /// peer's local clock from their edge; neither is replicated state. Allocates nothing per
        /// step.
        /// </summary>
        internal sealed class Tracker
        {
            private bool _adopted;
            private SightingMode _lastMode;
            private float _scanOnsetAt;
            private int _lastTickedCycle;
            private float _tonedLockUntil;
            private bool _lostActive;
            private float _lostStartedAt;
            private bool _burstActive;
            private float _burstStartedAt;

            /// <summary>The next step adopts whatever it sees, silently.</summary>
            internal void Reset()
            {
                _adopted = false;
                _lostActive = false;
                _burstActive = false;
                _lastMode = SightingMode.Idle;
            }

            internal Frame Step(float serverNow, float localNow, float onsetAt, float windowSeconds, float lockUntil,
                bool droneAlert, bool alarm)
            {
                bool locked = lockUntil > serverNow;
                bool scanning = !locked && onsetAt > 0f;
                double phase = scanning ? ScanPhase(serverNow - onsetAt, windowSeconds) : 0.0;
                int cycle = scanning ? (int)Math.Floor(phase) : 0;
                var frame = new Frame { Progress01 = Progress01(serverNow, onsetAt, windowSeconds, lockUntil) };

                if (!_adopted)
                {
                    // A late join or a lens enabled mid-sighting takes the state as it stands: no
                    // sound, no alert flashes, no Lost, and the current cycle counts as ticked, so
                    // no ticks burst out.
                    _adopted = true;
                    _lostActive = false;
                    _burstActive = false;
                    _scanOnsetAt = scanning ? onsetAt : 0f;
                    _lastTickedCycle = cycle;
                    _tonedLockUntil = locked ? lockUntil : 0f;
                }
                else
                {
                    if (!alarm && !locked && !scanning
                        && (_lastMode == SightingMode.Scanning || _lastMode == SightingMode.Locked))
                    {
                        _lostActive = true;
                        _lostStartedAt = localNow;
                    }

                    if (scanning)
                    {
                        if (onsetAt != _scanOnsetAt)
                        {
                            // A new onset, fresh or a resume of held progress, re-arms the counter so
                            // the current cycle ticks now. Cycles count from the onset, so the cap is
                            // absolute and a resume only plays the ticks it has left.
                            _scanOnsetAt = onsetAt;
                            _lastTickedCycle = cycle - 1;
                        }

                        if (cycle > _lastTickedCycle)
                        {
                            _lastTickedCycle = cycle;
                            if (!alarm && cycle < MaxScanTicksPerOnset)
                            {
                                frame.PlayTick = true;
                                frame.TickPitch = TickPitch(frame.Progress01);
                            }
                        }
                    }
                    else
                    {
                        _scanOnsetAt = 0f;
                    }

                    if (locked && lockUntil != _tonedLockUntil)
                    {
                        // One sound per lock: the drone alert with its burst when the host sent a
                        // drone, else the lock tone, which never inherits an older burst. A lock
                        // that begins under the alarm is taken silently; the siren is already
                        // speaking for it.
                        _tonedLockUntil = lockUntil;
                        _burstActive = !alarm && droneAlert;
                        if (_burstActive)
                        {
                            frame.PlayDroneAlert = true;
                            _burstStartedAt = localNow;
                        }
                        else
                        {
                            frame.PlayLockTone = !alarm;
                        }
                    }
                }

                if (_lostActive && (alarm || locked || scanning || localNow - _lostStartedAt >= LostSeconds))
                    _lostActive = false;

                frame.Mode = Resolve(alarm, locked, scanning, _lostActive);
                // The burst belongs to the lock edge: the alarm or the lock's end stops it for good.
                if (_burstActive && (frame.Mode != SightingMode.Locked || localNow - _burstStartedAt >= AlertBurstSeconds))
                    _burstActive = false;

                switch (frame.Mode)
                {
                    case SightingMode.Scanning:
                        frame.LensOn = ScanLensOn(phase);
                        break;
                    case SightingMode.Locked:
                        frame.LensOn = true;
                        frame.AlertFlashWhite = _burstActive && AlertFlashWhite(localNow - _burstStartedAt);
                        break;
                    case SightingMode.Lost:
                        frame.LensOn = LostLensOn(localNow - _lostStartedAt);
                        break;
                }

                _lastMode = frame.Mode;
                return frame;
            }
        }
    }
}
