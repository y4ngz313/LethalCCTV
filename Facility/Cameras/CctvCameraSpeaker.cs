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
        private const int SourcePriority = 100;

        private static readonly List<CctvCameraSpeaker> Registered = new List<CctvCameraSpeaker>();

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
            CctvSpeakerAudio.ConfigureFlatline(speakerObject.AddComponent<AudioSource>(), CctvSpeakerRolloff.Intercom, SourcePriority);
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
            CctvPaSession.Read(session, ref _readSession, ref _cursor, data, channels, CctvIntercomPa.SpeakerGain);
            if (session != null)
                Interlocked.Increment(ref _renderCalls);
        }

        private void RouteTo(AudioMixerGroup voiceGroup)
        {
            if (_source == null)
                return;
            AudioMixerGroup group = voiceGroup != null ? voiceGroup : CctvSpeakerAudio.ResolveSfxGroup();
            if (group != null)
                _source.outputAudioMixerGroup = group;
        }
    }
}
