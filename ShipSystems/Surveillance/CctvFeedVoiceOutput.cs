using UnityEngine;
using UnityEngine.Audio;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// One captured voice on the station speaker, on its own child object: a looping 3D flatline
    /// with the feed speaker law, this filter multiplying the voice's ring into Unity's spatialised
    /// block, then the speaker's band filters. While bound it outputs to that player's voice mixer
    /// group, so each listener's per-player volume, mute and pitch apply; the object is inactive
    /// (source stopped) while unbound.
    /// </summary>
    internal sealed class CctvFeedVoiceOutput : MonoBehaviour
    {
        private const string ObjectName = "LethalCCTV_FeedVoice";

        private AudioSource _source;
        private volatile CctvFeedVoiceTap _tap;
        private volatile float _gain;
        // Audio thread only.
        private CctvFeedVoiceTap _seen;
        private long _cursor = CctvPaRingBuffer.Unsynced;

        internal static CctvFeedVoiceOutput Create(Transform parent, int sourcePriority)
        {
            var voiceObject = new GameObject(ObjectName);
            voiceObject.SetActive(false);
            voiceObject.transform.SetParent(parent, worldPositionStays: false);
            AudioSource source = voiceObject.AddComponent<AudioSource>();
            CctvSpeakerAudio.ConfigureFlatline(source, CctvFeedSoundPolicy.SpeakerLaw, sourcePriority);
            CctvFeedVoiceOutput output = voiceObject.AddComponent<CctvFeedVoiceOutput>();
            output._source = source;
            CctvFeedSound.AddSpeakerFilters(voiceObject);
            return output;
        }

        internal float Gain
        {
            set => _gain = value;
        }

        internal void Bind(CctvFeedVoiceTap tap, AudioMixerGroup voiceGroup)
        {
            _gain = 0f;
            _tap = tap;
            AudioMixerGroup group = voiceGroup != null ? voiceGroup : CctvSpeakerAudio.ResolveSfxGroup();
            if (group != null)
                _source.outputAudioMixerGroup = group;
            gameObject.SetActive(true);
        }

        internal void Unbind()
        {
            _tap = null;
            _gain = 0f;
            gameObject.SetActive(false);
        }

        private void OnEnable()
        {
            if (_source != null && !_source.isPlaying)
                _source.Play();
        }

        private void OnDisable()
        {
            if (_source != null)
                _source.Stop();
        }

        // Audio thread: no Unity API. The tap is read once; its ring is the only state touched.
        private void OnAudioFilterRead(float[] data, int channels)
        {
            CctvFeedVoiceTap.Read(_tap, ref _seen, ref _cursor, data, channels, _gain);
        }
    }
}
