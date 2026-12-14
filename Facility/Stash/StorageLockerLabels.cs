using System;
using System.Collections.Generic;
using System.Globalization;

namespace Y4NGZCompany.Facility.Stash
{
    /// <summary>
    /// Canonical player-facing Storage Locker naming and 1-based locker numbering rules (#2226 D5),
    /// kept pure and UnityEngine-free so Mainframe LOCKER CODES, CCTV feed target boxes, scan nodes,
    /// interact prompts, and regression checks all share one numbering and naming authority.
    /// </summary>
    internal static class StorageLockerLabels
    {
        internal const string Singular = "Storage Locker";
        internal const string SingularUpper = "STORAGE LOCKER";
        internal const string ShortUpper = "LOCKER";
        internal const string KeypadUpper = "STORAGE LOCKER KEYPAD";
        internal const string RadarAbbreviation = "LK";
        internal const string OpenInteractVerb = "Open Storage Locker";

        /// <summary>
        /// Resolves the deterministic 1-based locker index for <paramref name="targetNetworkObjectId"/>
        /// in ascending <c>NetworkObjectId</c> spawn order — the exact order <c>MainframeSupport.WriteStashCodesServer</c>
        /// assigns <c>StashCodeEntry.Index = i + 1</c>. Returns 0 when not found.
        /// </summary>
        internal static int ResolveOneBasedOrder(ulong targetNetworkObjectId, IReadOnlyList<ulong> spawnedNetworkObjectIds)
        {
            if (spawnedNetworkObjectIds == null || spawnedNetworkObjectIds.Count == 0)
                return 0;

            bool found = false;
            int strictlySmaller = 0;
            for (int i = 0; i < spawnedNetworkObjectIds.Count; i++)
            {
                ulong candidate = spawnedNetworkObjectIds[i];
                if (candidate == targetNetworkObjectId)
                {
                    found = true;
                }
                else if (candidate < targetNetworkObjectId)
                {
                    bool duplicate = false;
                    for (int j = 0; j < i; j++)
                    {
                        if (spawnedNetworkObjectIds[j] == candidate)
                        {
                            duplicate = true;
                            break;
                        }
                    }
                    if (!duplicate)
                        strictlySmaller++;
                }
            }

            return found ? strictlySmaller + 1 : 0;
        }

        internal static string FormatMainframeLabel(int oneBasedIndex) =>
            oneBasedIndex > 0
                ? ShortUpper + " " + oneBasedIndex.ToString(CultureInfo.InvariantCulture)
                : ShortUpper;

        internal static string FormatCctvOverlayLabel(int oneBasedIndex) =>
            oneBasedIndex > 0
                ? ShortUpper + " " + oneBasedIndex.ToString(CultureInfo.InvariantCulture)
                : ShortUpper;

        internal static string FormatScanHeader(int oneBasedIndex) =>
            oneBasedIndex > 0
                ? Singular + " " + oneBasedIndex.ToString(CultureInfo.InvariantCulture)
                : Singular;

        internal static bool IsLockerScanHeader(string headerText)
        {
            if (string.IsNullOrWhiteSpace(headerText))
                return false;

            return headerText.StartsWith(Singular, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(headerText, "Company Stash", StringComparison.OrdinalIgnoreCase);
        }
    }
}
