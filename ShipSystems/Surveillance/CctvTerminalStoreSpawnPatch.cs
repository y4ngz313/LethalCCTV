using HarmonyLib;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Wakes the terminal prefab for vanilla-store purchases (#393) and vanilla save-load
    /// spawns (#1367), including terminals granted by the host's free-terminal setting.
    /// Vanilla's <c>StartOfRound.SpawnUnlockable</c> instantiates the registered prefab
    /// directly. Our template is deliberately kept inactive, and Netcode drops the
    /// NetworkBehaviours of a disabled object at spawn, so the template is woken for the
    /// length of that one call and put back afterwards.
    /// </summary>
    [HarmonyPatch(typeof(StartOfRound), "SpawnUnlockable")]
    internal static class CctvTerminalStoreSpawnPatch
    {
        // SpawnUnlockable is not reentrant - it neither recurses nor yields - so a single
        // static hand-off between the prefix and the postfix is sufficient.
        private static bool _wokeTemplate;

        [HarmonyPrefix]
        private static void Prefix(int unlockableIndex)
        {
            _wokeTemplate = CCTVTerminalUnlockable.BeginVanillaFurnitureSpawn(unlockableIndex);
        }

        [HarmonyPostfix]
        private static void Postfix(int unlockableIndex)
        {
            bool wokeTemplate = _wokeTemplate;
            _wokeTemplate = false;
            CCTVTerminalUnlockable.EndVanillaFurnitureSpawn(unlockableIndex, wokeTemplate);
        }
    }
}
