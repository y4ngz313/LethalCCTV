using System;
using HarmonyLib;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// LethalCCTV's rows on the vanilla STORE page (<see cref="VanillaStoreRows"/>). DawnLib's
    /// TextPostProcess hook runs around every TextPostProcess postfix and rebuilds SHIP UPGRADES, so
    /// the rows are fixed on the screen LoadNewNode wrote. Last, so every other postfix has written
    /// the screen first. Each peer reads its own OpenBodyCams suppression and synced unlockable flags.
    /// </summary>
    [HarmonyPatch(typeof(Terminal), "LoadNewNode")]
    internal static class CctvVanillaStoreRowsPatch
    {
        private static bool _failureLogged;

        [HarmonyPostfix]
        [HarmonyPriority(Priority.Last)]
        private static void Postfix(Terminal __instance)
        {
            if (__instance == null || __instance.screenText == null)
                return;

            try
            {
                string text = __instance.screenText.text;
                string updated = VanillaStoreRows.Apply(
                    text, OpenBodyCamsCompat.BodycamPurchaseBlocked, CCTVTerminalUnlockable.IsPurchased());
                if (string.Equals(updated, text, StringComparison.Ordinal))
                    return;

                // Vanilla's own screen write (Terminal.cs:244-246), so TextChanged counts no typing.
                __instance.modifyingText = true;
                __instance.screenText.text = updated;
                __instance.currentText = __instance.screenText.text;
                __instance.textAdded = 0;
            }
            catch (Exception ex)
            {
                if (_failureLogged)
                    return;
                _failureLogged = true;
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Vanilla store rows left unchanged: {ex.Message}");
            }
        }
    }
}
