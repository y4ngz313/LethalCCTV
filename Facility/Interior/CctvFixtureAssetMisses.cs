using BepInEx.Logging;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.Facility.Interior
{
    /// <summary>
    /// The fixture bundle's lines: the Warning for an asset a resolved bundle does not hold and the Error for
    /// no bundle at all. Plain BCL plus the log gate, so an off-engine row drives them with a recorder.
    /// </summary>
    internal static class CctvFixtureAssetMisses
    {
        /// <summary>
        /// Warns once per session per bundle, type and asset. A missing asset in a shipped bundle holds
        /// until the bundle is replaced, so the round never re-arms it.
        /// </summary>
        internal static void Report(ManualLogSource log, string bundleName, string assetType, string assetName, int bundleAssetCount)
        {
            if (!LogGate.Once("LethalCCTV.FixtureAsset.missing." + bundleName + "." + assetType + "." + assetName, LogScope.Session))
                return;

            log?.LogWarning(
                $"[LethalCCTV] Fixture asset '{assetName}' ({assetType}) is not in bundle '{bundleName}', which holds {bundleAssetCount} assets; "
                + "that fixture or clip uses its generated fallback or is not built; check that the bundle matches this LethalCCTV version.");
        }

        /// <summary>
        /// Errors once per session when neither fixture bundle could be opened. Bundle resolution runs once
        /// per session, so the round never re-arms it.
        /// </summary>
        internal static void ReportBundleUnavailable(ManualLogSource log, string ownBundleName, string contractsBundleName)
        {
            if (!LogGate.Once("LethalCCTV.FixtureBundle.unavailable", LogScope.Session))
                return;

            log?.LogError(
                $"[LethalCCTV] Neither {ownBundleName} nor {contractsBundleName} could be opened; the mainframe and Company Stashes are not placed.");
        }
    }
}
