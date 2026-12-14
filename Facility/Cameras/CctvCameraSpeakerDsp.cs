using System;
using System.Threading;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>
    /// #1741 X4: the PA voice colour, applied once on the audio thread to the operator's mono voice
    /// before it reaches the camera speakers. RBJ biquad high-pass and low-pass (telephone band),
    /// a tanh soft clip, one feed-forward slap echo, then makeup gain into a peak limiter so speech
    /// peaks near full scale and never above <see cref="LimiterCeiling"/>. Filter state and echo
    /// samples under <see cref="FlushBelow"/> are flushed to 0, so a silent tail settles to exact
    /// zero instead of running through subnormal values. No allocation after construction; one
    /// filter per <see cref="CctvPaSession"/>, never reset while a callback may hold it.
    /// </summary>
    internal sealed class CctvPaFilter
    {
        internal const double HighPassHz = 300.0;
        internal const double LowPassHz = 3400.0;
        internal const double Q = 0.7071;
        internal const float Drive = 1.6f;
        internal const double EchoDelaySeconds = 0.040;
        internal const float EchoGain = 0.316f;
        // +12 dB: a decoded voice peaking at 0.25 reaches the ceiling.
        internal const float MakeupGain = 4f;
        // -1 dBFS. The limiter attacks within the sample, so no output sample exceeds it.
        internal const float LimiterCeiling = 0.89f;
        internal const double LimiterReleaseSeconds = 0.080;
        // Far below audible and far above the smallest normal float and double.
        internal const double FlushBelow = 1e-15;

        private readonly Biquad _highPass;
        private readonly Biquad _lowPass;
        private readonly float[] _echo;
        private readonly float _release;
        private int _echoIndex;
        private float _limiterGain = 1f;

        internal CctvPaFilter(int sampleRate)
        {
            if (sampleRate <= 0) throw new ArgumentOutOfRangeException(nameof(sampleRate));
            _highPass = Biquad.HighPass(sampleRate, HighPassHz, Q);
            _lowPass = Biquad.LowPass(sampleRate, LowPassHz, Q);
            _echo = new float[Math.Max(1, (int)Math.Round(EchoDelaySeconds * sampleRate))];
            _release = (float)(1.0 - Math.Exp(-1.0 / (LimiterReleaseSeconds * sampleRate)));
        }

        internal void Process(float[] buf, int count)
        {
            if (buf == null) return;
            if (count > buf.Length) count = buf.Length;
            float[] echo = _echo;
            int index = _echoIndex;
            float limiterGain = _limiterGain;
            for (int i = 0; i < count; i++)
            {
                double band = _lowPass.Step(_highPass.Step(buf[i]));
                float clipped = (float)Flush(Math.Tanh(Drive * band) / Drive);
                float delayed = echo[index];
                echo[index] = clipped;
                if (++index == echo.Length) index = 0;

                float boosted = (clipped + EchoGain * delayed) * MakeupGain;
                float magnitude = boosted < 0f ? -boosted : boosted;
                float target = magnitude > LimiterCeiling ? LimiterCeiling / magnitude : 1f;
                // Instant attack, exponential release: the gain never sits above this sample's target.
                limiterGain = target < limiterGain ? target : limiterGain + (target - limiterGain) * _release;
                buf[i] = boosted * limiterGain;
            }
            _echoIndex = index;
            _limiterGain = limiterGain;
        }

        private static double Flush(double value)
        {
            return value < FlushBelow && value > -FlushBelow ? 0.0 : value;
        }

        private sealed class Biquad
        {
            private readonly double _b0, _b1, _b2, _a1, _a2;
            private double _x1, _x2, _y1, _y2;

            private Biquad(double b0, double b1, double b2, double a0, double a1, double a2)
            {
                _b0 = b0 / a0;
                _b1 = b1 / a0;
                _b2 = b2 / a0;
                _a1 = a1 / a0;
                _a2 = a2 / a0;
            }

            internal static Biquad HighPass(int sampleRate, double hz, double q)
            {
                double w0 = 2.0 * Math.PI * hz / sampleRate;
                double cos = Math.Cos(w0);
                double alpha = Math.Sin(w0) / (2.0 * q);
                return new Biquad((1.0 + cos) / 2.0, -(1.0 + cos), (1.0 + cos) / 2.0, 1.0 + alpha, -2.0 * cos, 1.0 - alpha);
            }

            internal static Biquad LowPass(int sampleRate, double hz, double q)
            {
                double w0 = 2.0 * Math.PI * hz / sampleRate;
                double cos = Math.Cos(w0);
                double alpha = Math.Sin(w0) / (2.0 * q);
                return new Biquad((1.0 - cos) / 2.0, 1.0 - cos, (1.0 - cos) / 2.0, 1.0 + alpha, -2.0 * cos, 1.0 - alpha);
            }

            internal double Step(double x)
            {
                x = Flush(x);
                double y = Flush(_b0 * x + _b1 * _x1 + _b2 * _x2 - _a1 * _y1 - _a2 * _y2);
                _x2 = _x1;
                _x1 = x;
                _y2 = _y1;
                _y1 = y;
                return y;
            }
        }
    }

    /// <summary>
    /// #1741 X4: the filtered PA voice, written once by the Dissonance tap and read by every camera
    /// speaker with its own cursor. One writer publishes its absolute write index with
    /// <see cref="Volatile"/>; readers never block it. A reader that is unsynced, overrun, ahead
    /// of the writer or more than four blocks behind it (a speaker Unity virtualised for a moment)
    /// resyncs <c>min(2*frames, capacity - frames)</c> behind the writer, so every speaker plays in
    /// step and stays inside retained history; a block over half the capacity cannot, and reads as
    /// silence. A reader that catches up outputs silence for the rest of its block and never
    /// passes the writer.
    /// </summary>
    internal sealed class CctvPaRingBuffer
    {
        /// <summary>The cursor of a reader that has not read yet.</summary>
        internal const long Unsynced = long.MinValue;

        private readonly float[] _samples;
        private readonly long _mask;
        private long _write;

        internal CctvPaRingBuffer(int capacityPow2 = 16384)
        {
            if (capacityPow2 <= 0 || (capacityPow2 & (capacityPow2 - 1)) != 0)
                throw new ArgumentException("Capacity must be a positive power of two.", nameof(capacityPow2));
            _samples = new float[capacityPow2];
            _mask = capacityPow2 - 1;
        }

        internal int Capacity => _samples.Length;

        internal long WriteIndex => Volatile.Read(ref _write);

        internal void Write(float[] mono, int count)
        {
            if (mono == null) return;
            if (count > mono.Length) count = mono.Length;
            long write = _write;
            for (int i = 0; i < count; i++)
                _samples[(write + i) & _mask] = mono[i];
            Volatile.Write(ref _write, write + count);
        }

        /// <summary>Multiplies the next block into every channel of <paramref name="interleaved"/>:
        /// Unity hands a speaker its looping 1.0 flatline already shaped by the source's volume,
        /// distance rolloff, pan and upmix, so each channel keeps that gain. Frames with no voice
        /// (before the first write, past the writer, an oversized block) are written 0.</summary>
        internal void Read(ref long cursor, float[] interleaved, int channels, float gain)
        {
            if (interleaved == null || channels <= 0) return;
            int frames = interleaved.Length / channels;
            int capacity = _samples.Length;
            long write = Volatile.Read(ref _write);
            if (frames > capacity / 2)
            {
                // No resync point keeps a block this large clear of the slots the writer reuses.
                Array.Clear(interleaved, 0, interleaved.Length);
                cursor = write;
                return;
            }
            // The tap and the speakers run in either order each mix, so a speaker in step trails by
            // 0..2 blocks; one further back missed callbacks and would stay late until a pause.
            if (cursor == Unsynced || cursor > write || write - cursor > Math.Min(4L * frames, capacity - frames))
                cursor = write - Math.Min(2L * frames, capacity - frames);

            long start = cursor;
            long available = write - start;
            int count = available >= frames ? frames : (int)available;
            int at = 0;
            for (int i = 0; i < count; i++)
            {
                long position = start + i;
                if (position < 0)
                {
                    // Before the first write there is no voice yet, only silence.
                    for (int c = 0; c < channels; c++)
                        interleaved[at++] = 0f;
                    continue;
                }
                float sample = _samples[position & _mask] * gain;
                for (int c = 0; c < channels; c++)
                    interleaved[at++] *= sample;
            }
            if (at < interleaved.Length)
                Array.Clear(interleaved, at, interleaved.Length - at);
            cursor = start + count;
        }
    }

    /// <summary>
    /// #1741 X4: one PA transmission's audio state (filter, ring, scratch, tap target, sample rate),
    /// built on the main thread and published whole with one volatile write. The tap and every
    /// speaker read the published reference once per callback and touch only that session's
    /// objects, so a restart, a rate change or a new tap target publishes a fresh session instead
    /// of resetting objects an in-flight callback still holds; a reader that sees a different
    /// session than last time resyncs its cursor.
    /// </summary>
    internal sealed class CctvPaSession
    {
        /// <summary>Above every DSP buffer preset; a larger block is processed in chunks.</summary>
        internal const int MinScratchFrames = 8192;
        internal const int RingCapacity = 16384;

        internal readonly int SampleRate;
        internal readonly object TapTarget;
        internal readonly CctvPaRingBuffer Ring;
        private readonly CctvPaFilter _filter;
        private readonly float[] _scratch;

        internal CctvPaSession(int sampleRate, object tapTarget, int blockFrames)
        {
            SampleRate = sampleRate;
            TapTarget = tapTarget;
            _filter = new CctvPaFilter(sampleRate);
            _scratch = new float[Math.Max(MinScratchFrames, blockFrames)];
            Ring = new CctvPaRingBuffer(RingCapacity);
        }

        /// <summary>Audio thread (the tap): downmix, filter once and publish to the ring, then zero
        /// <paramref name="data"/> so the direct voice is muted. A block larger than the scratch is
        /// processed in scratch-sized chunks; nothing allocates. Returns the frames captured.</summary>
        internal int Capture(float[] data, int channels, out float peak)
        {
            peak = 0f;
            if (data == null || channels <= 0)
                return 0;

            int frames = data.Length / channels;
            float[] mono = _scratch;
            float scale = 1f / channels;
            int at = 0;
            for (int done = 0; done < frames;)
            {
                int chunk = Math.Min(mono.Length, frames - done);
                for (int f = 0; f < chunk; f++)
                {
                    float sum = 0f;
                    for (int c = 0; c < channels; c++)
                        sum += data[at++];
                    float sample = sum * scale;
                    mono[f] = sample;
                    float magnitude = sample < 0f ? -sample : sample;
                    if (magnitude > peak)
                        peak = magnitude;
                }
                _filter.Process(mono, chunk);
                Ring.Write(mono, chunk);
                done += chunk;
            }
            Array.Clear(data, 0, data.Length);
            return frames;
        }

        /// <summary>Audio thread (a speaker): multiplies the next block from <paramref name="current"/>,
        /// read once by the caller, into Unity's spatialised flatline block. A reader whose
        /// <paramref name="seen"/> session differs resyncs; no session writes 0.</summary>
        internal static void Read(CctvPaSession current, ref CctvPaSession seen, ref long cursor, float[] interleaved, int channels, float gain)
        {
            if (interleaved == null)
                return;
            if (current == null)
            {
                seen = null;
                Array.Clear(interleaved, 0, interleaved.Length);
                return;
            }
            if (!ReferenceEquals(current, seen))
            {
                seen = current;
                cursor = CctvPaRingBuffer.Unsynced;
            }
            current.Ring.Read(ref cursor, interleaved, channels, gain);
        }
    }

    /// <summary>
    /// One feed-sound binding of a player's Dissonance playback: the raw mono voice the tap copies
    /// out of Dissonance's scratch block each callback, and whether this client mutes the direct
    /// voice. A new tap mutes from its first callback. Built on the main thread per binding (player
    /// and playback component) and published whole; a rebinding builds a fresh tap instead of
    /// resetting one a callback may hold.
    /// </summary>
    internal sealed class CctvFeedVoiceTap
    {
        internal const int RingCapacity = 16384;

        internal readonly object Target;
        internal readonly CctvPaRingBuffer Ring = new CctvPaRingBuffer(RingCapacity);
        private volatile bool _muteDirect = true;
        private volatile int _muteBlocks;
        // Audio thread only.
        private bool _primed;

        internal CctvFeedVoiceTap(object target)
        {
            Target = target;
        }

        /// <summary>Main thread: stop muting after <paramref name="blocks"/> more filter callbacks
        /// (0 at once). A restored voice's 3D blend reaches the mixer only on a later audio update,
        /// so the blocks counted here, not frames, cover it.</summary>
        internal void ReleaseMute(int blocks)
        {
            _muteBlocks = blocks > 0 ? blocks : 0;
            _muteDirect = false;
        }

        /// <summary>Muted blocks left after <see cref="ReleaseMute"/>; 0 once the voice plays directly.</summary>
        internal int MuteBlocksLeft => _muteDirect ? int.MaxValue : _muteBlocks;

        /// <summary>Audio thread, once per filter callback: whether this block of the direct
        /// voice is zeroed. Counts down the blocks <see cref="ReleaseMute"/> left.</summary>
        internal bool TakeMuteBlock()
        {
            if (_muteDirect)
                return true;
            int left = _muteBlocks;
            if (left <= 0)
                return false;
            _muteBlocks = left - 1;
            return true;
        }

        /// <summary>Audio thread: copies <paramref name="temp"/>[0..frames) into the ring, then
        /// clears that range, so a callback Dissonance answers without a session (it never writes
        /// the scratch then) reads as silence instead of replaying the last block. The first block
        /// after binding is written as silence: the scratch still holds an older decode. Returns the
        /// frames written.</summary>
        internal int Capture(float[] temp, int frames)
        {
            if (temp == null || frames <= 0)
                return 0;
            if (frames > temp.Length)
                frames = temp.Length;
            if (!_primed)
            {
                _primed = true;
                Array.Clear(temp, 0, frames);
            }
            Ring.Write(temp, frames);
            Array.Clear(temp, 0, frames);
            return frames;
        }

        /// <summary>Audio thread (a feed voice output): multiplies the next block of
        /// <paramref name="current"/>, read once by the caller, into Unity's spatialised flatline
        /// block. A reader whose <paramref name="seen"/> tap differs resyncs; no tap writes 0.</summary>
        internal static void Read(CctvFeedVoiceTap current, ref CctvFeedVoiceTap seen, ref long cursor, float[] interleaved, int channels, float gain)
        {
            if (interleaved == null)
                return;
            if (current == null)
            {
                seen = null;
                Array.Clear(interleaved, 0, interleaved.Length);
                return;
            }
            if (!ReferenceEquals(current, seen))
            {
                seen = current;
                cursor = CctvPaRingBuffer.Unsynced;
            }
            current.Ring.Read(ref cursor, interleaved, channels, gain);
        }
    }

    /// <summary>#1741 X4: which camera holders carry a PA speaker and when speakers play.</summary>
    internal static class CctvCameraSpeakerPolicy
    {
        /// <summary>The listener's own Intercom Volume: a gain on every speaker, 0 silent, 2 twice as loud.</summary>
        internal const float DefaultVolume = 1f;
        internal const float MinVolume = 0f;
        internal const float MaxVolume = 2f;

        /// <summary>Inside facility cameras only: never the EXT entrance feed, a ship hull feed or a
        /// dynamic (drone) feed.</summary>
        internal static bool IsEligible(bool isExteriorEntrance, bool isShipHull, bool isDynamic)
        {
            return !isExteriorEntrance && !isShipHull && !isDynamic;
        }

        /// <summary>Only a live PA from another player, and only when the voice tap is installed:
        /// the operator never hears himself, and without the tap there is nothing to play.</summary>
        internal static bool ShouldPlay(bool live, bool operatorIsLocal, bool tapInstalled)
        {
            return live && !operatorIsLocal && tapInstalled;
        }
    }

    /// <summary>
    /// The distance law of one loudspeaker, sampled into Unity's custom rolloff curve (key times
    /// are distance / <see cref="MaxDistance"/>): full level to <see cref="MinDistance"/>, then
    /// inverse distance (Unity's logarithmic law) tapered to exactly zero at
    /// <see cref="MaxDistance"/>, so the sound reaches silence there instead of leaking across the
    /// map. The intercom speakers use <see cref="Intercom"/>; the CCTV station's feed speaker
    /// uses <see cref="Y4NGZCompany.ShipSystems.Surveillance.CctvFeedSoundPolicy.SpeakerLaw"/>.
    /// </summary>
    internal sealed class CctvSpeakerRolloff
    {
        /// <summary>The intercom PA speakers on facility cameras and the mainframe: 3 m to 35 m.</summary>
        internal static readonly CctvSpeakerRolloff Intercom = new CctvSpeakerRolloff(
            3f,
            35f,
            new[] { 3f, 4f, 5f, 6.5f, 8f, 10f, 12.5f, 15f, 17.5f, 20f, 22.5f, 25f, 27.5f, 30f, 32.5f, 35f });

        internal readonly float MinDistance;
        internal readonly float MaxDistance;

        /// <summary>Curve keys in metres from <see cref="MinDistance"/> to <see cref="MaxDistance"/>,
        /// denser near the knee where the slope changes fastest.</summary>
        internal readonly float[] KeyDistances;

        internal CctvSpeakerRolloff(float minDistance, float maxDistance, float[] keyDistances)
        {
            MinDistance = minDistance;
            MaxDistance = maxDistance;
            KeyDistances = keyDistances;
        }

        internal float Gain(float distance)
        {
            if (distance <= MinDistance) return 1f;
            if (distance >= MaxDistance) return 0f;
            float taper = (distance - MinDistance) / (MaxDistance - MinDistance);
            return MinDistance / distance * (1f - taper * taper);
        }

        /// <summary>d(gain)/d(distance); the knee at <see cref="MinDistance"/> takes the inverse-distance side.</summary>
        internal float Slope(float distance)
        {
            float span = MaxDistance - MinDistance;
            float taper = (distance - MinDistance) / span;
            float inverse = MinDistance / distance;
            return -inverse / distance * (1f - taper * taper) + inverse * (-2f * taper / span);
        }
    }
}
