namespace Y4NGZCompany.Core.Compat
{
    /// <summary>
    /// Unity-free state machine governing First Person View stand-down transitions and whether
    /// FPV's ShiftState.Reset() is skipped or allowed. Skipping the reset preserves pre-seat
    /// camera shift across same-posture seats (avoiding a post-exit camera pop), while allowing
    /// it when crouch posture changed across the seat clears stale crouched or standing shift.
    /// </summary>
    internal sealed class FirstPersonViewStandDownPolicy
    {
        private bool _standDownActive;
        private bool _entryCrouching;
        private bool _postureChangedDuringSeat;
        private bool _shiftResetAllowedDuringSeat;

        internal bool StandDownActive => _standDownActive;
        internal bool EntryCrouching => _entryCrouching;

        internal void Reset()
        {
            _standDownActive = false;
            _entryCrouching = false;
            _postureChangedDuringSeat = false;
            _shiftResetAllowedDuringSeat = false;
        }

        /// <summary>
        /// Updates stand-down state from the current frame's seat ownership and crouch posture.
        /// Sets <paramref name="transitioned"/> when ownership changed, and
        /// <paramref name="needsExitShiftReset"/> when stand-down just ended with a posture
        /// mismatch that was not already reset while seated.
        /// </summary>
        internal void Observe(
            bool owned,
            bool currentCrouching,
            bool? seatReportedEntryCrouching,
            out bool transitioned,
            out bool needsExitShiftReset)
        {
            transitioned = owned != _standDownActive;
            needsExitShiftReset = false;

            if (owned)
            {
                if (!_standDownActive)
                {
                    _standDownActive = true;
                    _entryCrouching = seatReportedEntryCrouching ?? currentCrouching;
                    _postureChangedDuringSeat = currentCrouching != _entryCrouching;
                    _shiftResetAllowedDuringSeat = false;
                }
                else
                {
                    if (seatReportedEntryCrouching.HasValue && seatReportedEntryCrouching.Value != _entryCrouching)
                        _entryCrouching = seatReportedEntryCrouching.Value;
                    if (currentCrouching != _entryCrouching)
                        _postureChangedDuringSeat = true;
                }
                return;
            }

            if (_standDownActive)
            {
                bool postureChangedAtExit = currentCrouching != _entryCrouching || _postureChangedDuringSeat;
                needsExitShiftReset = postureChangedAtExit && !_shiftResetAllowedDuringSeat;
                _standDownActive = false;
                _postureChangedDuringSeat = false;
                _shiftResetAllowedDuringSeat = false;
            }
        }

        /// <summary>
        /// Returns true when FPV's ShiftState.Reset() should execute, and false when it should
        /// be skipped to preserve the pre-seat shift across a same-posture seat.
        /// </summary>
        internal bool ShouldAllowShiftReset(bool owned, bool currentCrouching, bool? seatReportedEntryCrouching)
        {
            if (!owned)
                return true;

            bool effectiveEntryCrouching = _standDownActive
                ? (seatReportedEntryCrouching ?? _entryCrouching)
                : (seatReportedEntryCrouching ?? currentCrouching);

            if (currentCrouching != effectiveEntryCrouching)
                _postureChangedDuringSeat = true;

            if (_postureChangedDuringSeat)
            {
                _shiftResetAllowedDuringSeat = true;
                return true;
            }

            return false;
        }
    }
}
