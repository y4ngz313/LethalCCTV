using HarmonyLib;

namespace Y4NGZCompany.Facility.Security
{
    [HarmonyPatch]
    internal static class CctvPlanetCardResetPatch
    {
        [HarmonyPatch(typeof(StartOfRound), "EndOfGameClientRpc")]
        [HarmonyPostfix]
        private static void OnEndOfGame() => CctvPlanetCardPresentation.End();

        [HarmonyPatch(typeof(GameNetworkManager), "Disconnect")]
        [HarmonyPostfix]
        private static void OnDisconnect() => CctvPlanetCardPresentation.End();
    }
}
