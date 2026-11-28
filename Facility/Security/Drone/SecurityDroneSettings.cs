using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Facility.Security.Drone
{
    internal static class SecurityDroneSettings
    {
        // Read by the host only (bay pass, dispatch, queued replay). A round the host's debug force
        // turned on passes the master Security Enabled switch; the drone's own switch still applies.
        internal static bool Enabled =>
            (SecurityTripDirector.ForcedOnThisRoundServer || (CctvModuleConfig.CctvSecurityEnabled?.Value ?? true)) &&
            (SurveillanceBootstrap.Config?.SecurityDroneEnabled?.Value ?? true);

        internal static int MaxAlive => Mathf.Clamp(SurveillanceBootstrap.Config?.SecurityDroneMaxAlive?.Value ?? 2, 1, 4);
        internal static int Health => Mathf.Clamp(SurveillanceBootstrap.Config?.SecurityDroneHealth?.Value ?? 3, 1, 10);
        internal static int ShockDamage => Mathf.Clamp(SurveillanceBootstrap.Config?.SecurityDroneShockDamage?.Value ?? 10, 1, 100);
        internal static float ShockIntervalSeconds => Mathf.Clamp(SurveillanceBootstrap.Config?.SecurityDroneShockIntervalSeconds?.Value ?? 3f, 0.5f, 10f);
        internal static int BaysPerInterior => Mathf.Clamp(SurveillanceBootstrap.Config?.SecurityDroneBaysPerInterior?.Value ?? 1, 1, 2);
        internal static float BreakOffDistanceMeters => Mathf.Clamp(SurveillanceBootstrap.Config?.SecurityDroneBreakOffDistanceMeters?.Value ?? 15f, 8f, 30f);
        internal static float SearchSeconds => Mathf.Clamp(SurveillanceBootstrap.Config?.SecurityDroneSearchSeconds?.Value ?? 5f, 1f, 30f);
        internal static int ShocksPerDispatch => Mathf.Clamp(SurveillanceBootstrap.Config?.SecurityDroneShocksPerDispatch?.Value ?? 3, 1, 10);
    }
}
