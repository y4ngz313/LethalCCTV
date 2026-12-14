using System;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>Why the feed sound is off on this client; <see cref="None"/> means it runs.</summary>
    internal enum CctvFeedSoundBlock
    {
        None,
        NoCctvMode,
        NoOperator,
        Muted,
        NoSpeaker,
        ListenerFar,
        NoEar,
    }

    /// <summary>
    /// The feed sound's numbers and decisions, Unity-free: when the station speaker plays, which
    /// voices and enemy sources the camera ear captures, how loud each one is at the ear, when a
    /// remote voice is forced 2D and muted here so its filter keeps running, and the station
    /// speaker's distance law. <see cref="CctvFeedSound"/> applies them on the main thread.
    /// </summary>
    internal static class CctvFeedSoundPolicy
    {
        /// <summary>The listener's own Feed Audio Volume: a gain on the station speaker, 0 silent, 2 twice as loud.</summary>
        internal const float DefaultVolume = 1f;
        internal const float MinVolume = 0f;
        internal const float MaxVolume = 2f;
        internal const float VolumeRefreshSeconds = 1f;

        /// <summary>Nothing farther than this from the camera ear is captured.</summary>
        internal const float EarRange = 30f;
        /// <summary>A running feed, a captured voice or a tracked source is kept this much past
        /// its edge (listener reach, ear range), so standing on an edge does not flip it every
        /// selection; a kept source fades out over that band.</summary>
        internal const float EdgeBand = 1f;
        internal const int MaxVoices = 4;
        internal const int MaxEnemySources = 16;
        internal const float SelectionSeconds = 0.1f;
        internal const float OcclusionSeconds = 0.25f;

        /// <summary>Vanilla OccludeAudio's rule: a Room-layer wall between the ear and the source.</summary>
        internal const int OcclusionMask = 256;
        internal const float OccludedGain = 0.35f;

        /// <summary>A captured voice is let go only this far back inside its max distance, so a
        /// player walking along the edge does not flip it every selection.</summary>
        internal const float DirectVoiceReleaseMargin = 1f;
        /// <summary>Filter callbacks a released voice stays muted after its restore: Unity applies
        /// the restored 3D blend on a later audio update, and one 2D block must never get through.</summary>
        internal const int RestoreMuteBlocks = 3;
        /// <summary>A released tap is unpublished after this even when its voice made no callback
        /// (Unity virtualised the restored 3D voice, which is then silent here anyway).</summary>
        internal const float ReleaseTimeoutSeconds = 1f;

        /// <summary>A Play() clip counts as playing while its playhead moved this recently;
        /// a source that only plays one-shots keeps its old clip and a still playhead.</summary>
        internal const float LoopPlayheadGraceSeconds = 0.15f;

        internal const int OneShotPoolSize = 8;
        /// <summary>Below the gameplay sources' default 128, so the feed never pushes a threat near
        /// the player into a virtual voice when Unity runs out of real ones.</summary>
        internal const int SourcePriority = 160;
        internal const float SpeakerMinDistance = 8f;
        internal const float SpeakerMaxDistance = 26f;
        internal const float HighPassCutoffHz = 250f;
        internal const float LowPassCutoffHz = 5000f;
        internal const float FilterResonanceQ = 1f;
        internal const float ReconLogSeconds = 5f;

        /// <summary>The station speaker: full level to 8 m, silent from 26 m.</summary>
        internal static readonly CctvSpeakerRolloff SpeakerLaw = new CctvSpeakerRolloff(
            SpeakerMinDistance,
            SpeakerMaxDistance,
            new[] { 8f, 9f, 10f, 11.5f, 13f, 15f, 17f, 19f, 21f, 23f, 24.5f, 26f });

        /// <summary>The feed sound plays when CCTV is up on the wall, someone (this player or
        /// another) operates the station, the speaker exists, this client's listener is inside the
        /// speaker's reach, the volume is above 0 and the viewed feed has an ear. Whether the
        /// operator is local makes no difference: he hears the speaker like anyone beside him.</summary>
        internal static CctvFeedSoundBlock Evaluate(
            bool cctvModeActive,
            bool localFocused,
            bool remoteOperator,
            bool speakerExists,
            float listenerDistance,
            float volume,
            bool hasEar,
            bool running)
        {
            if (!cctvModeActive) return CctvFeedSoundBlock.NoCctvMode;
            if (!localFocused && !remoteOperator) return CctvFeedSoundBlock.NoOperator;
            if (!(volume > 0f)) return CctvFeedSoundBlock.Muted;
            if (!speakerExists) return CctvFeedSoundBlock.NoSpeaker;
            if (!ListenerInReach(listenerDistance, running)) return CctvFeedSoundBlock.ListenerFar;
            if (!hasEar) return CctvFeedSoundBlock.NoEar;
            return CctvFeedSoundBlock.None;
        }

        /// <summary>The listener is inside the speaker's reach; a running feed keeps
        /// <see cref="EdgeBand"/> more.</summary>
        internal static bool ListenerInReach(float listenerDistance, bool running)
        {
            return listenerDistance < SpeakerLaw.MaxDistance + (running ? EdgeBand : 0f);
        }

        /// <summary>Another living, controlled player with a voice playback, outside the ship,
        /// within ear range (<see cref="EdgeBand"/> more when already captured) and not already
        /// heard directly by this client. The live intercom operator already plays from every
        /// camera speaker.</summary>
        internal static bool IsVoiceCandidate(
            bool isLocal,
            bool isControlled,
            bool isDead,
            bool isIntercomOperator,
            bool hasPlayback,
            bool insideShip,
            float earDistance,
            bool heardDirectly,
            bool captured)
        {
            return !isLocal && isControlled && !isDead && !isIntercomOperator && hasPlayback
                && !insideShip && InEarRange(earDistance, captured) && !heardDirectly;
        }

        internal static bool InEarRange(float earDistance, bool kept)
        {
            return earDistance <= EarRange + (kept ? EdgeBand : 0f);
        }

        /// <summary>This client already hears the voice without the speaker: vanilla made it 2D
        /// (walkie) or it is 3D within its max distance of this client's listener. A replay would
        /// double it. A captured voice is held until it is <see cref="DirectVoiceReleaseMargin"/>
        /// back inside its range. Every captured voice is beyond its range, so Unity would stop
        /// its filter: it is forced 2D and muted here so the tap keeps running.</summary>
        internal static bool IsVoiceHeardDirectly(bool vanillaTwoD, float listenerDistance, float maxDistance, bool captured)
        {
            if (vanillaTwoD) return true;
            float edge = captured ? maxDistance - DirectVoiceReleaseMargin : maxDistance;
            return listenerDistance <= edge;
        }

        /// <summary>A 3D enemy source outside the ship, within ear range (<see cref="EdgeBand"/>
        /// more when already tracked), and nearer the ear than this client's listener (otherwise
        /// the listener already hears it at least as loud). A 2D source is heard directly by
        /// everyone and an intercom speaker is never captured.</summary>
        internal static bool IsEnemySourceCandidate(
            float spatialBlend,
            bool hasCameraSpeaker,
            bool insideShip,
            float earDistance,
            float listenerDistance,
            bool tracked)
        {
            return spatialBlend > 0f && !hasCameraSpeaker && !insideShip && InEarRange(earDistance, tracked)
                && earDistance < listenerDistance;
        }

        /// <summary>Unity's Logarithmic rolloff: full level to <paramref name="minDistance"/>, then
        /// minDistance / distance, held at its <paramref name="maxDistance"/> value beyond it.</summary>
        internal static float LogarithmicFalloff(float distance, float minDistance, float maxDistance)
        {
            if (minDistance <= 0f) return 0f;
            float d = Math.Min(distance, Math.Max(maxDistance, minDistance));
            return Math.Min(1f, minDistance / Math.Max(d, minDistance));
        }

        /// <summary>Unity's Linear rolloff: full level to <paramref name="minDistance"/>, then a
        /// straight line to 0 at <paramref name="maxDistance"/>.</summary>
        internal static float LinearFalloff(float distance, float minDistance, float maxDistance)
        {
            if (distance <= minDistance) return 1f;
            if (distance >= maxDistance) return 0f;
            return 1f - (distance - minDistance) / (maxDistance - minDistance);
        }

        /// <summary>What a player standing at the camera would hear of a source, times this
        /// listener's Feed Audio Volume; faded to 0 across the <see cref="EdgeBand"/> past
        /// <see cref="EarRange"/>.</summary>
        internal static float Gain(float sourceVolume, float falloff, bool occluded, float feedVolume, float earDistance)
        {
            if (!(earDistance < EarRange + EdgeBand)) return 0f;
            float gain = sourceVolume * falloff * feedVolume;
            if (earDistance > EarRange)
                gain *= (EarRange + EdgeBand - earDistance) / EdgeBand;
            return occluded ? gain * OccludedGain : gain;
        }

        internal static bool IsMainClipPlaying(bool isPlaying, bool hasClip, float secondsSincePlayheadMoved)
        {
            return isPlaying && hasClip && secondsSincePlayheadMoved < LoopPlayheadGraceSeconds;
        }

        /// <summary>Keeps <paramref name="ids"/>[0..count) ordered nearest first, at most the
        /// arrays' length. False when the list is full and every kept entry is nearer.</summary>
        internal static bool InsertNearest(float[] distances, int[] ids, ref int count, float distance, int id)
        {
            int capacity = Math.Min(distances.Length, ids.Length);
            int at = count;
            while (at > 0 && distances[at - 1] > distance)
                at--;
            if (at >= capacity)
                return false;
            int last = count < capacity ? count : capacity - 1;
            for (int i = last; i > at; i--)
            {
                distances[i] = distances[i - 1];
                ids[i] = ids[i - 1];
            }
            distances[at] = distance;
            ids[at] = id;
            if (count < capacity)
                count++;
            return true;
        }
    }
}
