using HarmonyLib;

namespace Y4NGZCompany.Facility.Mainframe
{
    /// <summary>
    /// SPAWN SUPPRESS (#1741). Only the host runs the interior spawn clock: RoundManager.Update
    /// returns early off the server, then calls SpawnInsideEnemiesFromVentsIfReady every frame
    /// (RoundManager.cs:2959-2972). That method spawns from every occupied vent whose time is up
    /// and advances currentEnemySpawnIndex (RoundManager.cs:2980-2995). Skipping it holds the vents
    /// and the index, so the pending spawns fire on the first frame after the hold. While spawn
    /// times are pending, the next hour's batch (outside, daytime and the next interior plot)
    /// waits too, since it needs the index past them (RoundManager.cs:2968-2970, 2997-3011).
    /// </summary>
    [HarmonyPatch(typeof(RoundManager), "SpawnInsideEnemiesFromVentsIfReady")]
    internal static class MainframeSpawnSuppressPatch
    {
        [HarmonyPrefix]
        private static bool Prefix() => !MainframeActionEffects.IsSpawnHoldActiveServer();
    }
}
