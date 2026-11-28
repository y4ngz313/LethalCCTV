using System;
using Y4NGZCore.Lifecycle;

namespace Y4NGZCompany.Bootstrap
{
    /// <summary>
    /// LethalCCTV's reactions to Core's round events, under this plugin's GUID. Within a moment
    /// they run by order; each reaction checks host or client itself. The bootstrap binds the
    /// handlers once from plugin Awake; plain BCL, so the lifecycle suite runs this table with
    /// stub handlers.
    /// </summary>
    internal static class CctvRoundEventSubscriptions
    {
        internal const int SupportStateOrder = 710;
        internal const int PlanetCardOrder = 730;
        internal const int DroneResponderOrder = 750;

        internal static void Subscribe(
            Action ensureSupportState, Action endPlanetCard, Action registerDroneResponder, Action<string> warn)
        {
            // The support tick driver is session-scoped: it runs the security ticks, and through
            // them the warning beam, detection beep and spotting alert, on every client, host or
            // not. EnsureInitialized is idempotent, and client parity holds although the director
            // starts ticking early: the security-active set is a pure function of the shared
            // server clock and map seed.
            Subscribe(RoundEvent.SessionStarted, SupportStateOrder, "CctvSupportState.EnsureInitialized",
                ensureSupportState, warn);
            Subscribe(RoundEvent.ShipLeft, PlanetCardOrder, "CctvPlanetCardPresentation.End", endPlanetCard, warn);
            Subscribe(RoundEvent.ShipReadyToLand, PlanetCardOrder, "CctvPlanetCardPresentation.End", endPlanetCard, warn);
            Subscribe(RoundEvent.SessionStarted, DroneResponderOrder, "SecurityDroneResponder.RegisterOnHost",
                registerDroneResponder, warn);
        }

        private static void Subscribe(RoundEvent moment, int order, string label, Action callback, Action<string> warn)
        {
            if (!RoundEvents.Subscribe(moment, SurveillancePluginInfo.PLUGIN_GUID, order, label, callback))
                warn($"[LethalCCTV] Round event {moment} refused subscriber '{label}'; it will not run "
                    + "this session; check for a second LethalCCTV start or an early plugin teardown.");
        }
    }
}
