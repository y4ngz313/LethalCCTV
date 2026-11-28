using HarmonyLib;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Wakes the CCTV controls sticky note template for the host's saved ship item load
    /// (#1418). DawnLib's prefix, which replaces <c>StartOfRound.LoadShipGrabbableItems</c>,
    /// and vanilla's own body both clone <see cref="Item.spawnPrefab"/> and spawn the clone.
    /// Our template is deliberately kept inactive, and a clone of it throws
    /// <c>Object is already spawned</c> at that spawn, which aborts the whole load and the
    /// rest of <c>StartOfRound.Start</c> with it, so every ship item is lost. The template is
    /// woken for the length of that one call and put back afterwards, mirroring
    /// <see cref="CctvTerminalStoreSpawnPatch"/> (#393/#1367).
    /// </summary>
    [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.LoadShipGrabbableItems))]
    internal static class CctvStickyNoteLoadPatch
    {
        // LoadShipGrabbableItems is not reentrant - it neither recurses nor yields - so a
        // single static hand-off between the prefix and the finalizer is sufficient. A finalizer,
        // unlike a postfix, also runs when the load throws, so the template is never left active.
        private static bool _wokeTemplate;

        // DawnLib's prefix runs the whole load itself and returns false, so this prefix
        // must run before it; at the default priority it could run after the clones exist.
        [HarmonyPrefix]
        [HarmonyPriority(Priority.First)]
        private static void Prefix(StartOfRound __instance)
        {
            _wokeTemplate = CCTVStickyNoteItem.BeginVanillaItemLoad(__instance);
        }

        [HarmonyFinalizer]
        private static System.Exception Finalizer(StartOfRound __instance, System.Exception __exception)
        {
            bool wokeTemplate = _wokeTemplate;
            _wokeTemplate = false;
            CCTVStickyNoteItem.EndVanillaItemLoad(wokeTemplate, __exception != null);
            CCTVStickyNoteItem.RegisterLoadedShipNotes(__instance);
            return __exception;
        }
    }
}
