using HarmonyLib;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>Ticks the client-local stock-card presentation after vanilla HUD updates.</summary>
    [HarmonyPatch]
    internal static class CctvPlanetCardHook
    {
        [HarmonyPatch(typeof(HUDManager), "Update")]
        [HarmonyPostfix]
        private static void Tick() => CctvPlanetCardPresentation.Tick();
    }
}
