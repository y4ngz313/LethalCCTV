namespace Y4NGZCompany.Facility.Security.Drone
{
    /// <summary>The drone's event beeps: the host's spotted rule and every peer's hit-beep delay and edge rule. Free of Unity.</summary>
    internal sealed class SecurityDroneChirps
    {
        internal const float SpottedGapSeconds = 3f;
        // After the metal hit (cctv_camera_hit.wav, 0.69 s).
        internal const float HitBeepDelaySeconds = 0.3f;

        private bool _wasChasing;
        private ulong _lastTarget = ulong.MaxValue;
        private float _spottedAt = float.NegativeInfinity;
        private bool _hitPending;
        private float _hitElapsed;

        /// <summary>
        /// Host, end of every AI interval: true when a chase starts (not chasing at the last call, or chasing a different target than
        /// then), at most once per <see cref="SpottedGapSeconds"/>. Remembers chasing and target for the next call.
        /// </summary>
        internal bool ServerSpotted(bool chasing, ulong target, float now)
        {
            bool starts = chasing && (!_wasChasing || target != _lastTarget);
            _wasChasing = chasing;
            _lastTarget = target;
            if (!starts || now - _spottedAt < SpottedGapSeconds)
                return false;
            _spottedAt = now;
            return true;
        }

        /// <summary>Every peer: a replicated flag turned true on a live drone (look-around start: lost beep; flinch start: hit beep).</summary>
        internal static bool Starts(bool previous, bool current, bool dead) => !previous && current && !dead;

        /// <summary>Every peer: a non-lethal hit queues the hit beep <see cref="HitBeepDelaySeconds"/> later; another hit restarts the wait.</summary>
        internal void Hit()
        {
            _hitPending = true;
            _hitElapsed = 0f;
        }

        /// <summary>True once when the queued hit beep is due; a dead drone drops it.</summary>
        internal bool TickHitBeep(float dt, bool dead)
        {
            if (!_hitPending)
                return false;
            if (dead)
            {
                _hitPending = false;
                return false;
            }
            if (dt > 0f)
                _hitElapsed += dt;
            if (_hitElapsed < HitBeepDelaySeconds)
                return false;
            _hitPending = false;
            return true;
        }

        /// <summary>Drops a queued hit beep.</summary>
        internal void Clear()
        {
            _hitPending = false;
            _hitElapsed = 0f;
        }
    }
}
