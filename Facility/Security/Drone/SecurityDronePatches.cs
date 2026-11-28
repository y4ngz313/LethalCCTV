using System;
using HarmonyLib;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;

namespace Y4NGZCompany.Facility.Security.Drone
{
    /// <summary>
    /// #1741: vanilla EnemyAI.Update calls SetClientCalculatingAI(true) on the owner every frame,
    /// which switches the NavMeshAgent on. The drone flies by transform and never navigates, so
    /// for it only the flag is kept and the agent stays off (the Seraphim's #1336 precedent).
    /// </summary>
    [HarmonyPatch(typeof(EnemyAI), nameof(EnemyAI.SetClientCalculatingAI))]
    internal static class SecurityDroneAgentEnablePatch
    {
        [HarmonyPrefix]
        private static bool Prefix(EnemyAI __instance, bool enable)
        {
            if (!(__instance is SecurityDroneAI))
                return true;
            __instance.isClientCalculatingAI = enable;
            return false;
        }
    }

    /// <summary>
    /// Drone fleet and responder lifecycle. The host registers the drone responder at Core's
    /// session start; ShipLeave despawns every drone (host) and clears the fleet; disconnect and
    /// scene teardown forget the responder and the fleet without network calls.
    /// </summary>
    [HarmonyPatch]
    internal static class SecurityDroneLifecyclePatches
    {
        /// <summary>The SessionStarted round-event handler the bootstrap subscribes.</summary>
        internal static void OnSessionStarted()
        {
            Guard("host start", () =>
            {
                if (CctvNetworkRole.IsServer())
                    SecurityDroneResponder.RegisterOnHost();
            });
        }

        [HarmonyPatch(typeof(StartOfRound), "ShipLeave")]
        [HarmonyPostfix]
        private static void OnShipLeave()
        {
            Guard("ship leave", SecurityDroneFleet.ResetRound);
        }

        [HarmonyPatch(typeof(GameNetworkManager), nameof(GameNetworkManager.Disconnect))]
        [HarmonyPostfix]
        private static void OnDisconnect()
        {
            Guard("disconnect", () =>
            {
                SecurityDroneResponder.Unregister("disconnect");
                SecurityDroneFleet.Clear();
            });
        }

        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.OnDestroy))]
        [HarmonyPostfix]
        private static void OnStartOfRoundDestroy()
        {
            Guard("StartOfRound destroyed", () =>
            {
                SecurityDroneResponder.Unregister("StartOfRound destroyed");
                SecurityDroneFleet.Clear();
            });
        }

        // A postfix exception would surface in the vanilla caller (ShipLeave, Disconnect, the shovel RPC).
        internal static void Guard(string boundary, Action action)
        {
            try
            {
                action();
            }
            catch (Exception e)
            {
                SurveillanceBootstrap.Log?.LogError($"[SecurityDrone] Lifecycle step '{boundary}' failed: {e}");
            }
        }
    }

    /// <summary>
    /// A vanilla shovel wind-up (<c>Shovel.reelUpShovel</c> sends <c>ReelUpSFXServerRpc</c> once per wind-up) makes the drones
    /// near the swinging player flinch. Host only, and only when the RPC executes: the prefix reads the stage, which the RPC
    /// body resets before it returns, and the postfix acts on it.
    /// </summary>
    [HarmonyPatch(typeof(Shovel), nameof(Shovel.ReelUpSFXServerRpc))]
    internal static class SecurityDroneShovelPatch
    {
        [HarmonyPrefix]
        private static void Prefix(Shovel __instance, out bool __state)
        {
            __state = CctvNetworkRole.IsServer() && CctvRpcStage.IsExecuting(__instance);
        }

        [HarmonyPostfix]
        private static void Postfix(Shovel __instance, bool __state)
        {
            if (__state)
            {
                // Captured inside the branch, so a call that does nothing allocates no closure.
                var holder = __instance.playerHeldBy;
                SecurityDroneLifecyclePatches.Guard("shovel wind-up", () => SecurityDroneAI.ServerOnShovelWindUp(holder));
            }
        }
    }
}
