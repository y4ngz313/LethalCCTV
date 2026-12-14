namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// The request state and per-frame selection behind <c>CctvRenderScheduler</c>.
    /// Unity-free on purpose: the scheduler passes in the frame number, the unscaled time and
    /// the unfocused floor, and keeps the render callbacks, so the regression suite drives this
    /// exact policy with a simulated clock.
    ///
    /// Per client: a request becomes eligible once its wait has passed since that client's
    /// last render. The wait is the requested cadence, or
    /// <see cref="DirtyBypassMinIntervalSeconds"/> for a bypass request, raised to
    /// <see cref="UnfocusedFloorEligibleFraction"/> of the unfocused floor. Eligible requests
    /// are served oldest-eligible first, ties by client index.
    ///
    /// With nobody at the station the floor applies to each client on its own: one client's
    /// render never holds another back, so the wall can follow every idle camera frame. With
    /// another player seated (<c>sharedFloor</c>) no client is served until the floor has passed
    /// since the last render of any client, so all clients together stay within its rate. A
    /// floor of zero (the station is in focus) leaves only the cadences. At most one render is
    /// served per frame, whatever the floor.
    /// </summary>
    internal sealed class CctvRenderQueue
    {
        internal const float DirtyBypassMinIntervalSeconds = 1f / 30f;
        /// <summary>Floor while the unmanned rate is 0 (frozen feed): labels and state still
        /// repaint, at most once a second.</summary>
        private const float FrozenFeedFloorSeconds = 1f;
        private const int NotEligible = int.MaxValue;
        /// <summary>A client is eligible from this share of the unfocused floor. Repaints land
        /// on frame boundaries, up to a frame past their floor, while the idle camera's clock
        /// carries its overshoot forward; without this slack a repaint that follows the camera
        /// falls further behind each period until it misses camera frames.</summary>
        internal const float UnfocusedFloorEligibleFraction = 0.9f;

        private struct ClientState
        {
            internal bool Pending;
            internal bool Bypass;
            internal float CadenceSeconds;
            internal float LastRenderAt;
            internal int EligibleSinceFrame;
            internal long Renders;
        }

        private readonly ClientState[] _clients;
        private int _markedFrame = int.MinValue;
        private int _renderedFrame = int.MinValue;
        private float _lastAnyRenderAt = float.NegativeInfinity;

        internal CctvRenderQueue(int clientCount)
        {
            _clients = new ClientState[clientCount];
            for (int i = 0; i < clientCount; i++)
            {
                _clients[i].LastRenderAt = float.NegativeInfinity;
                _clients[i].EligibleSinceFrame = NotEligible;
            }
        }

        internal long GetRenderCount(int client) => _clients[client].Renders;
        internal bool IsPending(int client) => _clients[client].Pending;

        /// <summary>
        /// Floor for unfocused manual renders: zero while the local player is in station
        /// focus, otherwise one period of the unmanned idle rate, or
        /// <see cref="FrozenFeedFloorSeconds"/> when that rate is zero or less.
        /// </summary>
        internal static float ResolveUnfocusedFloorSeconds(bool focused, float unmannedIdleHz)
        {
            if (focused)
                return 0f;
            return unmannedIdleHz > 0f ? 1f / unmannedIdleHz : FrozenFeedFloorSeconds;
        }

        /// <summary>
        /// Asks for one render of <paramref name="client"/>. Repeating the request while it
        /// is pending only refreshes the cadence; a bypass stays set until served.
        /// </summary>
        internal void Request(int client, float cadenceSeconds, bool bypassCadence)
        {
            ref ClientState state = ref _clients[client];
            if (!state.Pending)
            {
                state.Pending = true;
                state.EligibleSinceFrame = NotEligible;
            }
            // Same result as Mathf.Max(0f, cadenceSeconds), including for NaN.
            state.CadenceSeconds = 0f > cadenceSeconds ? 0f : cadenceSeconds;
            state.Bypass |= bypassCadence;
        }

        internal void Cancel(int client)
        {
            ref ClientState state = ref _clients[client];
            state.Pending = false;
            state.Bypass = false;
            state.EligibleSinceFrame = NotEligible;
        }

        internal void ResetRenderCounts()
        {
            for (int i = 0; i < _clients.Length; i++)
                _clients[i].Renders = 0;
        }

        /// <summary>
        /// Returns the client to serve this frame, or -1, and takes its request (pending,
        /// bypass and eligibility are cleared before the caller invokes the render, so a
        /// callback may request again). Eligibility is marked on the first call of a frame
        /// only, so calling again after a callback that rendered nothing picks the
        /// next-oldest request already eligible this frame.
        /// </summary>
        internal int SelectForFrame(float now, int frame, float unfocusedFloorSeconds, bool sharedFloor)
        {
            if (frame != _markedFrame)
            {
                _markedFrame = frame;
                for (int i = 0; i < _clients.Length; i++)
                    MarkEligible(ref _clients[i], now, frame, unfocusedFloorSeconds);
            }

            if (_renderedFrame == frame)
                return -1;
            if (sharedFloor && unfocusedFloorSeconds > 0f && now - _lastAnyRenderAt < unfocusedFloorSeconds)
                return -1;

            int chosen = SelectOldestEligible();
            if (chosen >= 0)
            {
                ref ClientState state = ref _clients[chosen];
                state.Pending = false;
                state.Bypass = false;
                state.EligibleSinceFrame = NotEligible;
            }
            return chosen;
        }

        /// <summary>Records the outcome of the render callback for a client returned by
        /// <see cref="SelectForFrame"/>. A callback that rendered nothing spends neither the
        /// client's cadence nor the frame's render.</summary>
        internal void Complete(int client, float now, bool rendered)
        {
            if (!rendered)
                return;

            ref ClientState state = ref _clients[client];
            state.LastRenderAt = now;
            state.Renders++;
            _renderedFrame = _markedFrame;
            _lastAnyRenderAt = now;
        }

        private static void MarkEligible(ref ClientState state, float now, int frame, float floorSeconds)
        {
            if (!state.Pending || state.EligibleSinceFrame != NotEligible)
                return;
            float wait = state.Bypass
                ? DirtyBypassMinIntervalSeconds
                : state.CadenceSeconds;
            float floor = floorSeconds * UnfocusedFloorEligibleFraction;
            if (wait < floor)
                wait = floor;
            if (now - state.LastRenderAt >= wait)
                state.EligibleSinceFrame = frame;
        }

        private int SelectOldestEligible()
        {
            int chosen = -1;
            int oldest = NotEligible;
            for (int i = 0; i < _clients.Length; i++)
            {
                ref ClientState state = ref _clients[i];
                if (!state.Pending || state.EligibleSinceFrame >= oldest)
                    continue;
                oldest = state.EligibleSinceFrame;
                chosen = i;
            }
            return chosen;
        }
    }
}
