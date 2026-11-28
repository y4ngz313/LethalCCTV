namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// #1418 — what the server does with a save-restored CCTV controls note whose
    /// ship parent did not survive the load. Unity-free on purpose: the Transform
    /// and NetworkManager reads stay in <c>CCTVStickyNoteItem</c> and only the
    /// resulting booleans come here, so the regression suite can drive the
    /// decision directly.
    /// </summary>
    internal static class CctvStickyNoteRestorePolicy
    {
        internal enum ParentRepair
        {
            /// <summary>Leave the note exactly as it is.</summary>
            None,

            /// <summary>Parent it to the ship where it stands and settle it there.</summary>
            SettleInPlace,

            /// <summary>Parent it to the ship on the station note anchor's exact pose.</summary>
            PlaceAtAnchor,
        }

        /// <summary>
        /// Only the server re-parents: the note's parent is replicated by Netcode
        /// and a client write would be reverted. A note someone holds, pockets or
        /// has parented elsewhere is not the save's to fix. A note already under
        /// the ship keeps the player's placement, wherever it is. Only a detached
        /// note is repaired, and one still within reach of the anchor goes back on
        /// it exactly.
        /// </summary>
        internal static ParentRepair DecideParentRepair(
            bool isServer,
            bool canReposition,
            bool parentedToShip,
            bool nearAnchor)
        {
            if (!isServer || !canReposition || parentedToShip)
                return ParentRepair.None;
            return nearAnchor ? ParentRepair.PlaceAtAnchor : ParentRepair.SettleInPlace;
        }
    }
}
