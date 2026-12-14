using BepInEx.Configuration;
using CSync.Extensions;
using CSync.Lib;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    public partial class LethalCCTVConfig
    {
        internal const string SecurityDroneSection = "Security Drone";

        [SyncedEntryField] public SyncedEntry<bool> SecurityDroneEnabled;
        [SyncedEntryField] public SyncedEntry<int> SecurityDroneMaxAlive;
        [SyncedEntryField] public SyncedEntry<int> SecurityDroneHealth;
        [SyncedEntryField] public SyncedEntry<int> SecurityDroneShockDamage;
        [SyncedEntryField] public SyncedEntry<float> SecurityDroneShockIntervalSeconds;
        [SyncedEntryField] public SyncedEntry<int> SecurityDroneBaysPerInterior;
        [SyncedEntryField] public SyncedEntry<float> SecurityDroneBreakOffDistanceMeters;
        [SyncedEntryField] public SyncedEntry<float> SecurityDroneSearchSeconds;
        [SyncedEntryField] public SyncedEntry<int> SecurityDroneShocksPerDispatch;

        private void BindSecurityDrone(ConfigFile cfg)
        {
            SecurityDroneEnabled = cfg.BindSyncedEntry(
                new ConfigDefinition(SecurityDroneSection, "Enabled"),
                true,
                new ConfigDescription(
                    "Allows security drones to launch from bays inside the building. With drones off, the investigate response gives a local warning instead. Host decides."));

            SecurityDroneMaxAlive = cfg.BindSyncedEntry(
                new ConfigDefinition(SecurityDroneSection, "Max Alive"),
                1,
                new ConfigDescription(
                    "The most security drones that can be active at once, including drones being launched. The default is one. Host decides.",
                    new AcceptableValueRange<int>(1, 4)));

            SecurityDroneHealth = cfg.BindSyncedEntry(
                new ConfigDefinition(SecurityDroneSection, "Health"),
                3,
                new ConfigDescription(
                    "How much damage a security drone takes before it breaks; a shovel hit deals 1 and a shotgun hit always destroys the drone. Host decides.",
                    new AcceptableValueRange<int>(1, 10)));

            SecurityDroneShockDamage = cfg.BindSyncedEntry(
                new ConfigDefinition(SecurityDroneSection, "Shock Damage"),
                10,
                new ConfigDescription(
                    "How much damage a security drone deals to a player with each electric shock. Host decides.",
                    new AcceptableValueRange<int>(1, 100)));

            SecurityDroneShockIntervalSeconds = cfg.BindSyncedEntry(
                new ConfigDefinition(SecurityDroneSection, "Shock Interval Seconds"),
                3f,
                new ConfigDescription(
                    "How many seconds a security drone waits between electric shocks. Host decides.",
                    new AcceptableValueRange<float>(0.5f, 10f)));

            SecurityDroneBaysPerInterior = cfg.BindSyncedEntry(
                new ConfigDefinition(SecurityDroneSection, "Bays Per Interior"),
                1,
                new ConfigDescription(
                    "Places up to this many security drone bays inside the building, with fewer when the interior has no room. Host decides.",
                    new AcceptableValueRange<int>(1, 2)));

            SecurityDroneBreakOffDistanceMeters = cfg.BindSyncedEntry(
                new ConfigDefinition(SecurityDroneSection, "Break Off Distance Meters"),
                15f,
                new ConfigDescription(
                    "A security drone loses a player who is not marked once they are farther away than this. It then flies to where it last saw them, looks around and flies home. Host decides.",
                    new AcceptableValueRange<float>(8f, 30f)));

            SecurityDroneSearchSeconds = cfg.BindSyncedEntry(
                new ConfigDefinition(SecurityDroneSection, "Search Seconds"),
                5f,
                new ConfigDescription(
                    "How many seconds a security drone looks around where it lost its target before it flies home. Host decides.",
                    new AcceptableValueRange<float>(1f, 30f)));

            SecurityDroneShocksPerDispatch = cfg.BindSyncedEntry(
                new ConfigDefinition(SecurityDroneSection, "Shocks Per Dispatch"),
                3,
                new ConfigDescription(
                    "A security drone flies home after this many shocks, or 45 seconds after it first reaches its target, whichever comes first. A new camera trip can send it again. Host decides.",
                    new AcceptableValueRange<int>(1, 10)));
        }
    }
}
