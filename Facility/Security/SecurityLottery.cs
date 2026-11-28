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

        /// <summary>The highest heat tier a landing may reach: 2 with stashes off or at most one stash,
        /// 3 with two, 4 with three or more.</summary>
        public static int CapTierForStashCount(int spawnedStashes, bool stashesEnabled)
        {
            if (!stashesEnabled || spawnedStashes <= 1)
                return 2;

            return spawnedStashes == 2 ? 3 : 4;
        }
    }
}
