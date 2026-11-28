using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// Whether one player can be detected by a security camera at all, before any cone or
    /// line-of-sight test. Engine-free so tests/CctvGameplayRegression executes the rule
    /// against the real Core bridge; CctvDetectionProbe passes the player's fields in.
    /// </summary>
    internal static class CctvDetectionEligibility
    {
        // #1159: the single per-player gate the whole detection sweep passes through, so the
        // debug mob-ignore is applied here instead of at the alarm, the tracker and the
        // spotting alert separately. It is tested last: the vanilla flags are field reads and
        // the ignore lookup is a latched delegate that is null on every profile without
        // Y4NGZDebugTools. The lookup is asked about the player object, not the client id
        // (y4ngz313/Y4NGZPerformance#48): DebugTools' host dummies share the host's
        // actualClientId, and the cameras must keep detecting a dummy while the host is ignored.
        internal static bool IsDetectable(
            object player,
            ulong actualClientId,
            bool isPlayerControlled,
            bool isPlayerDead,
            bool isInElevator,
            bool isInHangarShipRoom)
        {
            return isPlayerControlled &&
                   !isPlayerDead &&
                   !isInElevator &&
                   !isInHangarShipRoom &&
                   !MobIgnoreBridge.IsIgnoredPlayer(player, actualClientId);
        }
    }
}
