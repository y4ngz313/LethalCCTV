using BepInEx.Configuration;
using CSync.Extensions;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    public partial class LethalCCTVConfig
    {
        private void BindSecurityAndTracking(ConfigFile cfg)
        {
            cfg.Bind(DiagnosticsSection, "Security Defaults Revision", 1, "Internal marker for a one-time security settings upgrade. Leave this at 1. Your own setting.");

            AllCamerasPassive = cfg.BindSyncedEntry(
                new ConfigDefinition(CctvModuleConfig.SecuritySystemsSection, "All Cameras Passive"),
                false,
                new ConfigDescription(
                    "Keeps every camera passive on every moon. The ship can still view the feeds. A failed mainframe login can still raise heat when security is active. Cancelling the login adds no heat. Host decides."));

            BreakableCameras = cfg.BindSyncedEntry(
                new ConfigDefinition(CctvModuleConfig.SecuritySystemsSection, "Breakable Cameras"),
                true,
                new ConfigDescription(
                    "When on, cameras inside the building can be damaged and broken by melee hits, the shotgun and supported Y4NGZ weapons. On by default. Host decides."));

            CameraHealth = cfg.BindSyncedEntry(
                new ConfigDefinition(CctvModuleConfig.SecuritySystemsSection, "Camera Health"),
                3f,
                new ConfigDescription(
                    "How much damage a camera takes before it breaks; a shovel swing deals 1, so at the default of 3 it takes three swings. Guns deal their own amount of damage. Host decides.",
                    new AcceptableValueRange<float>(1f, 10f)));

            AlarmLockdownGates = cfg.BindSyncedEntry(
                new ConfigDefinition(CctvModuleConfig.SecuritySystemsSection, "Close Lockdown Gates During Alarms"),
                true,
                new ConfigDescription(
                    "Closes gates over the main entrance and fire exits while a siren response lasts. The three-second burst leaves the gates alone. The mod uses Contracted's gates when installed and supplies its own otherwise. Host decides."));

            ShowMainEntranceTrackingBox = cfg.BindSyncedEntry(
                new ConfigDefinition(ShipMonitorSection, "Show Main Entrance Tracking Box"),
                true,
                new ConfigDescription(
                    "When on, camera feeds draw a tracking box around the main entrance. On by default. Host decides."));

            ShowFireExitTrackingBoxes = cfg.BindSyncedEntry(
                new ConfigDefinition(ShipMonitorSection, "Show Fire Exit Tracking Boxes"),
                true,
                new ConfigDescription(
                    "When on, camera feeds draw a tracking box around each fire exit. On by default. Host decides."));

            ShowApparatusTrackingBox = cfg.BindSyncedEntry(
                new ConfigDefinition(ShipMonitorSection, "Show Apparatus Tracking Box"),
                true,
                new ConfigDescription(
                    "When on, camera feeds draw a tracking box around the building's apparatus for as long as it exists. On by default. Host decides."));
        }
    }
}
