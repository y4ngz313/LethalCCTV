using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Audio;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>
    /// What every LethalCCTV loudspeaker source shares: the 1.0 flatline clip a filter multiplies
    /// its signal into, the custom rolloff curve sampled from a <see cref="CctvSpeakerRolloff"/>,
    /// the world SFX mixer group, and the 3D source setup. Main thread only.
    /// </summary>
    internal static class CctvSpeakerAudio
    {
        private const string FlatlineName = "LethalCCTV_PaFlatline";
        private const int FlatlineSamples = 4096;

        private static readonly Dictionary<CctvSpeakerRolloff, AnimationCurve> Curves = new Dictionary<CctvSpeakerRolloff, AnimationCurve>();
        private static AudioClip _flatline;
        private static AudioMixerGroup _sfxGroup;

        /// <summary>A 3D speaker source on the SFX group: no doppler, full volume, silent from the
        /// law's max distance (Custom: Logarithmic stops attenuating there and the speaker would
        /// leak across the whole map). Clip and loop are the caller's.</summary>
        internal static void Configure(AudioSource source, CctvSpeakerRolloff law, int priority)
        {
            source.playOnAwake = false;
            source.volume = 1f;
            source.spatialBlend = 1f;
            source.dopplerLevel = 0f;
            source.priority = priority;
            source.minDistance = law.MinDistance;
            source.maxDistance = law.MaxDistance;
            source.rolloffMode = AudioRolloffMode.Custom;
            source.SetCustomCurve(AudioSourceCurveType.CustomRolloff, Rolloff(law));
            AudioMixerGroup group = ResolveSfxGroup();
            if (group != null)
                source.outputAudioMixerGroup = group;
        }

        /// <summary><see cref="Configure"/> plus the looping flatline a speaker filter reads into.</summary>
        internal static void ConfigureFlatline(AudioSource source, CctvSpeakerRolloff law, int priority)
        {
            Configure(source, law, priority);
            source.loop = true;
            source.clip = Flatline();
        }

        internal static AudioClip Flatline()
        {
            if (_flatline != null)
                return _flatline;

            int rate = AudioSettings.outputSampleRate > 0 ? AudioSettings.outputSampleRate : 48000;
            var ones = new float[FlatlineSamples];
            for (int i = 0; i < ones.Length; i++)
                ones[i] = 1f;
            _flatline = AudioClip.Create(FlatlineName, FlatlineSamples, 1, rate, false);
            _flatline.SetData(ones, 0);
            _flatline.hideFlags = HideFlags.HideAndDontSave;
            return _flatline;
        }

        internal static AnimationCurve Rolloff(CctvSpeakerRolloff law)
        {
            if (Curves.TryGetValue(law, out AnimationCurve cached))
                return cached;

            float[] distances = law.KeyDistances;
            float max = law.MaxDistance;
            var keys = new Keyframe[distances.Length + 1];
            keys[0] = new Keyframe(0f, 1f, 0f, 0f);
            for (int i = 0; i < distances.Length; i++)
            {
                float d = distances[i];
                float slope = law.Slope(d) * max;
                float inTangent = i == 0 ? 0f : slope;
                float outTangent = i == distances.Length - 1 ? 0f : slope;
                keys[i + 1] = new Keyframe(d / max, law.Gain(d), inTangent, outTangent);
            }
            var curve = new AnimationCurve(keys);
            Curves[law] = curve;
            return curve;
        }

        // Same lookup as SecurityDroneAssets.ResolveWorldMixerGroup (private there).
        internal static AudioMixerGroup ResolveSfxGroup()
        {
            if (_sfxGroup != null)
                return _sfxGroup;

            SoundManager sound = SoundManager.Instance;
            if (sound == null || sound.diageticMixer == null)
                return null;
            AudioMixerGroup[] groups = sound.diageticMixer.FindMatchingGroups("SFX");
            if (groups == null || groups.Length == 0)
                groups = sound.diageticMixer.FindMatchingGroups("Master");
            if (groups != null && groups.Length > 0)
                _sfxGroup = groups[0];
            return _sfxGroup;
        }
    }
}
