namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// Unity-free rule behind <c>SecurityShutdownService.JamsFeed</c>: a held security shutdown
    /// swaps only an interior facility camera's feed (one on a dungeon tile) for signal lost. The exterior
    /// entrance camera, ship hull feeds and tile-less dynamic feeds (drone and moving feed cameras) stay live.
    /// </summary>
    internal static class CctvFeedJamRule
    {
        internal static bool Jams(bool shutdown, bool onTile, bool exteriorEntrance, bool shipHull) =>
            shutdown && onTile && !exteriorEntrance && !shipHull;
    }
}
