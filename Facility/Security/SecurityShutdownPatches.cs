using HarmonyLib;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// Vanilla guards for a held security shutdown (#1741). Each prefix lets the original run
    /// unless <see cref="SecurityShutdownService"/> reports a held shutdown (and, for the doors,
    /// the locked-doors flag), so the patches are inert in every other moment. The flags are
    /// replicated network variables, so every peer, late joiners included, refuses the same calls.
    /// </summary>
    [HarmonyPatch]
    internal static class SecurityShutdownPatches
    {
        // Every peer. Power-off on a closed big door sets its animator open
        // (TerminalAccessibleObject.OnPowerSwitch); a locked door ignores the power-off instead and
        // stays powered. When the lock lifts and the facility power is not coming back (apparatus
        // pulled, breaker lever down), SecurityShutdownService hands the doors that power-off then.
        [HarmonyPatch(typeof(TerminalAccessibleObject), nameof(TerminalAccessibleObject.OnPowerSwitch))]
        [HarmonyPrefix]
        private static bool OnPowerSwitchPrefix(TerminalAccessibleObject __instance, bool switchedOn)
        {
            return switchedOn || !__instance.isBigDoor || !SecurityShutdownService.DoorsLocked;
        }

        // Every peer. Every door-open path ends here: the terminal toggle, SetDoorLocalClient and
        // SetDoorOpenClientRpc from the host.
        [HarmonyPatch(typeof(TerminalAccessibleObject), nameof(TerminalAccessibleObject.SetDoorOpen))]
        [HarmonyPrefix]
        private static bool SetDoorOpenPrefix(TerminalAccessibleObject __instance, bool open)
        {
            return !open || !__instance.isBigDoor || !SecurityShutdownService.DoorsLocked;
        }

        // The typing peer. Refused before the code event runs, so a locked door does not start
        // its terminal cooldown either.
        [HarmonyPatch(typeof(TerminalAccessibleObject), nameof(TerminalAccessibleObject.CallFunctionFromTerminal))]
        [HarmonyPrefix]
        private static bool CallFunctionFromTerminalPrefix(TerminalAccessibleObject __instance)
        {
            if (!__instance.isBigDoor || !SecurityShutdownService.DoorsLocked)
                return true;

            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.CctvSecurity] SECURITY_SHUTDOWN refused terminal code {__instance.objectCode}: security doors are locked.");
            return false;
        }

        // Host only: vanilla SwitchPower returns at once on a client. Every call that runs is
        // recorded so the shutdown knows whether the power was on when it began; a refused power-on
        // (a breaker lever that landed mid-hold) is recorded so the shutdown's end can hand it back.
        [HarmonyPatch(typeof(RoundManager), nameof(RoundManager.SwitchPower))]
        [HarmonyPrefix]
        private static bool SwitchPowerPrefix(RoundManager __instance, bool on)
        {
            if (!__instance.IsServer)
                return true;

            if (on && !SecurityShutdownService.AllowsPowerOn)
            {
                SecurityShutdownService.RecordRefusedPowerOn(__instance);
                CctvModuleConfig.Log?.LogInfo(
                    "[MoonContracts.CctvSecurity] SECURITY_SHUTDOWN refused facility power-on: shutdown holds.");
                return false;
            }

            SecurityShutdownService.RecordHostPowerSwitch(__instance, on);
            return true;
        }

        // Every peer: the lights stay off while the shutdown holds, whoever asks (the CCTV
        // siren's blackout restore, a late joiner's level-start power-on). A lights-on that goes
        // through also brings back the lights a siren pulse left dark for the shutdown.
        // #1741 Y1: any lights switch, on or off, first ends a camera lock's tile flicker with an
        // exact restore, so vanilla's power state machine never starts from a flickered-off light,
        // and a switch that goes through holds off new flickers while vanilla's animator sweep runs.
        [HarmonyPatch(typeof(RoundManager), nameof(RoundManager.TurnOnAllLights))]
        [HarmonyPrefix]
        private static bool TurnOnAllLightsPrefix(bool on)
        {
            CctvTripTileReaction.EndFlicker();
            if (!on)
            {
                CctvTripTileReaction.NoteLightsSwitching();
                return true;
            }
            if (!SecurityShutdownService.AllowsPowerOn)
                return false;

            CctvTripTileReaction.NoteLightsSwitching();
            CctvSecurityLightPulse.ReleaseParkedLights();
            return true;
        }

        // Every peer, UX only: the lever the local player pulls does not flip while the shutdown
        // holds. BreakerBox.SwitchBreaker itself is not guarded: a lever flip that still lands
        // (a peer that has not seen the flag yet) keeps leversSwitchedOff in step with the levers
        // on every peer, the host's SwitchPower guard above refuses the power-on it may ask for, and
        // the shutdown's end applies the breaker rule (SecurityShutdownService.EndServer).
        [HarmonyPatch(typeof(AnimatedObjectTrigger), nameof(AnimatedObjectTrigger.TriggerAnimation))]
        [HarmonyPrefix]
        private static bool TriggerAnimationPrefix(AnimatedObjectTrigger __instance)
        {
            return !SecurityShutdownService.IsHeld || !IsBreakerLever(__instance);
        }

        // Each breaker lever's trigger sits on the switch animator's own object (BreakerBox.SetSwitchesOff).
        private static bool IsBreakerLever(AnimatedObjectTrigger trigger)
        {
            BreakerBox box = UnityEngine.Object.FindObjectOfType<BreakerBox>();
            if (box == null || box.breakerSwitches == null)
                return false;

            for (int i = 0; i < box.breakerSwitches.Length; i++)
            {
                Animator lever = box.breakerSwitches[i];
                if (lever != null && lever.gameObject == trigger.gameObject)
                    return true;
            }

            return false;
        }
    }
}
