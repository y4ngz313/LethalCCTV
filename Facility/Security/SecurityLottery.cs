namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// The per-landing security roll and the stash-scaled heat cap (#1741). UnityEngine-free so the
    /// regression harness runs the production rules.
    /// </summary>
    public static class SecurityLottery
    {
        /// <summary>Whether security is active this landing: one draw of a generator seeded with
        /// <paramref name="seed"/> against <paramref name="chancePercent"/> (0-100).</summary>
        public static bool RollActive(int seed, float chancePercent)
        {
            if (float.IsNaN(chancePercent) || chancePercent <= 0f)
                return false;
            if (chancePercent >= 100f)
                return true;

            return new System.Random(seed).NextDouble() * 100.0 < chancePercent;
        }

        /// <summary>The highest heat tier an active landing may reach: always 4 (100% full heat),
        /// uncapped across all spawned stash counts (#2226 D4).</summary>
        public static int CapTierForStashCount(int spawnedStashes, bool stashesEnabled) => 4;
    }
}
