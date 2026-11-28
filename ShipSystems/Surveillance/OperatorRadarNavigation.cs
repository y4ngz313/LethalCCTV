namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>Which position the radar follows for a player.</summary>
    internal enum FollowPositionSource
    {
        /// <summary>The player's own transform (alive).</summary>
        LiveTransform,
        /// <summary>The enemy a dead player's radar is redirected to.</summary>
        RedirectedEnemy,
        /// <summary>The player's active corpse.</summary>
        DeadBody,
        /// <summary>Where the player died, when neither of the above exists.</summary>
        PlaceOfDeath,
    }

    /// <summary>The six keys the operator navigates with: the four arrows and PageUp/PageDown.</summary>
    internal enum OperatorNavKey
    {
        Left,
        Right,
        Up,
        Down,
        PageUp,
        PageDown,
    }

    /// <summary>What a navigation key does once the radar focus is taken into account.</summary>
    internal enum OperatorNavAction
    {
        /// <summary>Select the nearest radar camera in a 60-degree cone along the direction.</summary>
        DirectionalPick,
        /// <summary>Step the unified feed roster by <see cref="OperatorNavRoute.Step"/>.</summary>
        ListStep,
        /// <summary>Step the radar floor tab override by <see cref="OperatorNavRoute.Step"/>.</summary>
        FloorStep,
    }

    /// <summary>
    /// A routed key. <see cref="Step"/> is the list direction for a ListStep and the fallback list
    /// direction for a DirectionalPick that found no camera; for a FloorStep it is +1 for the
    /// higher floor and -1 for the lower one. <see cref="DirX"/>/<see cref="DirY"/> are the pick
    /// direction in radar pixels (y up); zero unless the action is a DirectionalPick.
    /// </summary>
    internal readonly struct OperatorNavRoute
    {
        internal OperatorNavRoute(OperatorNavAction action, int step, float dirX, float dirY)
        {
            Action = action;
            Step = step;
            DirX = dirX;
            DirY = dirY;
        }

        internal OperatorNavAction Action { get; }
        internal int Step { get; }
        internal float DirX { get; }
        internal float DirY { get; }
    }

    /// <summary>One radar camera marker offered to a directional pick.</summary>
    internal struct RadarPickCandidate
    {
        internal RadarPickCandidate(float x, float y, int floorRank, int rosterIndex)
        {
            X = x;
            Y = y;
            FloorRank = floorRank;
            RosterIndex = rosterIndex;
        }

        internal float X;
        internal float Y;
        internal int FloorRank;
        internal int RosterIndex;
    }

    /// <summary>
    /// #1741: how the operator's arrows and page keys act. With the radar focused (Space held) the
    /// arrows pick the nearest camera marker in their direction and PageUp/PageDown move the floor
    /// tab; otherwise every key steps the camera list. Unity-free so the rules run in net8 tests.
    /// </summary>
    internal static class OperatorRadarNavigation
    {
        // The cone is +/-30 degrees around the direction. Comparing squared cosines avoids a sqrt
        // and any trig per candidate: cos^2(30) = 0.75.
        private const float ConeCosSquared = 0.75f;
        // Absorbs float rounding so a marker exactly on the cone edge still qualifies.
        private const float ConeEdgeTolerance = 1e-5f;
        // A marker this close to the origin is the origin itself (the current camera's own marker).
        private const float OriginSkipDistanceSquared = 0.25f;

        internal static OperatorNavRoute Route(OperatorNavKey key, bool radarFocused)
        {
            switch (key)
            {
                case OperatorNavKey.Left:
                    return radarFocused
                        ? new OperatorNavRoute(OperatorNavAction.DirectionalPick, -1, -1f, 0f)
                        : new OperatorNavRoute(OperatorNavAction.ListStep, -1, 0f, 0f);
                case OperatorNavKey.Right:
                    return radarFocused
                        ? new OperatorNavRoute(OperatorNavAction.DirectionalPick, +1, 1f, 0f)
                        : new OperatorNavRoute(OperatorNavAction.ListStep, +1, 0f, 0f);
                case OperatorNavKey.Up:
                    return radarFocused
                        ? new OperatorNavRoute(OperatorNavAction.DirectionalPick, -1, 0f, 1f)
                        : new OperatorNavRoute(OperatorNavAction.ListStep, -1, 0f, 0f);
                case OperatorNavKey.Down:
                    return radarFocused
                        ? new OperatorNavRoute(OperatorNavAction.DirectionalPick, +1, 0f, -1f)
                        : new OperatorNavRoute(OperatorNavAction.ListStep, +1, 0f, 0f);
                case OperatorNavKey.PageUp:
                    return radarFocused
                        ? new OperatorNavRoute(OperatorNavAction.FloorStep, +1, 0f, 0f)
                        : new OperatorNavRoute(OperatorNavAction.ListStep, -1, 0f, 0f);
                default:
                    return radarFocused
                        ? new OperatorNavRoute(OperatorNavAction.FloorStep, -1, 0f, 0f)
                        : new OperatorNavRoute(OperatorNavAction.ListStep, +1, 0f, 0f);
            }
        }

        /// <summary>
        /// Maps a point in radar texture pixels into the rectangle the texture is stretched to on the
        /// monitor. The scale is not uniform (2048x864 shows at 634.4x468), so angles and distances
        /// must be measured after this, never in texture pixels.
        /// </summary>
        internal static void ToDisplay(
            float textureX, float textureY, float textureWidth, float textureHeight,
            float displayWidth, float displayHeight, out float displayX, out float displayY)
        {
            displayX = textureWidth > 0f ? textureX / textureWidth * displayWidth : 0f;
            displayY = textureHeight > 0f ? textureY / textureHeight * displayHeight : 0f;
        }

        /// <summary>
        /// Which position the radar follows for a player. Vanilla parks a dead controller away from
        /// its radar target, so a dead player follows the enemy its radar is redirected to, else its
        /// active corpse, else where it died; a live player follows its own transform.
        /// </summary>
        internal static FollowPositionSource ResolveFollowSource(bool isDead, bool hasRedirectEnemy, bool hasActiveDeadBody)
        {
            if (!isDead) return FollowPositionSource.LiveTransform;
            if (hasRedirectEnemy) return FollowPositionSource.RedirectedEnemy;
            if (hasActiveDeadBody) return FollowPositionSource.DeadBody;
            return FollowPositionSource.PlaceOfDeath;
        }

        /// <summary>
        /// The roster index of the nearest candidate on <paramref name="selectedRank"/> whose
        /// direction from the origin lies within 30 degrees of (<paramref name="dirX"/>,
        /// <paramref name="dirY"/>), or -1. Ties go to the lower roster index.
        /// </summary>
        internal static int PickDirectional(
            float originX, float originY, float dirX, float dirY,
            RadarPickCandidate[] candidates, int count, int selectedRank)
        {
            float dirLengthSquared = dirX * dirX + dirY * dirY;
            if (candidates == null || count <= 0 || dirLengthSquared <= 0f)
                return -1;
            if (count > candidates.Length)
                count = candidates.Length;

            int best = -1;
            float bestDistanceSquared = 0f;
            for (int i = 0; i < count; i++)
            {
                RadarPickCandidate candidate = candidates[i];
                if (candidate.FloorRank != selectedRank)
                    continue;

                float dx = candidate.X - originX;
                float dy = candidate.Y - originY;
                float distanceSquared = dx * dx + dy * dy;
                if (distanceSquared <= OriginSkipDistanceSquared)
                    continue;

                float dot = dx * dirX + dy * dirY;
                if (dot <= 0f)
                    continue;
                // cos^2(angle) = dot^2 / (|d|^2 |dir|^2) >= cos^2(30)
                if (dot * dot + ConeEdgeTolerance * distanceSquared * dirLengthSquared
                    < ConeCosSquared * distanceSquared * dirLengthSquared)
                    continue;

                if (best < 0
                    || distanceSquared < bestDistanceSquared
                    || (distanceSquared == bestDistanceSquared && candidate.RosterIndex < best))
                {
                    best = candidate.RosterIndex;
                    bestDistanceSquared = distanceSquared;
                }
            }

            return best;
        }

        /// <summary>
        /// One list step with wrap-around: the sign of <paramref name="delta"/> picks the direction
        /// (zero steps forward). -1 for an empty roster.
        /// </summary>
        internal static int StepIndex(int current, int delta, int count)
        {
            if (count <= 0)
                return -1;
            int requested = current + (delta < 0 ? -1 : 1);
            return ((requested % count) + count) % count;
        }
    }
}
