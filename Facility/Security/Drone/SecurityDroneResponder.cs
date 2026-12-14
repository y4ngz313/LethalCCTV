using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Facility.Security.Drone
{
    /// <summary>
    /// #1741: the drone's side of slice A's security response contract. The trip's
    /// <see cref="SecurityTripContext.PlayerClientId"/> is already the allPlayerScripts index the
    /// fleet uses, so it forwards unchanged. Registered on the host at StartOfRound.Start and
    /// unregistered on disconnect and scene teardown (<see cref="SecurityDroneLifecyclePatches"/>).
    /// </summary>
    internal sealed class SecurityDroneResponder : ISecurityResponder
    {
        internal static readonly SecurityDroneResponder Instance = new SecurityDroneResponder();

        private SecurityDroneResponder()
        {
        }

        /// <summary>Host: registers the drone responder; a repeat call is a no-op.</summary>
        internal static void RegisterOnHost()
        {
            if (IsRegistered())
                return;
            SecurityResponders.Register(SecurityResponseKind.Drone, Instance);
            SurveillanceBootstrap.Log?.LogInfo("[SecurityDrone] Drone responder registered for SecurityResponseKind.Drone (host start).");
        }

        /// <summary>Removes the drone responder if it is the registered one.</summary>
        internal static void Unregister(string reason)
        {
            if (!IsRegistered())
                return;
            SecurityResponders.Unregister(SecurityResponseKind.Drone, Instance);
            SurveillanceBootstrap.Log?.LogInfo($"[SecurityDrone] Drone responder unregistered ({reason}).");
        }

        public bool Dispatch(in SecurityTripContext ctx)
        {
            return SecurityDroneFleetModel.SendsDrone(
                SecurityDroneFleet.Dispatch(ctx.PlayerClientId, ctx.Position, $"origin={ctx.Origin} heat={ctx.HeatTier}/{ctx.CapTier}", ctx.Investigation));
        }

        public void RecallAll()
        {
            SecurityDroneFleet.RecallAll();
        }

        public void SetHoldDespawn(bool hold)
        {
            SecurityDroneFleet.SetHoldDespawn(hold);
        }

        private static bool IsRegistered()
        {
            return SecurityResponders.TryGet(SecurityResponseKind.Drone, out ISecurityResponder current) && ReferenceEquals(current, Instance);
        }
    }
}
