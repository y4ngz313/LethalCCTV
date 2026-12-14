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

    // Header construction and the actual monitor render run on separate schedules.
    internal struct RadarCue<TPlayer, TCamera> where TPlayer : class where TCamera : class
    {
        private TPlayer _stagedPlayer, _visiblePlayer;
        private TCamera _stagedCamera, _visibleCamera;

        internal bool Stage(TPlayer player, TCamera camera)
        {
            if (ReferenceEquals(_stagedCamera, camera) && ReferenceEquals(_stagedPlayer, player)) return false;
            _stagedPlayer = player;
            _stagedCamera = camera;
            return true;
        }

        internal void Presented()
        {
            _visiblePlayer = _stagedPlayer;
            _visibleCamera = _stagedCamera;
        }

        internal bool CanConfirm(TPlayer player, TCamera camera) =>
            camera != null && player != null && ReferenceEquals(_visiblePlayer, player)
                && ReferenceEquals(_visibleCamera, camera);
    }

    internal static class OperatorRadarNavigation
    {
        // A clear, centred shot outranks a distant glimpse at the edge of the picture.
        internal static float ViewScore(float x, float y, float depth, float near, float far,
            float halfHeight, float aspect)
        {
            if (depth < near || depth > far || halfHeight <= 0f || aspect <= 0f) return -1f;
            float u = x / (halfHeight * aspect);
            float v = y / halfHeight;
            if (System.Math.Abs(u) > 1f || System.Math.Abs(v) > 1f) return -1f;
            return 1f / (1f + u * u + v * v + depth * 0.05f);
        }

        // Radar input must never fall through to the camera list.
        internal static int Step(OperatorNavKey key, bool radarHeld)
        {
            if (radarHeld && key != OperatorNavKey.Left && key != OperatorNavKey.Right)
                return 0;
            return key == OperatorNavKey.Left || key == OperatorNavKey.Up || key == OperatorNavKey.PageUp ? -1 : 1;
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
