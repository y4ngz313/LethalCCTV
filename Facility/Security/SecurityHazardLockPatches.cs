using HarmonyLib;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// SECURITY OFF (#1741, #475): the host turns every turret, landmine and spike trap off through
    /// its vanilla toggle. None of those states is a network variable, so these guards keep them off
    /// for the rest of the round on every peer, late joiners included, while the replicated profile
    /// says security is off. Inert otherwise.
    /// </summary>
    internal static class SecurityHazardLock
    {
        internal static bool Engaged => CctvSecurityState.Current.SecurityOff;
    }

    /// <summary>
    /// Turret.cs:616-685: the terminal code's cooldown event calls ToggleTurretEnabled(true) on the
    /// peer that typed it, which relays through ToggleTurretServerRpc/ClientRpc to
    /// ToggleTurretEnabledLocalClient on every peer. turretActive defaults to true (Turret.cs:36),
    /// so a late joiner's copy starts armed; Update (Turret.cs:141-149) idles while it is false.
    /// </summary>
    [HarmonyPatch]
    internal static class SecurityTurretLockPatches
    {
        [HarmonyPatch(typeof(Turret), nameof(Turret.ToggleTurretEnabled))]
        [HarmonyPrefix]
        private static bool ToggleTurretEnabledPrefix(bool enabled) => !enabled || !SecurityHazardLock.Engaged;

        [HarmonyPatch(typeof(Turret), "ToggleTurretEnabledLocalClient")]
        [HarmonyPrefix]
        private static bool ToggleTurretEnabledLocalClientPrefix(bool enabled) => !enabled || !SecurityHazardLock.Engaged;

        [HarmonyPatch(typeof(Turret), "Update")]
        [HarmonyPrefix]
        private static void UpdatePrefix(Turret __instance)
        {
            if (!__instance.turretActive || !SecurityHazardLock.Engaged)
                return;

            __instance.turretActive = false;
            if (__instance.turretAnimator != null)
                __instance.turretAnimator.SetBool("turretActive", false);
        }
    }

    /// <summary>
    /// Landmine.cs:75-327: mineActivated is local to each peer and defaults to true. OnTriggerEnter
    /// presses a mine without checking it, and the Update teleport path calls
    /// TriggerMineOnLocalClientByExiting without checking it either; only OnTriggerExit does.
    /// The terminal cooldown re-arms through ToggleMine(true) and ToggleMineEnabledLocalClient.
    /// </summary>
    [HarmonyPatch]
    internal static class SecurityLandmineLockPatches
    {
        [HarmonyPatch(typeof(Landmine), nameof(Landmine.ToggleMine))]
        [HarmonyPrefix]
        private static bool ToggleMinePrefix(bool enabled) => !enabled || !SecurityHazardLock.Engaged;

        [HarmonyPatch(typeof(Landmine), nameof(Landmine.ToggleMineEnabledLocalClient))]
        [HarmonyPrefix]
        private static bool ToggleMineEnabledLocalClientPrefix(bool enabled) => !enabled || !SecurityHazardLock.Engaged;

        [HarmonyPatch(typeof(Landmine), "OnTriggerEnter")]
        [HarmonyPrefix]
        private static bool OnTriggerEnterPrefix() => !SecurityHazardLock.Engaged;

        [HarmonyPatch(typeof(Landmine), "TriggerMineOnLocalClientByExiting")]
        [HarmonyPrefix]
        private static bool TriggerMineOnLocalClientByExitingPrefix() => !SecurityHazardLock.Engaged;
    }

    /// <summary>
    /// SpikeRoofTrap.cs:63-249: trapActive is local to each peer and defaults to true; the terminal
    /// cooldown re-arms through ToggleSpikesEnabled(true) and ToggleSpikesEnabledLocalClient.
    /// Update and OnTriggerStay do nothing while trapActive is false.
    /// </summary>
    [HarmonyPatch]
    internal static class SecuritySpikeTrapLockPatches
    {
        [HarmonyPatch(typeof(SpikeRoofTrap), nameof(SpikeRoofTrap.ToggleSpikesEnabled))]
        [HarmonyPrefix]
        private static bool ToggleSpikesEnabledPrefix(bool enabled) => !enabled || !SecurityHazardLock.Engaged;

        [HarmonyPatch(typeof(SpikeRoofTrap), "ToggleSpikesEnabledLocalClient")]
        [HarmonyPrefix]
        private static bool ToggleSpikesEnabledLocalClientPrefix(bool enabled) => !enabled || !SecurityHazardLock.Engaged;

        [HarmonyPatch(typeof(SpikeRoofTrap), nameof(SpikeRoofTrap.Update))]
        [HarmonyPrefix]
        private static void UpdatePrefix(SpikeRoofTrap __instance)
        {
            if (__instance.trapActive && SecurityHazardLock.Engaged)
                __instance.trapActive = false;
        }
    }
}
