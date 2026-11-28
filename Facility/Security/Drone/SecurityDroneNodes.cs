namespace Y4NGZCompany.Facility.Security.Drone
{
    /// <summary>
    /// Every name the security drone code looks up in <c>lethalcctv-fixtures.bundle</c>
    /// (docs/assets/41-security-drone.md): prefab short names, node paths, animator parameters
    /// and clip names. Unity-free so a regression row can check them against an offline capture
    /// of the shipped bundle.
    /// </summary>
    internal static class SecurityDroneNodes
    {
        // Prefab short names.
        internal const string DronePrefab = "SecurityDrone";
        internal const string BayPrefab = "SecurityDroneBay";

        // Drone node paths, relative to the drone root.
        internal const string DroneBody = "Body";
        internal const string DroneFanFrontLeft = "Body/Fan_FL";
        internal const string DroneFanFrontRight = "Body/Fan_FR";
        internal const string DroneFanBackLeft = "Body/Fan_BL";
        internal const string DroneFanBackRight = "Body/Fan_BR";
        internal const string DroneLensGimbal = "Body/LensGimbal";
        internal const string DroneLens = "Body/LensGimbal/Lens";
        internal const string DroneSpotlight = "Body/LensGimbal/Spotlight";
        internal const string DroneLensFlash = "Body/LensGimbal/LensFlash";
        internal const string DroneCameraAnchor = "Body/LensGimbal/CameraAnchor";
        internal const string DroneBeepAnchor = "Body/BeepAnchor";
        internal const string DroneCollider = "UCX_Body";

        // Drone animator parameters.
        internal const string DroneParamChasing = "Chasing";
        internal const string DroneParamShock = "Shock";
        internal const string DroneParamDead = "Dead";

        // Bay node names, relative to the bay root.
        internal const string BayRecess = "Recess";
        internal const string BayPlate = "Plate";
        internal const string BayLaunchAnchor = "LaunchAnchor";
        internal const string BayRadarAnchor = "RadarAnchor";
        internal const string BayCollider = "UCX_Bay";

        // Bay animator parameter.
        internal const string BayParamOpen = "Open";

        // Bay animator state (layer 0) the late-join snap jumps to.
        internal const string BayStateOpen = "Open";

        // Audio clips.
        internal const string ClipHoverLoop = "drone_hover_loop";
        internal const string ClipDeath = "drone_death";
        internal const string ClipBayOpen = "drone_bay_open";
        internal const string ClipBayClose = "drone_bay_close";
        internal const string ClipCharge = "drone_charge";
        internal const string ClipLaser = "drone_laser";
        internal const string ClipChirpSpotted = "drone_chirp_spotted";
        internal const string ClipChirpLost = "drone_chirp_lost";
        internal const string ClipChirpHit = "drone_chirp_hit";
        internal const string ClipPowerup = "drone_powerup";
        internal const string ClipBayLaunch = "drone_bay_launch";
    }
}
