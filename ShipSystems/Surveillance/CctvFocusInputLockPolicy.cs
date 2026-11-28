namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Pure decision logic for the MonitorFocus player input-lock stash/restore and
    /// its lifecycle-boundary self-heal. Unity-free on purpose: every
    /// <c>PlayerControllerB</c> read stays in <c>MonitorFocus.Lifecycle</c> and only
    /// the resulting booleans come here, so the regression suite can drive the
    /// decision directly.
    /// </summary>
    internal static class CctvFocusInputLockPolicy
    {
        /// <summary>
        /// Whether a captured pre-focus flag may be replayed at exit.
        ///
        /// A captured <c>false</c> is always replayed (that is how our own lock is
        /// released). A captured <c>true</c> is only replayed while the owner that
        /// asserted it is still live. Otherwise a transient <c>true</c> in the stash (for example
        /// from colliding <c>IsInSpecialAnimationClientRpc</c> writes) would be replayed after its
        /// owner released, re-asserting <c>disableMove</c> with nobody left to clear it.
        /// </summary>
        internal static bool ShouldRestorePriorLock(bool priorValue, bool assertingContextLive)
            => priorValue && assertingContextLive;

        /// <summary>
        /// Whether the local player's input flags look like a leaked focus lock that
        /// MonitorFocus should clear.
        ///
        /// <paramref name="blockingUiContext"/> (terminal, quick menu, chat entry)
        /// always wins: those own the flags legitimately.
        ///
        /// All three flags asserted is the full-lock case and stays
        /// unconditional, including while a special animation is still set — that
        /// branch is what clears a residual CCTV seated animation.
        ///
        /// A partial lock (one or two flags) is a leaked lock. It only counts as
        /// stale when no other owner can explain it — no special-animation context
        /// (ladder, vehicle, enemy grab, shock minigame, seated mainframe session),
        /// no death.
        /// That keeps a ladder climb or a teleporter beam untouched.
        /// </summary>
        internal static bool LooksLikeStaleLock(
            bool disableLook,
            bool disableMove,
            bool disableInteract,
            bool blockingUiContext,
            bool otherOwnerContext)
        {
            if (blockingUiContext) return false;
            if (disableLook && disableMove && disableInteract) return true;
            if (otherOwnerContext) return false;
            return disableLook || disableMove || disableInteract;
        }
    }
}
