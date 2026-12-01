using HarmonyLib;
using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// After purchase, the red bezel button controls the CCTV feed or entry
    /// fallback rather than map power. Unpurchased, unowned maps retain vanilla power.
    /// The serialized onInteract event is retained by CCTVVanillaMonitorButtons;
    /// this prefix is defense in depth for anything else that invokes
    /// SwitchScreenButton on the map screen (other mods, the window before the
    /// takeover probe runs).
    /// SwitchScreenOn(true) is untouched, so vanilla code paths that force the
    /// screen back on (radar target switch) keep working.
    ///
    /// The cancellation applies only while CCTV owns the map screen. With
    /// GeneralImprovements' UseBetterMonitors the map-screen power toggle is the power
    /// switch for the entire replacement monitor group (SyncExtraMonitorsPower, on by
    /// default): GI's SwitchScreenOn prefix repaints its BigMiddle map surface
    /// (Monitors/BigMiddle/MScreen) through Monitors.UpdateMapMaterial. The CCTV feed
    /// takes that surface by default, so letting the press through would blank the live
    /// feed to GI's offScreenMat (and re-blank it on every subsequent press) until a
    /// reassert pass restored it. So while CCTV owns the map screen the red bezel button
    /// is the CCTV control and the vanilla/GI power toggle is swallowed; when it does not
    /// (feed left on the vanilla wall, or a configured GI index that is not the map
    /// screen), GI keeps full control of monitor power.
    ///
    /// Priority note: GI patches ManualCameraRenderer.SwitchScreenOn, not
    /// SwitchScreenButton, so cancelling here already means SwitchScreenOn — and
    /// therefore UpdateMapMaterial — is never reached from the button. High
    /// priority is set anyway so that any other mod prefixing this same method at
    /// default priority cannot run its own power handling ahead of the decision.
    /// </summary>
    [HarmonyPatch(typeof(ManualCameraRenderer), nameof(ManualCameraRenderer.SwitchScreenButton))]
    internal static class CCTVMonitorModeButtonPatch
    {
        [HarmonyPriority(Priority.High)]
        private static bool Prefix(ManualCameraRenderer __instance)
        {
            StartOfRound sor = StartOfRound.Instance;
            if (sor == null || __instance != sor.mapScreen)
                return true;

            // Entitlement can clear before display teardown releases its bindings.
            // Never let that short window power off a still-owned map surface.
            if (!CCTVTerminalUnlockable.IsPurchased() &&
                !CCTVVanillaMonitorDisplay.OwnsGeneralImprovementsMapScreen() &&
                !CCTVVanillaMonitorDisplay.TryDescribeOwnedScreenSlot(__instance.mesh, __instance.materialIndex, out _))
                return true;

            if (CCTVVanillaMonitorDisplay.IsGeneralImprovementsMonitorWallActive() &&
                !CCTVVanillaMonitorDisplay.OwnsGeneralImprovementsMapScreen())
            {
                return true; // GI owns monitor power on its own wall
            }

            return false; // power toggle removed
        }
    }

    /// <summary>
    /// Leaving the moon resets the shared feed state: monitor returns to the
    /// vanilla display, the operator claim clears, and any active CCTV session
    /// closes. These StartOfRound hooks run on every client, so the reset is
    /// deterministic without a network broadcast.
    /// </summary>
    [HarmonyPatch]
    internal static class CCTVMonitorModeShipLeavePatch
    {
        [HarmonyPostfix]
        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.ShipLeave))]
        private static void OnShipLeave()
        {
            ResetForOrbit("ship-leave");
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.ShipLeaveAutomatically))]
        private static void OnShipLeaveAutomatically()
        {
            ResetForOrbit("ship-leave-auto");
        }

        [HarmonyPostfix]
        [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.Disconnect))]
        private static void OnDisconnect()
        {
            ResetForOrbit("disconnect");
        }

        private static void ResetForOrbit(string reason)
        {
            // Exit first so the focus cleanup (input locks, controller swap,
            // ChairExited) runs while the session state is still coherent.
            MonitorFocus.ForceExit(reason);
            CCTVMonitorFeedSync.ResetForOrbit(reason);
        }
    }

    [HarmonyPatch(typeof(ManualCameraRenderer), "Update")]
    internal static class CCTVMonitorOwnershipManualCameraRendererUpdatePatch
    {
        private static bool Prefix(ManualCameraRenderer __instance)
        {
            if (!CCTVVanillaMonitorDisplay.ShouldSuppressVanillaMonitorRendererUpdate(__instance))
                return true;

            CCTVVanillaMonitorDisplay.ReassertCctvScreenOwnershipAfterVanilla(isLateUpdate: false);
            return false;
        }

        private static void Postfix(ManualCameraRenderer __instance, bool __runOriginal)
        {
            if (!__runOriginal)
                return;
            if (!CCTVVanillaMonitorDisplay.ShouldSuppressVanillaMonitorRendererUpdate(__instance))
                return;

            CCTVVanillaMonitorDisplay.ReassertCctvScreenOwnershipAfterVanilla(isLateUpdate: false);
        }
    }

    [HarmonyPatch(typeof(StartOfRound), "LateUpdate")]
    internal static class CCTVMonitorOwnershipStartOfRoundLateUpdatePatch
    {
        private static void Postfix()
        {
            CCTVVanillaMonitorDisplay.ReassertCctvScreenOwnershipAfterVanilla(isLateUpdate: true);
        }
    }
}
