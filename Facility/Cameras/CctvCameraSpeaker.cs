using System.Collections.Generic;
using System.Threading;
using UnityEngine;
using UnityEngine.Audio;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>
    /// #1741 X4: one PA loudspeaker, on a facility camera head or the physical mainframe. A 3D source
    /// loops a shared 1.0 flatline clip, and Unity applies the source's volume, distance rolloff, pan
    /// and upmix to it before any filter runs; <see cref="OnAudioFilterRead"/> multiplies the filtered
    /// PA voice from the published <see cref="CctvPaSession"/> into that already spatialised block,
    /// read with this speaker's own cursor, so each channel keeps its gain like any world sound.
    /// While live it outputs to the operator's voice mixer group, so the listener's per-player volume
    /// and mute apply. The component is disabled and its source stopped unless another player's PA
    /// is live.
    /// </summary>
    internal sealed class CctvCameraSpeaker : MonoBehaviour
    {
        private const string ObjectName = "LethalCCTV_PaSpeaker";
        private const string FlatlineName = "LethalCCTV_PaFlatline";
        private const int FlatlineSamples = 4096;
        private const float MinDistance = 1.5f;
        private const float MaxDistance = 20f;
        private const int SourcePriority = 100;
        private const float SpeakerGain = 1f;

        private static readonly List<CctvCameraSpeaker> Registered = new List<CctvCameraSpeaker>();
        private static AnimationCurve _rolloff;
        private static AudioClip _flatline;
        private static AudioMixerGroup _sfxGroup;

        private AudioSource _source;
        // Audio thread only, except OnEnable clearing the session so the next block resyncs.
        private CctvPaSession _readSession;
        private long _cursor = CctvPaRingBuffer.Unsynced;
        private int _renderCalls;

        internal static int Count => Registered.Count;

        /// <summary>Adds a speaker on its own child object (a filter applies to every AudioSource on
        /// its GameObject, so it never shares one with the host's sounds).</summary>
        internal static CctvCameraSpeaker AttachTo(Transform host)
        {
            if (host == null) return null;
            var speakerObject = new GameObject(ObjectName);
            speakerObject.transform.SetParent(host, worldPositionStays: false);
            speakerObject.transform.localPosition = Vector3.zero;
            speakerObject.transform.localRotation = Quaternion.identity;
            Configure(speakerObject.AddComponent<AudioSource>());
            return speakerObject.AddComponent<CctvCameraSpeaker>();
        }

        /// <summary><paramref name="voiceGroup"/> is the operator's voice mixer group (null falls
        /// back to the SFX group); it is applied before a speaker starts.</summary>
        internal static void SetAllLive(bool live, AudioMixerGroup voiceGroup)
        {
            for (int i = Registered.Count - 1; i >= 0; i--)
            {
                CctvCameraSpeaker speaker = Registered[i];
                if (speaker == null)
                {
                    Registered.RemoveAt(i);
                    continue;
                }
                if (live)
                    speaker.RouteTo(voiceGroup);
                speaker.enabled = live;
            }
        }

        /// <summary>Speakers whose filter ran since the last call; resets their counters.</summary>
        internal static int TakeRendering()
        {
            int rendering = 0;
            for (int i = 0; i < Registered.Count; i++)
            {
                CctvCameraSpeaker speaker = Registered[i];
                if (speaker != null && Interlocked.Exchange(ref speaker._renderCalls, 0) > 0)
                    rendering++;
            }
            return rendering;
        }

        private void Awake()
        {
            _source = GetComponent<AudioSource>();
            Registered.Add(this);
            // A speaker built while the PA is live (a camera prop staged mid-transmission) joins it.
            bool live = CctvIntercomPa.SpeakersShouldPlay;
            if (live)
                RouteTo(CctvIntercomPa.SpeakerVoiceGroup);
            enabled = live;
        }

        private void OnEnable()
        {
            _readSession = null;
            if (_source != null && !_source.isPlaying)
                _source.Play();
        }

        private void OnDisable()
        {
            if (_source != null)
                _source.Stop();
        }

        private void OnDestroy()
        {
            Registered.Remove(this);
        }

        // Audio thread: no Unity API. The session is read once; its ring is the only state touched.
        private void OnAudioFilterRead(float[] data, int channels)
        {
            CctvPaSession session = CctvIntercomPa.Session;
            CctvPaSession.Read(session, ref _readSession, ref _cursor, data, channels, SpeakerGain);
            if (session != null)
                Interlocked.Increment(ref _renderCalls);
        }

        private void RouteTo(AudioMixerGroup voiceGroup)
        {
            if (_source == null)
                return;
            AudioMixerGroup group = voiceGroup != null ? voiceGroup : ResolveSfxGroup();
            if (group != null)
                _source.outputAudioMixerGroup = group;
        }

        private static void Configure(AudioSource source)
        {
            source.playOnAwake = false;
            source.loop = true;
            source.clip = Flatline();
            source.volume = 1f;
            source.spatialBlend = 1f;
            source.dopplerLevel = 0f;
            source.priority = SourcePriority;
            source.minDistance = MinDistance;
            source.maxDistance = MaxDistance;
            // Custom so the voice reaches silence at MaxDistance: Logarithmic stops attenuating there
            // and every speaker would leak about -22 dB across the whole map.
            source.rolloffMode = AudioRolloffMode.Custom;
            source.SetCustomCurve(AudioSourceCurveType.CustomRolloff, Rolloff());
            AudioMixerGroup group = ResolveSfxGroup();
            if (group != null)
                source.outputAudioMixerGroup = group;
        }

        private static AudioClip Flatline()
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

        // Key times are distance / maxDistance. Full level to MinDistance, then inverse distance
        // (Unity's logarithmic law) tapered to exactly zero at MaxDistance.
        private static AnimationCurve Rolloff()
        {
            if (_rolloff != null)
                return _rolloff;

            float[] distances = { 1.5f, 2f, 3f, 4f, 5f, 6.5f, 8f, 10f, 12.5f, 15f, 17.5f, 20f };
            var keys = new Keyframe[distances.Length + 1];
            keys[0] = new Keyframe(0f, 1f, 0f, 0f);
            for (int i = 0; i < distances.Length; i++)
            {
                float d = distances[i];
                float slope = RolloffSlope(d) * MaxDistance;
                float inTangent = i == 0 ? 0f : slope;
                float outTangent = i == distances.Length - 1 ? 0f : slope;
                keys[i + 1] = new Keyframe(d / MaxDistance, RolloffGain(d), inTangent, outTangent);
            }
            _rolloff = new AnimationCurve(keys);
            return _rolloff;
        }

        private static float RolloffGain(float distance)
        {
            if (distance <= MinDistance) return 1f;
            if (distance >= MaxDistance) return 0f;
            float taper = (distance - MinDistance) / (MaxDistance - MinDistance);
            return MinDistance / distance * (1f - taper * taper);
        }

        // d(gain)/d(distance); the knee at MinDistance takes the inverse-distance side.
        private static float RolloffSlope(float distance)
        {
            float span = MaxDistance - MinDistance;
            float taper = (distance - MinDistance) / span;
            float inverse = MinDistance / distance;
            return -inverse / distance * (1f - taper * taper) + inverse * (-2f * taper / span);
        }

        // Same lookup as SecurityDroneAssets.ResolveWorldMixerGroup (private there).
        private static AudioMixerGroup ResolveSfxGroup()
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
