using System;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// Per-round security heat (#1741): 0-100, one tier per 25. A counted trip raises heat to the next
    /// tier boundary (up to the landing's cap) and opens a grace window in which no further trip counts.
    /// Heat starts falling only after a quiet delay, measured from the last trip rather than summed per
    /// tick, so a frame hitch never changes the result. UnityEngine-free so the regression harness runs it.
    /// </summary>
    public sealed class SecurityHeatModel
    {
        private const float HeatPerTier = 25f;
        private const float MaxHeat = 100f;

        private readonly float _graceSeconds;
        private readonly float _decayDelaySeconds;
        private readonly float _decayPerSecond;
        private bool _hasTripped;
        private float _lastTripAt;
        private float _heatAtLastTrip;

        public SecurityHeatModel(float graceSeconds, float decayDelaySeconds, float decayPerSecond)
        {
            _graceSeconds = NonNegative(graceSeconds);
            _decayDelaySeconds = NonNegative(decayDelaySeconds);
            _decayPerSecond = NonNegative(decayPerSecond);
        }

        public float Heat { get; private set; }

        public int Trips { get; private set; }

        public int HeatTier => (int)(Heat / HeatPerTier);

        /// <summary>A trip has happened and <paramref name="now"/> is still inside its grace window.</summary>
        public bool InGrace(float now)
        {
            return _hasTripped && now < _lastTripAt + _graceSeconds;
        }

        /// <summary>Seconds left in the grace window at <paramref name="now"/>; zero outside it.</summary>
        public float GraceRemaining(float now)
        {
            return InGrace(now) ? _lastTripAt + _graceSeconds - now : 0f;
        }

        /// <summary>
        /// Counts a trip at <paramref name="now"/> unless it falls inside the grace window. A counted
        /// trip sets heat to min(cap x 25, the current tier's floor + 25) and reports the resulting tier.
        /// </summary>
        public bool TryTrip(float now, int capTier, out int tier)
        {
            Tick(now);
            if (InGrace(now))
            {
                tier = HeatTier;
                return false;
            }

            float raised = (float)Math.Floor(Heat / HeatPerTier) * HeatPerTier + HeatPerTier;
            Heat = Math.Max(0f, Math.Min(MaxHeat, Math.Min(capTier * HeatPerTier, raised)));
            _heatAtLastTrip = Heat;
            _lastTripAt = now;
            _hasTripped = true;
            Trips++;
            tier = (int)(Heat / HeatPerTier);
            return true;
        }

        /// <summary>Applies decay up to <paramref name="now"/>: nothing until the quiet delay after the
        /// last trip has passed, then <c>decayPerSecond</c> for every second since, never below zero.</summary>
        public void Tick(float now)
        {
            if (!_hasTripped)
                return;

            float decayingFor = now - (_lastTripAt + _decayDelaySeconds);
            Heat = decayingFor > 0f
                ? Math.Max(0f, _heatAtLastTrip - _decayPerSecond * decayingFor)
                : _heatAtLastTrip;
        }

        /// <summary>SECURITY OFF: heat to zero for good; the trip count stays.</summary>
        public void Zero()
        {
            Heat = 0f;
            _heatAtLastTrip = 0f;
        }

        public void Reset()
        {
            Heat = 0f;
            Trips = 0;
            _hasTripped = false;
            _lastTripAt = 0f;
            _heatAtLastTrip = 0f;
        }

        private static float NonNegative(float value)
        {
            return float.IsNaN(value) || value < 0f ? 0f : value;
        }
    }
}
