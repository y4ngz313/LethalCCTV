using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>One local siren, at the nearest light bar or camera voice (<see cref="CameraSirenVoice"/>). All bars
    /// share its pulse clock even outside audible range.</summary>
    internal static class InteriorAlarmAudio
    {
        // The wall mix at -6 dB. The listener's slider remains independent.
        private const float Gain = 0.68f * 0.50118723f;
        private const float FadeSeconds = 1.1f;
        private const float BurstFadeSeconds = 0.4f;
        private static AudioSource _owner;
        private static float _startedAt = -1f;
        private static float _fadeAt = -1f;
        private static bool _burst;
        private static float _nextLogAt;

        internal static void Reset()
        {
            Release(_owner);
            _startedAt = _fadeAt = -1f;
            _burst = false;
            _nextLogAt = 0f;
        }

        internal static void Release(AudioSource source)
        {
            if (_owner != source) return;
            if (_owner != null) _owner.Stop();
            _owner = null;
        }

        // A non-negative remaining time means that only the short burst is running.
        internal static float Tick(bool active, float burstRemaining, AudioListener listener, AudioClip clip,
            float[] envelope, float volume)
        {
            if (!active && _startedAt < 0f) return 0f;

            float now = Time.unscaledTime;
            bool starting = _startedAt < 0f;
            if (starting) _startedAt = now;
            float length = clip != null ? clip.length : 0f;
            float phase = length > 0f ? Mathf.Repeat(now - _startedAt, length) : 0f;
            float loudness = length <= 0f || envelope.Length == 0
                ? 0.5f + Mathf.Sin(now * 12f) * 0.5f
                : envelope[Mathf.Clamp((int)(phase / length * envelope.Length), 0, envelope.Length - 1)];

            float gain = volume * Gain;
            if (active)
            {
                _burst = burstRemaining >= 0f;
                _fadeAt = -1f;
                if (_burst) gain *= Mathf.Clamp01(burstRemaining / BurstFadeSeconds);
            }
            else
            {
                if (_fadeAt < 0f) _fadeAt = now;
                float fade = (now - _fadeAt) / FadeSeconds;
                // Protocol and long sirens end at a beep valley. The burst fades inside its timer.
                if (_burst || _owner == null || fade >= 1f || (fade >= 0.35f && loudness <= 0.22f))
                {
                    Reset();
                    LogChange(now);
                    return 0f;
                }
                gain *= (1f - fade) * (1f - fade);
            }

            AudioSource next = length > 0f && gain > 0f && listener != null && listener.isActiveAndEnabled
                ? Nearest(listener.transform.position) : null;
            bool changed = _owner != next;
            if (changed)
            {
                Release(_owner);
                _owner = next;
            }
            if (_owner != null)
            {
                if (!Mathf.Approximately(_owner.volume, gain)) _owner.volume = gain;
                if (!_owner.isPlaying)
                {
                    _owner.clip = clip;
                    _owner.time = phase;
                    _owner.Play();
                }
            }
            if (starting || changed) LogChange(now);
            return loudness;
        }

        private static AudioSource Nearest(Vector3 position)
        {
            var fixtures = InteriorAlarmFixture.RegisteredFixtures;
            var voices = CameraSirenVoice.Registered;
            AudioSource nearest = null;
            float best = float.PositiveInfinity;
            for (int i = 0; i < fixtures.Count; i++)
                if (fixtures[i] != null) Consider(fixtures[i].Siren, position, ref nearest, ref best);
            for (int i = 0; i < voices.Count; i++)
                if (voices[i] != null) Consider(voices[i].Siren, position, ref nearest, ref best);
            return nearest;
        }

        private static void Consider(AudioSource source, Vector3 position, ref AudioSource nearest, ref float best)
        {
            if (source == null || !source.isActiveAndEnabled || source.mute) return;
            float distance = (source.transform.position - position).sqrMagnitude;
            float range = source.maxDistance;
            if (distance >= best || distance >= range * range) return;
            best = distance;
            nearest = source;
        }

        private static void LogChange(float now)
        {
            if (now < _nextLogAt || CctvModuleConfig.Log == null) return;
            _nextLogAt = now + 0.5f;
            int playing = 0;
            var fixtures = InteriorAlarmFixture.RegisteredFixtures;
            for (int i = 0; i < fixtures.Count; i++)
            {
                var fixture = fixtures[i];
                if (fixture != null && fixture.Siren != null && fixture.Siren.isPlaying) playing++;
            }
            var voices = CameraSirenVoice.Registered;
            for (int i = 0; i < voices.Count; i++)
                if (voices[i] != null && voices[i].Siren != null && voices[i].Siren.isPlaying) playing++;
            int id = _owner != null ? _owner.GetInstanceID() : 0;
            float gain = _owner != null ? _owner.volume : 0f;
            CctvModuleConfig.Log.LogInfo($"[MoonContracts.CctvSecurity] WALL_SIREN voices={playing} source={id} volume={gain:0.0000}");
        }
    }
}
