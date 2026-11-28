using System;
using System.Collections.Generic;
using Y4NGZCompany.Core;

namespace Y4NGZCompany.Bootstrap
{
    // The Company Stash Loot Pool defaults. Pure text so the config migration and its regression
    // project link it without the game's assemblies.
    internal static class StashLootPools
    {
        // Y4NGZUpgrades token coins and extra gold bars as the common finds, Better Armory weapons
        // as the rest. Names resolve by Item.itemName when a stash opens and an unavailable item is
        // skipped, so the stash still works without either mod.
        internal const string Default =
            "Gold bar|25|1;Bronze Token|15|1;Silver Token|10|1;Gold Token|5|1;Pistol|7|1;Revolver|6|1;Crowbar|6|1;Machete|5|1;Fire Axe|4|1;Heavy Shotgun|4|1;Assault Rifle|3|1;Bolt-Action Rifle|3|1;Flamethrower|2|1;Extinguisher|2|1;Chainsaw|1|1;RPG-7|1|1;Portal Gun|1|1";

        // Every default shipped before the current one, frozen as literals. A saved pool equal to one
        // of them (outer spaces trimmed; inner spaces, order and case matter) was never edited, so the
        // migration drops it and the bind writes the current default; any other pool is the player's.
        internal static readonly string[] Previous =
        {
            "Shotgun Shells|30|1;.357 Rounds|30|1;Fuel Tank|20|1;Crossbow Bolt|20|2",
            "Shotgun Shells|30|1;Small Caliber Rounds|30|1;Heavy Caliber Rounds|30|1;Fuel Tank|15|1;Pistol|10|1;Bolt-Action Rifle|8|1;Assault Rifle|6|1",
            "Shotgun Shells|30|1;Small Caliber Rounds|30|1;Rifle Rounds|30|1;Fuel Tank|15|1;Pistol|10|1;Bolt-Action Rifle|8|1;Assault Rifle|6|1",
        };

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
