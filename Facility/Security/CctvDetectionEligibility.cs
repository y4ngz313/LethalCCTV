using System;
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

        /// <summary>
        /// Whether a camera sees a player it has in its cone with a clear line
        /// (<paramref name="inView"/>): not when their worn gear hides them from machines. The gear
        /// is asked only about a player in view, because every ask drains its battery, and not
        /// about a sighting the camera has already counted (<paramref name="counted"/>): that one
        /// lasts until its player leaves the view, so gear switched on afterwards cannot end it
        /// and earn a second count when its battery runs out.
        /// </summary>
        internal static bool Sees<TPlayer>(bool inView, bool counted, TPlayer player, Func<TPlayer, bool> gearHides)
        {
            return inView && (counted || !gearHides(player));
        }
    }
}
