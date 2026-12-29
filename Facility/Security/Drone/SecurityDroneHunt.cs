using System.Globalization;

namespace Y4NGZCompany.Facility.Security.Drone
{
    /// <summary>The host's drone states. Peers see only the chasing and looking-around flags.</summary>
    internal enum DroneState
    {
        Launching,
        Travelling,
        Chasing,
        Searching,
        LookingAround,
        Returning,
        Docking,
        Holding
    }

    /// <summary>Why a hunting drone flies home.</summary>
    internal enum DroneGiveUp
    {
        None,
        ShockLimit,
        JobTime,
        LostTarget,
        NoProgress
    }

    /// <summary>
    /// The host's hunt rules for one drone, free of Unity: whether the drone knows where its target is (sight with
    /// hysteresis and the security mark), the hunt state it moves to each AI interval, its job limit (shocks this
    /// dispatch and time since first contact) and whether it may start a charge. The drone measures distances, lines, the
    /// mark and arrival and applies the answers; this instance remembers what the rules need between intervals.
    /// </summary>
    internal sealed class SecurityDroneHunt
    {
        // A target that is not known is picked up only this far inside the break-off distance, so it is not lost and
        // found again every interval at the edge.
        internal const float ReacquireMarginMeters = 1.5f;
        // The job ends this long after the drone first came within contact distance of its target, marked or not.
        internal const float JobSecondsAfterContact = 45f;
        // A travelling or searching drone this near its goal, flat, has arrived.
        internal const float GoalArrivalMeters = 2f;
        // A drone that gets no nearer its goal for this long gives up (travelling or searching) or despawns (going home).
        internal const float NoProgressSeconds = 45f;

        private bool _known;
        private int _shocks;
        // When the shock limit ends the job: the beam of the zap that reached it has ended.
        private float _limitAt = float.NegativeInfinity;
        // NaN until the first contact of this dispatch.
        private float _contactAt = float.NaN;
        private float _lookAroundAt;

        /// <summary>The drone knew its target at the last sight check.</summary>
        internal bool Known => _known;

        /// <summary>Shocks dealt this dispatch.</summary>
        internal int Shocks => _shocks;

        /// <summary>Seconds since the drone first came within contact distance this dispatch; NaN before that.</summary>
        internal float SecondsSinceContact(float now) => now - _contactAt;

        /// <summary>A new dispatch (launch, adoption or retarget): no sighting, no shocks, no contact clock.</summary>
        internal void Reset()
        {
            _known = false;
            _shocks = 0;
            _limitAt = float.NegativeInfinity;
            _contactAt = float.NaN;
        }

        /// <summary>Travelling, chasing, searching and looking around: the states that look for the target.</summary>
        internal static bool IsHunt(DroneState state)
        {
            return state == DroneState.Travelling || state == DroneState.Chasing || state == DroneState.Searching
                || state == DroneState.LookingAround;
        }

        /// <summary>
        /// Whether a drone knows where its target is. Never for an invalid target (dead, disconnected, outside the
        /// facility), marked or not. Always for the marked player while the mark lasts, at any range and through walls.
        /// Otherwise only with a clear line from the lens to the target's head and within the break-off distance when the
        /// target was known at the last check (<paramref name="knownBefore"/>), else within the break-off distance less
        /// <see cref="ReacquireMarginMeters"/>.
        /// </summary>
        internal static bool Knows(bool valid, bool marked, bool knownBefore, float distanceMeters, bool lineClear, float breakOffMeters)
        {
            if (!valid)
                return false;
            if (marked)
                return true;
            return lineClear && distanceMeters <= SightLimit(knownBefore, breakOffMeters);
        }

        // The farthest a clear line counts for a player who is not marked.
        private static float SightLimit(bool knownBefore, float breakOffMeters) =>
            knownBefore ? breakOffMeters : breakOffMeters - ReacquireMarginMeters;

        /// <summary>
        /// The line a drone has to a player's head once worn gear counts: clear, and the gear does not hide its wearer from
        /// machines. The gear is asked only where <see cref="Knows"/> uses the line, because every ask drains its battery:
        /// about a clear line to a player who is not marked, within the distance that counts for them.
        /// </summary>
        internal static bool LineSeen<TPlayer>(bool lineClear, bool marked, bool knownBefore, float distanceMeters, float breakOffMeters,
            TPlayer player, System.Func<TPlayer, bool> gearHides)
        {
            return lineClear && (marked || distanceMeters > SightLimit(knownBefore, breakOffMeters) || !gearHides(player));
        }

        /// <summary>This interval's sight check (<see cref="Knows"/>), remembered for the next.</summary>
        internal bool Sight(bool valid, bool marked, float distanceMeters, bool lineClear, float breakOffMeters)
        {
            _known = Knows(valid, marked, _known, distanceMeters, lineClear, breakOffMeters);
            return _known;
        }

        /// <summary>
        /// One AI interval of a hunt state, after <see cref="Sight"/>: the state to move to, or a reason to fly home in
        /// <paramref name="giveUp"/> (the state is then returned unchanged). The job limit comes first, marked or not: the
        /// shock count reached once the last zap's beam has ended, or <see cref="JobSecondsAfterContact"/> since first contact.
        /// A known target is chased from any hunt state; the contact clock starts the first interval the drone chases within
        /// contact distance (<paramref name="contact"/>). A target that is not known: a chase turns into a search of the
        /// last-seen point; travelling or searching within <see cref="GoalArrivalMeters"/> of the goal (<paramref name="goalDistanceMeters"/>,
        /// flat) looks around there, and otherwise gives up once <paramref name="stuck"/> (no progress); looking around gives
        /// up after <paramref name="searchSeconds"/>. A state that is not a hunt state never changes here.
        /// </summary>
        internal DroneState Think(DroneState state, bool contact, float goalDistanceMeters, bool stuck, float now, int shocksPerDispatch,
            float searchSeconds, out DroneGiveUp giveUp)
        {
            giveUp = DroneGiveUp.None;
            if (!IsHunt(state))
                return state;
            if (_shocks >= shocksPerDispatch && now >= _limitAt)
            {
                giveUp = DroneGiveUp.ShockLimit;
                return state;
            }
            if (now - _contactAt >= JobSecondsAfterContact)
            {
                giveUp = DroneGiveUp.JobTime;
                return state;
            }

            if (_known)
            {
                if (contact && float.IsNaN(_contactAt))
                    _contactAt = now;
                return DroneState.Chasing;
            }

            switch (state)
            {
                case DroneState.Chasing:
                    return DroneState.Searching;
                case DroneState.Travelling:
                case DroneState.Searching:
                    if (goalDistanceMeters <= GoalArrivalMeters)
                    {
                        _lookAroundAt = now;
                        return DroneState.LookingAround;
                    }
                    if (stuck)
                        giveUp = DroneGiveUp.NoProgress;
                    return state;
                default:
                    if (now - _lookAroundAt >= searchSeconds)
                        giveUp = DroneGiveUp.LostTarget;
                    return state;
            }
        }

        /// <summary>
        /// Whether the drone may start a charge: its target known with a clear line (a marked target behind a wall is never
        /// shocked), within contact distance, not staggered or flinching, not waiting for a ring place, a charge allowed
        /// (<paramref name="intervalReady"/>: <see cref="SecurityDroneZap.MayStart"/>) and the shock count not reached.
        /// </summary>
        internal bool MayShock(bool lineClear, bool contact, bool staggered, bool flinching, bool ringWaiting, bool intervalReady,
            int shocksPerDispatch)
        {
            return _known && lineClear && contact && !staggered && !flinching && !ringWaiting && intervalReady && _shocks < shocksPerDispatch;
        }

        /// <summary>
        /// Counts a zap at <paramref name="now"/>; the one that reaches <paramref name="shocksPerDispatch"/> ends the job once its
        /// beam has ended (<see cref="SecurityDroneZap.BeamSeconds"/> later).
        /// </summary>
        internal void CountShock(int shocksPerDispatch, float now)
        {
            _shocks++;
            if (_shocks >= shocksPerDispatch)
                _limitAt = now + SecurityDroneZap.BeamSeconds;
        }

        /// <summary>The give-up reason the fleet logs.</summary>
        internal static string Describe(DroneGiveUp giveUp, int shocksPerDispatch, float searchSeconds)
        {
            switch (giveUp)
            {
                case DroneGiveUp.ShockLimit:
                    return "Shocks Per Dispatch reached (" + shocksPerDispatch.ToString(CultureInfo.InvariantCulture) + ")";
                case DroneGiveUp.JobTime:
                    return JobSecondsAfterContact.ToString("0", CultureInfo.InvariantCulture) + " s since first contact";
                case DroneGiveUp.LostTarget:
                    return "lost the target; looked around for " + searchSeconds.ToString("0.#", CultureInfo.InvariantCulture) + " s";
                case DroneGiveUp.NoProgress:
                    return "no travel progress for " + NoProgressSeconds.ToString("0", CultureInfo.InvariantCulture) + " s";
                default:
                    return "none";
            }
        }
    }
}
