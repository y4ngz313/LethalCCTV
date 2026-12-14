namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>Where a crew member is, as the bodycam overlay names it.</summary>
    internal enum CrewLocation
    {
        Outside,
        Inside,
        Ship,
    }

    /// <summary>
    /// Unity-free rules behind the OpenBodyCams player feeds and their helmet-cam overlay:
    /// which players have a feed, the feed's size and rate, and the overlay's text and tints.
    /// </summary>
    internal static class BodycamFeedRules
    {
        internal const int DefaultRenderHz = 24;
        internal const int DefaultResolutionWidth = 480;
        // 160 is OpenBodyCams' own default width. 1024 is the facility feeds' ceiling: the left
        // monitor face is drawn 1536 px wide, so a wider feed costs frame rate it cannot show.
        internal const int MinResolutionWidth = 160;
        internal const int MaxResolutionWidth = 1024;
        internal const int HealthSegments = 10;
        internal const int MaxRecSeconds = 99 * 3600 + 59 * 60 + 59;
        internal const int RecUnknown = -1;

        internal static int ClampResolutionWidth(int width)
        {
            return width < MinResolutionWidth ? MinResolutionWidth
                : width > MaxResolutionWidth ? MaxResolutionWidth
                : width;
        }

        /// <summary>The feed fills the 4:3 monitor face.</summary>
        internal static int ResolutionHeight(int width) => width * 3 / 4;

        /// <summary>A connected player keeps a feed alive or dead; a player who left the lobby has none.</summary>
        internal static bool IsListed(bool connected, bool controlled, bool hostObject, bool dead)
        {
            return connected && (controlled || hostObject || dead);
        }

        internal static CrewLocation LocationOf(bool inShipRoom, bool insideFactory)
        {
            return inShipRoom ? CrewLocation.Ship
                : insideFactory ? CrewLocation.Inside
                : CrewLocation.Outside;
        }

        internal static string LocationWord(CrewLocation location)
        {
            switch (location)
            {
                case CrewLocation.Ship: return "SHIP";
                case CrewLocation.Inside: return "INSIDE";
                default: return "OUTSIDE";
            }
        }

        /// <summary>Lit segments of the ten-segment bar: one per started 10 health, so only 0 health is empty.</summary>
        internal static int LitSegments(int health)
        {
            int clamped = health < 0 ? 0 : health > 100 ? 100 : health;
            return (clamped + 9) / 10;
        }

        /// <summary>Green from 66, orange from 33, red below: the radar's player health tints.</summary>
        internal static RadarColor HealthTint(int health) => RadarMarkerStyle.ResolvePlayerCoreColor(health, marked: false);

        /// <summary>
        /// Whole seconds since the ship landed, both times read from the round clock
        /// (<c>StartOfRound.timeSinceRoundStarted</c>); 0 before the landing, capped at 99:59:59,
        /// and <see cref="RecUnknown"/> when this machine saw no landing (NaN).
        /// </summary>
        internal static int RecSeconds(float landedAtRoundTime, float roundTime)
        {
            if (float.IsNaN(landedAtRoundTime))
                return RecUnknown;
            float elapsed = roundTime - landedAtRoundTime;
            if (elapsed <= 0f)
                return 0;
            return elapsed >= MaxRecSeconds ? MaxRecSeconds : (int)elapsed;
        }

        internal static string RecText(int seconds)
        {
            return seconds == RecUnknown
                ? "REC --:--:--"
                : $"REC {seconds / 3600:00}:{seconds / 60 % 60:00}:{seconds % 60:00}";
        }
    }
}
