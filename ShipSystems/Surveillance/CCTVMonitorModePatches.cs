using GameNetcodeStuff;
using HarmonyLib;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Coordinates vanilla/GeneralImprovements map-screen power calls with CCTV's
    /// 3-state red bezel cycle (Vanilla -&gt; CCTV -&gt; Off -&gt; Vanilla when landed;
    /// Vanilla &lt;-&gt; Off in orbit).
    ///
    /// - <c>SwitchScreenButton</c>: Unpurchased, unowned maps retain vanilla power,
    ///   and GeneralImprovements retains full monitor-group power whenever CCTV does
    ///   not target or own GI's <c>BigMiddle/MScreen</c> map surface. When CCTV owns
    ///   or targets the map screen after purchase, direct <c>SwitchScreenButton</c>
    ///   calls route through <see cref="CCTVMonitorFeedSync.RequestMonitorCycle"/>
    ///   rather than letting GI/vanilla blank a live CCTV binding mid-frame.
    /// - <c>SwitchScreenOn</c>: External power-off calls (lightning power surge,
    ///   ship-power blackout, other mods) release CCTV bindings at high priority
    ///   before vanilla or GI writes <c>offScreenMat</c>, and the postfix reconciles
    ///   <see cref="CCTVMonitorFeedSync"/> with any external power-on or power-off
    ///   (radar target switch, terminal switch, orbit display restore, power surge)
    ///   so CCTV never fights vanilla power state.
    /// </summary>
    [HarmonyPatch]
    internal static class CCTVMonitorModeButtonPatch
    {
        [HarmonyPatch(typeof(ManualCameraRenderer), nameof(ManualCameraRenderer.SwitchScreenButton))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        private static bool SwitchScreenButtonPrefix(ManualCameraRenderer __instance)
        {
            StartOfRound sor = StartOfRound.Instance;
            if (sor == null || __instance != sor.mapScreen)
                return true;

            bool purchased = CCTVTerminalUnlockable.IsPurchased();
            bool ownsGiMap = CCTVVanillaMonitorDisplay.OwnsGeneralImprovementsMapScreen();
            bool ownsMapSlot = ownsGiMap ||
                CCTVVanillaMonitorDisplay.TryDescribeOwnedScreenSlot(__instance.mesh, __instance.materialIndex, out _);
            bool giWallActive = CCTVVanillaMonitorDisplay.IsGeneralImprovementsMonitorWallActive();
            bool targetsGiMap = giWallActive && CCTVVanillaMonitorDisplay.TargetsGeneralImprovementsMapScreen();

            if (!CctvBezelButtonPolicy.ShouldInterceptSwitchScreenButton(
                    purchased, ownsMapSlot, giWallActive, targetsGiMap))
            {
                return true;
            }

            // Entitlement cleared before display teardown released its bindings: drop CCTV
            // ownership first so vanilla's power toggle runs cleanly instead of blinking.
            if (!purchased)
            {
                CCTVVanillaMonitorDisplay.SetCctvModeActive(false, announce: false);
                return true;
            }

            PlayerControllerB local = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            CCTVMonitorFeedSync.RequestMonitorCycle(local);
            return false;
        }

        [HarmonyPatch(typeof(ManualCameraRenderer), nameof(ManualCameraRenderer.SwitchScreenOn))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        private static void SwitchScreenOnPrefix(ManualCameraRenderer __instance, bool on)
        {
            if (on || CCTVMonitorFeedSync.IsApplyingMonitorPower)
                return;

            StartOfRound sor = StartOfRound.Instance;
            if (sor == null || __instance != sor.mapScreen)
                return;

            if (!CCTVVanillaMonitorDisplay.IsCctvModeActive)
                return;

            CCTVMonitorFeedSync.PrepareForExternalPowerOff();
        }

        [HarmonyPatch(typeof(ManualCameraRenderer), nameof(ManualCameraRenderer.SwitchScreenOn))]
        [HarmonyPostfix]
        private static void SwitchScreenOnPostfix(ManualCameraRenderer __instance, bool on)
        {
            if (CCTVMonitorFeedSync.IsApplyingMonitorPower)
                return;

            StartOfRound sor = StartOfRound.Instance;
            if (sor == null || __instance != sor.mapScreen)
                return;

            CCTVMonitorFeedSync.NotifyExternalMapScreenPowerChanged(on);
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
            CCTVVanillaMonitorDisplay.ObserveDriver(__instance);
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
