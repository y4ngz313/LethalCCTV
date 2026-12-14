using System;
using System.Collections.Generic;
using Y4NGZCompany.Core;

namespace Y4NGZCompany.Bootstrap
{
    internal enum StashRiskTier
    {
        D,
        C,
        B,
        A,
        S,
        Unknown
    }

    // The Storage Locker ([Company Stashes]) Loot Pool defaults and Moon-Risk scaling (#2226 D6).
    // Pure text and math so the config migration and regression projects link it without Unity/game assemblies.
    internal static class StashLootPools
    {
        // Risk D: early-quota friendly valuables, mostly Bronze Tokens, basic ammo/melee/sidearms, and basic utility gear. Zero Gold bar.
        internal const string PoolRiskD =
            "Tea kettle|10|1;Coffee mug|9|1;Bottles|9|1;Brass bell|8|1;Magnifying glass|8|1;Hairdryer|7|1;Golden cup|5|1;Perfume bottle|4|1;Painting|3|1;" +
            "Bronze Token|12|1;Silver Token|3|1;" +
            "Small Caliber Rounds|7|1;Shotgun Shells|5|1;Crowbar|4|1;Machete|3|1;Pistol|3|1;Extinguisher|2|1;" +
            "Flashlight|6|1;Walkie-talkie|5|1;Lockpicker|4|1;TZP-Inhalant|2|1";

        // Risk C: mid-low valuables (rare Cash register), Bronze/Silver + rare Gold Token, early-mid firearms/ammo, and utility gear. Zero Gold bar.
        internal const string PoolRiskC =
            "Brass bell|9|1;Magnifying glass|8|1;Golden cup|8|1;Hairdryer|7|1;Perfume bottle|6|1;Painting|5|1;Pocket watch|5|1;Laser pointer|4|1;Fancy lamp|3|1;Cash register|1|1;" +
            "Bronze Token|11|1;Silver Token|5|1;Gold Token|1|1;" +
            "Small Caliber Rounds|6|1;Shotgun Shells|6|1;Rifle Rounds|3|1;Crowbar|4|1;Machete|4|1;Fire Axe|3|1;Pistol|4|1;Revolver|3|1;Extinguisher|2|1;" +
            "Pro-flashlight|5|1;Walkie-talkie|4|1;Lockpicker|4|1;Stun grenade|3|1;TZP-Inhalant|3|1";

        // Risk B (and Unknown fallback / bound config Default): balanced mid valuables, tokens, firearms/ammo, and utility gear. Zero Gold bar.
        internal const string PoolRiskB =
            "Golden cup|9|1;Brass bell|7|1;Perfume bottle|8|1;Painting|7|1;Pocket watch|7|1;Laser pointer|6|1;Fancy lamp|5|1;Magnifying glass|5|1;Cash register|2|1;" +
            "Bronze Token|9|1;Silver Token|7|1;Gold Token|2|1;" +
            "Small Caliber Rounds|5|1;Shotgun Shells|5|1;Rifle Rounds|5|1;Fuel Tank|3|1;Grenade|2|1;Pistol|4|1;Revolver|4|1;Fire Axe|3|1;Machete|3|1;Heavy Shotgun|2|1;Bolt-Action Rifle|2|1;" +
            "Pro-flashlight|5|1;Lockpicker|4|1;Stun grenade|4|1;TZP-Inhalant|3|1;Radar-booster|2|1";

        // Risk A: mid-high valuables with rare Gold bar jackpot (5/125 = 4.0% weight), Silver/Gold tokens, heavy weapons/ammo, and advanced gear.
        internal const string PoolRiskA =
            "Perfume bottle|9|1;Painting|8|1;Pocket watch|8|1;Fancy lamp|8|1;Laser pointer|7|1;Golden cup|7|1;Cash register|5|1;Gold bar|5|1;" +
            "Bronze Token|6|1;Silver Token|9|1;Gold Token|4|1;" +
            "Shotgun Shells|5|1;Rifle Rounds|6|1;Small Caliber Rounds|4|1;Fuel Tank|4|1;Grenade|3|1;Molotov Cocktail|3|1;Revolver|4|1;Heavy Shotgun|4|1;Assault Rifle|4|1;Bolt-Action Rifle|4|1;Flamethrower|2|1;Chainsaw|2|1;" +
            "Pro-flashlight|4|1;Stun grenade|4|1;TZP-Inhalant|3|1;Zap gun|2|1;Jetpack|1|1";

        // Risk S / S+: high-stakes valuables with rare Gold bar jackpot (7/132 = 5.3% weight), Silver/Gold tokens, top-tier ordnance, and rare gear.
        internal const string PoolRiskS =
            "Fancy lamp|10|1;Perfume bottle|8|1;Painting|8|1;Pocket watch|8|1;Cash register|7|1;Gold bar|7|1;Laser pointer|6|1;Golden cup|6|1;" +
            "Silver Token|10|1;Gold Token|7|1;Bronze Token|3|1;" +
            "Rifle Rounds|6|1;Shotgun Shells|5|1;Fuel Tank|4|1;Grenade|4|1;Molotov Cocktail|3|1;Rocket|2|1;Heavy Shotgun|5|1;Assault Rifle|5|1;Bolt-Action Rifle|4|1;Flamethrower|3|1;Chainsaw|3|1;RPG-7|2|1;" +
            "Stun grenade|4|1;Pro-flashlight|3|1;TZP-Inhalant|3|1;Zap gun|2|1;Jetpack|2|1";

        // Bound config baseline (Risk B / Unknown balanced pool). When untouched, runtime selects ForRisk(tier).
        internal const string Default = PoolRiskB;

        // Every default shipped before the current one, frozen as literals. A saved pool equal to one
        // of them (outer spaces trimmed; inner spaces, order and case matter) was never edited, so the
        // migration drops it and the bind writes the current default; any other pool is the player's.
        internal static readonly string[] Previous =
        {
            "Shotgun Shells|30|1;.357 Rounds|30|1;Fuel Tank|20|1;Crossbow Bolt|20|2",
            "Shotgun Shells|30|1;Small Caliber Rounds|30|1;Heavy Caliber Rounds|30|1;Fuel Tank|15|1;Pistol|10|1;Bolt-Action Rifle|8|1;Assault Rifle|6|1",
            "Shotgun Shells|30|1;Small Caliber Rounds|30|1;Rifle Rounds|30|1;Fuel Tank|15|1;Pistol|10|1;Bolt-Action Rifle|8|1;Assault Rifle|6|1",
            "Gold bar|25|1;Bronze Token|15|1;Silver Token|10|1;Gold Token|5|1;Pistol|7|1;Revolver|6|1;Crowbar|6|1;Machete|5|1;Fire Axe|4|1;Heavy Shotgun|4|1;Assault Rifle|3|1;Bolt-Action Rifle|3|1;Flamethrower|2|1;Extinguisher|2|1;Chainsaw|1|1;RPG-7|1|1;Portal Gun|1|1",
        };

        internal static StashRiskTier ParseRiskTier(string riskLevel)
        {
            if (string.IsNullOrWhiteSpace(riskLevel))
                return StashRiskTier.Unknown;

            string token = riskLevel.Trim().ToUpperInvariant();
            if (token.StartsWith("RISK", StringComparison.Ordinal))
                token = token.Substring(4).TrimStart(' ', ':', '-');
            if (token.StartsWith("LEVEL", StringComparison.Ordinal))
                token = token.Substring(5).TrimStart(' ', ':', '-');

            if (token.Length == 0 || token == "SAFE" || token == "NONE" || token == "UNKNOWN")
                return StashRiskTier.Unknown;

            // Exact tier tokens ("D", "C", "B", "A", "S", "S+", "S++", "S+++", or "D-", "A+", etc.).
            // Multi-letter words like "CUSTOM", "DANGER", "ALPHA", "BETA" fall back to Unknown.
            char first = token[0];
            bool validSuffix = true;
            for (int i = 1; i < token.Length; i++)
            {
                char suffix = token[i];
                if (suffix != '+' && suffix != '-' && suffix != ' ')
                {
                    validSuffix = false;
                    break;
                }
            }

            if (!validSuffix)
                return StashRiskTier.Unknown;

            switch (first)
            {
                case 'D': return StashRiskTier.D;
                case 'C': return StashRiskTier.C;
                case 'B': return StashRiskTier.B;
                case 'A': return StashRiskTier.A;
                case 'S': return StashRiskTier.S;
                default: return StashRiskTier.Unknown;
            }
        }

        internal static string ForRisk(StashRiskTier tier)
        {
            switch (tier)
            {
                case StashRiskTier.D: return PoolRiskD;
                case StashRiskTier.C: return PoolRiskC;
                case StashRiskTier.B: return PoolRiskB;
                case StashRiskTier.A: return PoolRiskA;
                case StashRiskTier.S: return PoolRiskS;
                default: return PoolRiskB;
            }
        }

        internal static bool IsUntouchedDefaultPool(string configuredPool) =>
            string.IsNullOrWhiteSpace(configuredPool)
            || string.Equals(configuredPool.Trim(), Default, StringComparison.Ordinal);

        /// <summary>
        /// Uses the Moon-Risk-tiered curated pool when the host left <c>Loot Pool</c> at its shipped default,
        /// while preserving explicit custom host pool strings verbatim.
        /// </summary>
        internal static string SelectPoolString(string configuredPool, StashRiskTier tier) =>
            IsUntouchedDefaultPool(configuredPool) ? ForRisk(tier) : configuredPool;

        /// <summary>
        /// Scales total locker item draws by Moon Risk tier (at default <paramref name="configuredBaseRolls"/> = 2:
        /// 2 on D/C, 2-3 on B/Unknown, 3 on A, 3-4 on S/S+). Explicit 0 disables locker loot.
        /// </summary>
        internal static int ResolveRollCount(StashRiskTier tier, int configuredBaseRolls, double random01)
        {
            if (configuredBaseRolls <= 0)
                return 0;

            bool bonusRoll = random01 >= 0.5d;
            switch (tier)
            {
                case StashRiskTier.D:
                case StashRiskTier.C:
                    return configuredBaseRolls;
                case StashRiskTier.B:
                case StashRiskTier.Unknown:
                    return configuredBaseRolls + (bonusRoll ? 1 : 0);
                case StashRiskTier.A:
                    return configuredBaseRolls + 1;
                case StashRiskTier.S:
                    return configuredBaseRolls + 1 + (bonusRoll ? 1 : 0);
                default:
                    return configuredBaseRolls;
            }
        }

        internal static float RiskScrapValueFactor(StashRiskTier tier)
        {
            switch (tier)
            {
                case StashRiskTier.D: return 0.42f;
                case StashRiskTier.C: return 0.48f;
                case StashRiskTier.B:
                case StashRiskTier.Unknown: return 0.55f;
                case StashRiskTier.A: return 0.64f;
                case StashRiskTier.S: return 0.75f;
                default: return 0.55f;
            }
        }

        internal static int RiskScrapValueFloor(StashRiskTier tier)
        {
            switch (tier)
            {
                case StashRiskTier.D: return 22;
                case StashRiskTier.C: return 26;
                case StashRiskTier.B:
                case StashRiskTier.Unknown: return 32;
                case StashRiskTier.A: return 38;
                case StashRiskTier.S: return 45;
                default: return 32;
            }
        }

        /// <summary>
        /// Computes risk-scaled scrap value from an item's raw <c>[minValue, maxValue]</c> range.
        /// Non-scrap or zero-value scrap items (such as Y4NGZUpgrades Token Coins with min=0, max=0) are skipped by the caller.
        /// </summary>
        internal static int ResolveScrapValue(int itemMinValue, int itemMaxValue, StashRiskTier tier, float random01)
        {
            int rawMin = Math.Max(1, itemMinValue);
            int rawMax = Math.Max(rawMin, itemMaxValue);
            float t = random01 < 0f ? 0f : (random01 > 1f ? 1f : random01);
            float rawSample = rawMin + (rawMax - rawMin) * t;
            int scaled = (int)Math.Round(rawSample * RiskScrapValueFactor(tier));
            return Math.Max(RiskScrapValueFloor(tier), scaled);
        }

        // Keeps, in order, the entries whose name resolve maps to a non-null value: compacts entries in
        // place and appends each kept entry's value to resolved, so resolved[i] belongs to entries[i].
        internal static void KeepResolved<T>(List<WeightedLootEntry> entries, Func<string, T> resolve, List<T> resolved) where T : class
        {
            int kept = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                WeightedLootEntry entry = entries[i];
                T value = resolve(entry.Name);
                if (value == null)
                    continue;

                entries[kept++] = entry;
                resolved.Add(value);
            }

            if (kept < entries.Count)
                entries.RemoveRange(kept, entries.Count - kept);
        }
    }
}
