namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// When the CCTV seat and the mainframe terminal act on a key. No Unity types, so the regression suite links this
    /// file directly.
    /// </summary>
    internal static class CctvSeatKeyPolicy
    {
        /// <summary>The Interact press that seats the player must not get him up again.</summary>
        internal const float EntryGraceSeconds = 0.25f;

        /// <summary>
        /// The chat holds the seat's keys while it is open and for the frame after: Escape closes it in an input callback
        /// that can run before the seat's own callback for the same press.
        /// </summary>
        internal static bool ChatHoldsKeys(bool typing, int frame, int lastTypedFrame) => typing || frame - lastTypedFrame <= 1;

        /// <summary>The menu key leaves at once, the Interact key only once the entry's own press is over.</summary>
        internal static bool Leaves(bool menuPressed, bool interactPressed, int framesIn, float secondsIn) =>
            menuPressed || (interactPressed && framesIn > 1 && secondsIn >= EntryGraceSeconds);
    }
}
