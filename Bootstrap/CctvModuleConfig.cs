using BepInEx.Configuration;
using BepInEx.Logging;
using CSync.Extensions;
using CSync.Lib;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCompany.ShipSystems.Surveillance;

namespace Y4NGZCompany.Bootstrap
{
    /// <summary>
    /// Settings the CCTV systems bind. <see cref="CctvConfigSurfaceMigration"/> moves the
    /// older headings and keys in this plugin's file onto the current player-facing config
    /// surface before entries bind.
    ///
    /// <see cref="Log"/> is LethalCCTV's own log source; moved log lines keep their exact
    /// prefix and wording.
    /// </summary>
    internal static class CctvModuleConfig
    {
        internal const string SecuritySystemsSection = "Security Systems";
        internal const string MainframeSection = "Mainframe";
        internal const string CompanyStashesSection = "Company Stashes";

        internal static ManualLogSource Log;

        internal static ConfigEntry<bool> MainframeEnabled;
        internal static ConfigEntry<bool> CompanyStashesEnabled;
        internal static ConfigEntry<int> StashLootRolls;
        internal static ConfigEntry<string> StashLootPool;
        internal static ConfigEntry<int> StashMinimumRiskD;
        internal static ConfigEntry<int> StashMaximumRiskD;
        internal static ConfigEntry<int> StashMinimumRiskC;
        internal static ConfigEntry<int> StashMaximumRiskC;
        internal static ConfigEntry<int> StashMinimumRiskB;
        internal static ConfigEntry<int> StashMaximumRiskB;
        internal static ConfigEntry<int> StashMinimumRiskA;
        internal static ConfigEntry<int> StashMaximumRiskA;
        internal static ConfigEntry<int> StashMinimumRiskS;
        internal static ConfigEntry<int> StashMaximumRiskS;
        internal static ConfigEntry<int> StashMinimumUnknownRisk;
        internal static ConfigEntry<int> StashMaximumUnknownRisk;

        // The switches and chances the landing roll reads. The host decides them, and the terminal's MOONS page
        // shows them to everybody, so CSync sends them: each one also needs its field in LethalCCTVConfig.
        internal static SyncedEntry<bool> CctvSecurityEnabled;
        internal static SyncedEntry<bool> CctvSecurityEnabledRiskD;
        internal static SyncedEntry<bool> CctvSecurityEnabledRiskC;
        internal static SyncedEntry<bool> CctvSecurityEnabledRiskB;
        internal static SyncedEntry<bool> CctvSecurityEnabledRiskA;
        internal static SyncedEntry<bool> CctvSecurityEnabledRiskS;
        internal static ConfigEntry<float> CctvSecurityActiveCameraRatio;
        internal static ConfigEntry<float> CctvSecurityActiveCameraRatioRiskD;
        internal static ConfigEntry<float> CctvSecurityActiveCameraRatioRiskC;
        internal static ConfigEntry<float> CctvSecurityActiveCameraRatioRiskB;
        internal static ConfigEntry<float> CctvSecurityActiveCameraRatioRiskA;
        internal static ConfigEntry<float> CctvSecurityActiveCameraRatioRiskS;
        internal static ConfigEntry<int> CctvSecurityActiveCameraMin;
        internal static ConfigEntry<int> CctvSecurityActiveCameraMax;
        internal static ConfigEntry<float> CctvSecurityRotationSeconds;
        internal static ConfigEntry<float> CctvSecurityDetectionSeconds;
        internal static ConfigEntry<float> CctvSecurityDetectionSecondsRiskD;
        internal static ConfigEntry<float> CctvSecurityDetectionSecondsRiskC;
        internal static ConfigEntry<float> CctvSecurityDetectionSecondsRiskB;
        internal static ConfigEntry<float> CctvSecurityDetectionSecondsRiskA;
        internal static ConfigEntry<float> CctvSecurityDetectionSecondsRiskS;
        internal static ConfigEntry<bool> CctvSecuritySpottingAlertEnabled;
        internal static ConfigEntry<float> CctvSecuritySpottingAlertIntensity;
        internal static ConfigEntry<float> CctvSecurityAlarmDurationSeconds;
        internal static ConfigEntry<float> CctvSecurityAlarmBlackoutSeconds;
        internal static ConfigEntry<bool> CctvSecurityWallAlarmFixturesEnabled;
        internal static ConfigEntry<float> CctvSecurityAlarmLightIntensity;
        internal static ConfigEntry<float> CctvSecurityAlarmAudioVolume;
        internal static ConfigEntry<float> CctvSecurityAlarmCooldownSeconds;
        internal static ConfigEntry<bool> CctvSecurityAlarmAwarenessPingEnabled;
        internal static ConfigEntry<float> CctvSecurityAlarmAwarenessPingRange;
        internal static ConfigEntry<float> CctvSecurityAlarmAwarenessPingLoudness;
        internal static ConfigEntry<bool> CctvSecurityAlarmAwarenessSecondPingEnabled;
        internal static ConfigEntry<float> CctvSecurityAlarmAwarenessSecondPingDelaySeconds;
        internal static SyncedEntry<float> CctvSecurityActiveChanceRiskD;
        internal static SyncedEntry<float> CctvSecurityActiveChanceRiskC;
        internal static SyncedEntry<float> CctvSecurityActiveChanceRiskB;
        internal static SyncedEntry<float> CctvSecurityActiveChanceRiskA;
        internal static SyncedEntry<float> CctvSecurityActiveChanceRiskS;
        internal static SyncedEntry<float> CctvSecurityActiveChanceRiskUnknown;
        internal static ConfigEntry<string> CctvSecurityTripResponsesRiskD;
        internal static ConfigEntry<string> CctvSecurityTripResponsesRiskC;
        internal static ConfigEntry<string> CctvSecurityTripResponsesRiskB;
        internal static ConfigEntry<string> CctvSecurityTripResponsesRiskA;
        internal static ConfigEntry<string> CctvSecurityTripResponsesRiskS;
        internal static ConfigEntry<string> CctvSecurityTripResponsesRiskUnknown;
        internal static ConfigEntry<float> CctvSecurityHeatGraceSeconds;
        internal static ConfigEntry<float> CctvSecurityCameraTripCooldownSeconds;
        internal static ConfigEntry<float> CctvSecurityHeatDecayDelaySeconds;
        internal static ConfigEntry<float> CctvSecurityHeatDecayPerSecond;
        internal static ConfigEntry<float> CctvSecurityMarkDurationSeconds;
        internal static ConfigEntry<bool> CctvSecurityShutdownClosesSecurityDoors;

        internal static ConfigEntry<float> MainframeAudioVolume;
        internal static ConfigEntry<float> IntercomVolume;
        internal static ConfigEntry<float> MainframeSpawnSuppressMinutes;
        internal static ConfigEntry<float> MainframeScrapScanCooldownSeconds;
        internal static ConfigEntry<MainframeActionDifficulty> MainframeActionDifficultyLogin;
        internal static ConfigEntry<MainframeActionDifficulty> MainframeActionDifficultyOpenStashes;
        internal static ConfigEntry<MainframeActionDifficulty> MainframeActionDifficultySecurityOff;
        internal static ConfigEntry<MainframeActionDifficulty> MainframeActionDifficultyScrapScan;
        internal static ConfigEntry<MainframeActionDifficulty> MainframeActionDifficultyEntranceBeacon;
        internal static ConfigEntry<MainframeActionDifficulty> MainframeActionDifficultySpawnSuppress;

        private static bool _bound;

        internal static void Bind(ConfigFile config, ManualLogSource logger)
        {
            Log = logger;
            if (_bound || config == null)
                return;
            _bound = true;

            MainframeEnabled = config.Bind(
                MainframeSection,
                "Enabled",
                true,
                "Places a mainframe players can hack to disable security, even on landings with no active cameras. A failed login locks the terminal and can raise heat if security is active. Cancelling adds no heat. Host decides.");

            CompanyStashesEnabled = config.Bind(
                CompanyStashesSection,
                "Enabled",
                true,
                "Places code-locked Storage Lockers full of loot in the facility. On by default. Host decides.");

            StashLootRolls = config.Bind(
                CompanyStashesSection,
                "Loot Rolls",
                2,
                "Base item draws each Storage Locker rolls when unlocked, scaled up automatically on higher-risk moons (at the default of 2: 2 items on Risk D/C, 2-3 on Risk B, 3 on Risk A, and 3-4 on Risk S/S+). Setting this to 0 disables locker loot. Host decides.");

            StashLootPool = config.Bind(
                CompanyStashesSection,
                "Loot Pool",
                StashLootPools.Default,
                "Items a Storage Locker can draw for Loot Rolls, as entries split by semicolons, each written Name|weight|count: the item's in-game name, how likely it is next to the other entries (bigger is more likely), and how many copies one draw gives. Weight and count must be whole numbers above 0; an entry that breaks that is ignored. A name that is not in the game is skipped and the other weights carry on, so items from other mods are safe to list. While left at the shipped default, each moon risk tier automatically selects its curated risk-scaled loot table (curated vanilla valuables, Y4NGZUpgrades tokens, Better Armory weapons and ammo, and utility gear, with Gold bars restricted to a rare jackpot on Risk A and S moons); editing this value applies your custom pool instead. Host decides.");

            StashMinimumRiskD = BindStashCount(config, "Minimum Stashes - Risk D", 1, true, "moons rated D", "Maximum Stashes - Risk D");
            StashMaximumRiskD = BindStashCount(config, "Maximum Stashes - Risk D", 4, false, "moons rated D", "Minimum Stashes - Risk D");
            StashMinimumRiskC = BindStashCount(config, "Minimum Stashes - Risk C", 1, true, "moons rated C", "Maximum Stashes - Risk C");
            StashMaximumRiskC = BindStashCount(config, "Maximum Stashes - Risk C", 4, false, "moons rated C", "Minimum Stashes - Risk C");
            StashMinimumRiskB = BindStashCount(config, "Minimum Stashes - Risk B", 1, true, "moons rated B", "Maximum Stashes - Risk B");
            StashMaximumRiskB = BindStashCount(config, "Maximum Stashes - Risk B", 4, false, "moons rated B", "Minimum Stashes - Risk B");
            StashMinimumRiskA = BindStashCount(config, "Minimum Stashes - Risk A", 1, true, "moons rated A", "Maximum Stashes - Risk A");
            StashMaximumRiskA = BindStashCount(config, "Maximum Stashes - Risk A", 4, false, "moons rated A", "Minimum Stashes - Risk A");
            StashMinimumRiskS = BindStashCount(config, "Minimum Stashes - Risk S", 1, true, "moons rated S", "Maximum Stashes - Risk S");
            StashMaximumRiskS = BindStashCount(config, "Maximum Stashes - Risk S", 4, false, "moons rated S", "Minimum Stashes - Risk S");
            StashMinimumUnknownRisk = BindStashCount(config, "Minimum Stashes - Unknown Risk", 1, true, "moons whose risk level is not recognised", "Maximum Stashes - Unknown Risk");
            StashMaximumUnknownRisk = BindStashCount(config, "Maximum Stashes - Unknown Risk", 4, false, "moons whose risk level is not recognised", "Minimum Stashes - Unknown Risk");

            CctvSecurityEnabled = config.BindSyncedEntry(
                SecuritySystemsSection,
                "Security Enabled",
                true,
                "Master switch for camera security: watching cameras, alarms and lockdown gates. On by default; each moon also needs its matching Security Enabled - Risk D, C, B, A or S switch on, except moons whose risk level is not recognised, where only this switch counts. Host decides.");

            // Per-risk-level security block. The master Security Enabled above still gates
            // everything; these decide whether a landed moon's tier runs hostile security
            // at all. Every tier defaults on.
            CctvSecurityEnabledRiskD = config.BindSyncedEntry(
                SecuritySystemsSection,
                "Security Enabled - Risk D",
                true,
                "Turns camera security (watching cameras, alarms and lockdowns) on for moons rated D. On by default; it only matters while Security Enabled is on. Host decides.");

            CctvSecurityEnabledRiskC = config.BindSyncedEntry(
                SecuritySystemsSection,
                "Security Enabled - Risk C",
                true,
                "Turns camera security (watching cameras, alarms and lockdowns) on for moons rated C. On by default; it only matters while Security Enabled is on. Host decides.");

            CctvSecurityEnabledRiskB = config.BindSyncedEntry(
                SecuritySystemsSection,
                "Security Enabled - Risk B",
                true,
                "Turns camera security (watching cameras, alarms and lockdowns) on for moons rated B. On by default; it only matters while Security Enabled is on. Host decides.");

            CctvSecurityEnabledRiskA = config.BindSyncedEntry(
                SecuritySystemsSection,
                "Security Enabled - Risk A",
                true,
                "Turns camera security (watching cameras, alarms and lockdowns) on for moons rated A. On by default; it only matters while Security Enabled is on. Host decides.");

            CctvSecurityEnabledRiskS = config.BindSyncedEntry(
                SecuritySystemsSection,
                "Security Enabled - Risk S",
                true,
                "Turns camera security (watching cameras, alarms and lockdowns) on for moons rated S. On by default; it only matters while Security Enabled is on. Host decides.");

            // The per-landing security lottery and the trip ladder, per risk tier.
            CctvSecurityActiveChanceRiskD = BindSecurityActiveChance(config, "Security Active Chance - Risk D", 25f, "moons rated D", "Security Enabled - Risk D");
            CctvSecurityActiveChanceRiskC = BindSecurityActiveChance(config, "Security Active Chance - Risk C", 40f, "moons rated C", "Security Enabled - Risk C");
            CctvSecurityActiveChanceRiskB = BindSecurityActiveChance(config, "Security Active Chance - Risk B", 55f, "moons rated B", "Security Enabled - Risk B");
            CctvSecurityActiveChanceRiskA = BindSecurityActiveChance(config, "Security Active Chance - Risk A", 70f, "moons rated A", "Security Enabled - Risk A");
            CctvSecurityActiveChanceRiskS = BindSecurityActiveChance(config, "Security Active Chance - Risk S", 85f, "moons rated S", "Security Enabled - Risk S");
            CctvSecurityActiveChanceRiskUnknown = BindSecurityActiveChance(config, "Security Active Chance - Unknown Risk", 50f, "moons whose risk level is not recognised", null);
            CctvSecurityTripResponsesRiskD = BindTripResponses(config, "Trip Responses - Risk D", "moons rated D");
            CctvSecurityTripResponsesRiskC = BindTripResponses(config, "Trip Responses - Risk C", "moons rated C");
            CctvSecurityTripResponsesRiskB = BindTripResponses(config, "Trip Responses - Risk B", "moons rated B");
            CctvSecurityTripResponsesRiskA = BindTripResponses(config, "Trip Responses - Risk A", "moons rated A");
            CctvSecurityTripResponsesRiskS = BindTripResponses(config, "Trip Responses - Risk S", "moons rated S");
            CctvSecurityTripResponsesRiskUnknown = BindTripResponses(config, "Trip Responses - Unknown Risk", "moons whose risk level is not recognised");

            CctvSecurityActiveCameraRatio = config.Bind(
                SecuritySystemsSection,
                "Active Camera Share - Unknown Risk",
                0.20f,
                new ConfigDescription(
                    "Share of the working security cameras that actively watch for players on moons whose risk level is not recognised, rounded up and kept between Minimum Active Cameras and Maximum Active Cameras - Unknown Risk. At the default of 0.20 about one camera in five is watching. Host decides.",
                    new AcceptableValueRange<float>(0.05f, 1f)));

            CctvSecurityActiveCameraRatioRiskD = config.Bind(
                SecuritySystemsSection,
                "Active Camera Share - Risk D",
                0.10f,
                new ConfigDescription(
                    "Share of the working security cameras that actively watch for players on moons rated D, rounded up and never below Minimum Active Cameras. At the default of 0.10 about one camera in ten is watching; 0 means no camera watches on these moons. Host decides.",
                    new AcceptableValueRange<float>(0f, 1f)));

            CctvSecurityActiveCameraRatioRiskC = config.Bind(
                SecuritySystemsSection,
                "Active Camera Share - Risk C",
                0.15f,
                new ConfigDescription(
                    "Share of the working security cameras that actively watch for players on moons rated C, rounded up and never below Minimum Active Cameras. At the default of 0.15 about three cameras in twenty are watching; 0 means no camera watches on these moons. Host decides.",
                    new AcceptableValueRange<float>(0f, 1f)));

            CctvSecurityActiveCameraRatioRiskB = config.Bind(
                SecuritySystemsSection,
                "Active Camera Share - Risk B",
                0.25f,
                new ConfigDescription(
                    "Share of the working security cameras that actively watch for players on moons rated B, rounded up and never below Minimum Active Cameras. At the default of 0.25 about one camera in four is watching; 0 means no camera watches on these moons. Host decides.",
                    new AcceptableValueRange<float>(0f, 1f)));

            CctvSecurityActiveCameraRatioRiskA = config.Bind(
                SecuritySystemsSection,
                "Active Camera Share - Risk A",
                0.25f,
                new ConfigDescription(
                    "Share of the working security cameras that actively watch for players on moons rated A, rounded up and never below Minimum Active Cameras. At the default of 0.25 about one camera in four is watching; 0 means no camera watches on these moons. Host decides.",
                    new AcceptableValueRange<float>(0f, 1f)));

            CctvSecurityActiveCameraRatioRiskS = config.Bind(
                SecuritySystemsSection,
                "Active Camera Share - Risk S",
                0.35f,
                new ConfigDescription(
                    "Share of the working security cameras that actively watch for players on moons rated S, rounded up and never below Minimum Active Cameras. At the default of 0.35 about one camera in three is watching; 0 means no camera watches on these moons. Host decides.",
                    new AcceptableValueRange<float>(0f, 1f)));

            CctvSecurityActiveCameraMin = config.Bind(
                SecuritySystemsSection,
                "Minimum Active Cameras",
                1,
                new ConfigDescription(
                    "The fewest cameras that actively watch for players at once, on every moon, as long as there are that many working cameras. At the default of 1 at least one camera is always watching, unless that moon's Active Camera Share is 0. Host decides.",
                    new AcceptableValueRange<int>(0, 12)));

            CctvSecurityActiveCameraMax = config.Bind(
                SecuritySystemsSection,
                "Maximum Active Cameras - Unknown Risk",
                4,
                new ConfigDescription(
                    "The most cameras that actively watch for players at once on moons whose risk level is not recognised; on rated moons the Active Camera Share alone sets the number. At the default of 4 no more than four cameras watch at once there. Host decides.",
                    new AcceptableValueRange<int>(1, 24)));

            CctvSecurityRotationSeconds = config.Bind(
                SecuritySystemsSection,
                "Active Camera Rotation Seconds",
                90f,
                new ConfigDescription(
                    "How often, in seconds, a new set of cameras takes over watching for players. At the default of 90 the watching cameras change every minute and a half. Host decides.",
                    new AcceptableValueRange<float>(5f, 300f)));

            CctvSecurityDetectionSeconds = config.Bind(
                SecuritySystemsSection,
                "Detection Seconds - Unknown Risk",
                2.0f,
                new ConfigDescription(
                    "How long a watching camera must scan a player after the 0.5-second wake chirp before it trips security, on moons whose risk level is not recognised; the mod adds a quarter on top, so the default of 2 takes 2.5 seconds of scan (3 seconds from first sight). The five Detection Seconds - Risk settings start at this value when the file is first created. Host decides.",
                    new AcceptableValueRange<float>(0.25f, 5f)));

            // Each tier's default is the Detection Seconds - Unknown Risk key *as it
            // currently stands in this profile*, not a hard-coded constant - that key is bound above,
            // so a player who already dialled it in has that value adopted by all five
            // tiers on the first run that writes them, and an untouched config keeps the
            // shipped behaviour. Either way the only change to time-to-trip is the global
            // +25% slowdown CctvSecurityConfig applies afterwards.
            float detectionSecondsDefault = CctvSecurityDetectionSeconds.Value;
            CctvSecurityDetectionSecondsRiskD = config.Bind(
                SecuritySystemsSection,
                "Detection Seconds - Risk D",
                detectionSecondsDefault,
                new ConfigDescription(
                    "How long a watching camera must scan a player after the 0.5-second wake chirp before it trips security on moons rated D; the mod adds a quarter on top. It starts at the same value as Detection Seconds - Unknown Risk, 2 seconds on a new file. Host decides.",
                    new AcceptableValueRange<float>(0.25f, 15f)));

            CctvSecurityDetectionSecondsRiskC = config.Bind(
                SecuritySystemsSection,
                "Detection Seconds - Risk C",
                detectionSecondsDefault,
                new ConfigDescription(
                    "How long a watching camera must scan a player after the 0.5-second wake chirp before it trips security on moons rated C; the mod adds a quarter on top. It starts at the same value as Detection Seconds - Unknown Risk, 2 seconds on a new file. Host decides.",
                    new AcceptableValueRange<float>(0.25f, 15f)));

            CctvSecurityDetectionSecondsRiskB = config.Bind(
                SecuritySystemsSection,
                "Detection Seconds - Risk B",
                detectionSecondsDefault,
                new ConfigDescription(
                    "How long a watching camera must scan a player after the 0.5-second wake chirp before it trips security on moons rated B; the mod adds a quarter on top. It starts at the same value as Detection Seconds - Unknown Risk, 2 seconds on a new file. Host decides.",
                    new AcceptableValueRange<float>(0.25f, 15f)));

            CctvSecurityDetectionSecondsRiskA = config.Bind(
                SecuritySystemsSection,
                "Detection Seconds - Risk A",
                detectionSecondsDefault,
                new ConfigDescription(
                    "How long a watching camera must scan a player after the 0.5-second wake chirp before it trips security on moons rated A; the mod adds a quarter on top. It starts at the same value as Detection Seconds - Unknown Risk, 2 seconds on a new file. Host decides.",
                    new AcceptableValueRange<float>(0.25f, 15f)));

            CctvSecurityDetectionSecondsRiskS = config.Bind(
                SecuritySystemsSection,
                "Detection Seconds - Risk S",
                detectionSecondsDefault,
                new ConfigDescription(
                    "How long a watching camera must scan a player after the 0.5-second wake chirp before it trips security on moons rated S; the mod adds a quarter on top. It starts at the same value as Detection Seconds - Unknown Risk, 2 seconds on a new file. Host decides.",
                    new AcceptableValueRange<float>(0.25f, 15f)));

            CctvSecuritySpottingAlertEnabled = config.Bind(
                SecuritySystemsSection,
                "Spotting Alert Enabled",
                true,
                "Shows an arc at the edge of your screen pointing toward each security camera that is currently spotting you. On by default. Your own setting.");

            CctvSecuritySpottingAlertIntensity = config.Bind(
                SecuritySystemsSection,
                "Spotting Alert Intensity",
                1f,
                new ConfigDescription(
                    "How strongly the spotting alert arcs show, where 0 hides them and 2 is twice as strong. At the default of 1 they show at normal strength; it only matters while Spotting Alert Enabled is on. Your own setting.",
                    new AcceptableValueRange<float>(0f, 2f)));

            CctvSecurityAlarmDurationSeconds = config.Bind(
                SecuritySystemsSection,
                "Alarm Duration Seconds",
                10f,
                new ConfigDescription(
                    "Seconds for a siren response. Another siren response restarts this timer. The default burst response always lasts three seconds and cannot be extended. Host decides.",
                    new AcceptableValueRange<float>(3f, 120f)));

            CctvSecurityHeatGraceSeconds = config.Bind(
                SecuritySystemsSection,
                "Heat Grace Seconds",
                10f,
                new ConfigDescription(
                    "Seconds after a counted trip during which cameras cannot trip security again. Host decides.",
                    new AcceptableValueRange<float>(0f, 60f)));

            CctvSecurityCameraTripCooldownSeconds = config.Bind(
                SecuritySystemsSection,
                "Camera Trip Cooldown Seconds",
                30f,
                new ConfigDescription(
                    "Seconds a camera rests after catching a player. It must also lose sight of that player before it can catch them again. Other cameras only wait for Heat Grace Seconds. Host decides.",
                    new AcceptableValueRange<float>(0f, 300f)));

            CctvSecurityHeatDecayDelaySeconds = config.Bind(
                SecuritySystemsSection,
                "Heat Decay Delay Seconds",
                30f,
                new ConfigDescription(
                    "Seconds without a trip before security heat starts to fall. Host decides.",
                    new AcceptableValueRange<float>(0f, 600f)));

            CctvSecurityHeatDecayPerSecond = config.Bind(
                SecuritySystemsSection,
                "Heat Decay Per Second",
                0.5f,
                new ConfigDescription(
                    "How much security heat falls each second once it is falling, where every 25 heat is one tier and 100 is the most. Host decides.",
                    new AcceptableValueRange<float>(0f, 25f)));

            CctvSecurityMarkDurationSeconds = config.Bind(
                SecuritySystemsSection,
                "Mark Duration Seconds",
                30f,
                new ConfigDescription(
                    "How many seconds a player stays marked after a mark response, with each new mark restarting the time. Host decides.",
                    new AcceptableValueRange<float>(5f, 120f)));

            CctvSecurityShutdownClosesSecurityDoors = config.Bind(
                SecuritySystemsSection,
                "Shutdown Closes Security Doors",
                true,
                "Closes and locks every security door in the facility while a security shutdown lasts. Host decides.");

            CctvSecurityAlarmBlackoutSeconds = config.Bind(
                SecuritySystemsSection,
                "Alarm Blackout Seconds",
                5f,
                new ConfigDescription(
                    "Minimum seconds the lights stay out during a siren response. The default burst response leaves power alone. Your own setting.",
                    new AcceptableValueRange<float>(0f, 8f)));

            MainframeAudioVolume = config.Bind(
                MainframeSection,
                "Mainframe Audio Volume",
                MainframeAudioPolicy.DefaultVolumeSetting,
                new ConfigDescription(
                    "How loud the facility mainframe's terminal sounds and fan hum are, from 0 (silent) to 2 (twice as loud). The default is 1. Your own setting.",
                    new AcceptableValueRange<float>(
                        MainframeAudioPolicy.MinVolumeSetting,
                        MainframeAudioPolicy.MaxVolumeSetting)));

            IntercomVolume = config.Bind(
                MainframeSection,
                "Intercom Volume",
                CctvCameraSpeakerPolicy.DefaultVolume,
                new ConfigDescription(
                    "How loud another player's mainframe intercom plays from the facility camera speakers, from 0 (silent) to 2 (twice as loud). The default is 1. Your own setting.",
                    new AcceptableValueRange<float>(
                        CctvCameraSpeakerPolicy.MinVolume,
                        CctvCameraSpeakerPolicy.MaxVolume)));

            MainframeSpawnSuppressMinutes = config.Bind(
                MainframeSection,
                "Spawn Suppress Minutes",
                4f,
                new ConfigDescription(
                    "How many minutes of game time on the host the mainframe's spawn suppress action keeps monsters from coming out of the vents; it follows the game's time scale. Host decides.",
                    new AcceptableValueRange<float>(0.5f, 15f)));

            MainframeScrapScanCooldownSeconds = config.Bind(
                MainframeSection,
                "Scrap Scan Cooldown Seconds",
                60f,
                new ConfigDescription(
                    "Seconds before the mainframe's scrap scan can run again. Host decides.",
                    new AcceptableValueRange<float>(0f, 600f)));

            MainframeActionDifficultyLogin = BindActionDifficulty(config, "Action Difficulty - Login", MainframeActionDifficulty.Easy, "logging in");
            MainframeActionDifficultyOpenStashes = BindActionDifficulty(config, "Action Difficulty - Open Stashes", MainframeActionDifficulty.Medium, "opening the Storage Lockers");
            MainframeActionDifficultySecurityOff = BindActionDifficulty(config, "Action Difficulty - Security Off", MainframeActionDifficulty.Hard, "turning security off");
            MainframeActionDifficultyScrapScan = BindActionDifficulty(config, "Action Difficulty - Scrap Scan", MainframeActionDifficulty.Hard, "the scrap scan");
            MainframeActionDifficultyEntranceBeacon = BindActionDifficulty(config, "Action Difficulty - Entrance Beacon", MainframeActionDifficulty.Medium, "the entrance beacon");
            MainframeActionDifficultySpawnSuppress = BindActionDifficulty(config, "Action Difficulty - Spawn Suppress", MainframeActionDifficulty.Hard, "spawn suppress");

            CctvSecurityWallAlarmFixturesEnabled = config.Bind(
                SecuritySystemsSection,
                "Spawn Wall Alarm Fixtures",
                true,
                "Places red wall alarm lights and sirens near the security cameras, and only cameras with a wall alarm in their room can watch for players. On by default; when off no wall alarms appear, but every camera can still spot players and trip security. Host decides.");

            CctvSecurityAlarmLightIntensity = config.Bind(
                SecuritySystemsSection,
                "Wall Alarm Light Intensity",
                8f,
                new ConfigDescription(
                    "How bright the red light of the wall alarms is; 0 turns the light off. The default is 8. Your own setting.",
                    new AcceptableValueRange<float>(0f, 40f)));

            CctvSecurityAlarmAudioVolume = config.Bind(
                SecuritySystemsSection,
                "Wall Alarm Volume",
                0.85f,
                new ConfigDescription(
                    "Volume of the nearest audible wall siren, from 0 (silent) to 1 (full volume). The default is 0.85. Your own setting.",
                    new AcceptableValueRange<float>(0f, 1f)));

            CctvSecurityAlarmCooldownSeconds = config.Bind(
                SecuritySystemsSection,
                "Alarm Cooldown Seconds",
                60f,
                new ConfigDescription(
                    "Seconds after a siren or burst ends before another can sound. A new burst also requires heat to have fallen below 75. Other responses continue during the cooldown. Host decides.",
                    new AcceptableValueRange<float>(0f, 600f)));

            CctvSecurityAlarmAwarenessPingEnabled = config.Bind(
                SecuritySystemsSection,
                "Alarm Noise Enabled",
                true,
                "Adds a noise monsters can investigate where a siren response starts. Alarm Noise settings only affect siren responses. The alert response makes its own local noise and burst adds none. Host decides.");

            CctvSecurityAlarmAwarenessPingRange = config.Bind(
                SecuritySystemsSection,
                "Alarm Noise Range",
                45f,
                new ConfigDescription(
                    "How far the alarm noise reaches, in metres; monsters further away never hear it. At the default of 45 it carries further than the ship's alarm cord (30) but not as far as the item dropship (60). Host decides.",
                    new AcceptableValueRange<float>(5f, 150f)));

            CctvSecurityAlarmAwarenessPingLoudness = config.Bind(
                SecuritySystemsSection,
                "Alarm Noise Loudness",
                0.9f,
                new ConfigDescription(
                    "How loud the alarm noise is, from 0 (no noise) to 1; some monsters ignore quiet sounds even when they are in range. At the default of 0.9 it is as loud as a boombox. Host decides.",
                    new AcceptableValueRange<float>(0f, 1f)));

            CctvSecurityAlarmAwarenessSecondPingEnabled = config.Bind(
                SecuritySystemsSection,
                "Alarm Second Noise Enabled",
                false,
                "Makes a second, smaller alarm noise a few seconds after the first, to nudge monsters that are already on their way. Off by default, so a siren makes just one noise. Host decides.");

            CctvSecurityAlarmAwarenessSecondPingDelaySeconds = config.Bind(
                SecuritySystemsSection,
                "Alarm Second Noise Delay Seconds",
                4f,
                new ConfigDescription(
                    "Seconds between the first alarm noise and the second one. At the default of 4 the second noise comes 4 seconds after the first; it only matters while Alarm Second Noise Enabled is on. Host decides.",
                    new AcceptableValueRange<float>(1f, 20f)));
        }

        private static ConfigEntry<int> BindStashCount(
            ConfigFile config, string key, int defaultValue, bool isMinimum, string moons, string pairedKey)
        {
            string description = isMinimum
                ? $"The fewest Storage Lockers placed on {moons}; at the default of {defaultValue} each round on those moons has at least {defaultValue} {(defaultValue == 1 ? "locker" : "lockers")}. If it is above {pairedKey}, that maximum is raised to match, and setting both to 0 means no lockers on these moons. Host decides."
                : $"The most Storage Lockers placed on {moons}; at the default of {defaultValue} each round on those moons has at most {defaultValue} lockers. It is never lower than {pairedKey}, and setting both to 0 means no lockers on these moons. Host decides.";
            return config.Bind(
                CompanyStashesSection,
                key,
                defaultValue,
                new ConfigDescription(
                    description,
                    new AcceptableValueRange<int>(0, 12)));
        }

        private static SyncedEntry<float> BindSecurityActiveChance(
            ConfigFile config, string key, float defaultValue, string moons, string tierSwitch)
        {
            string switches = tierSwitch == null ? "Security Enabled is" : $"Security Enabled and {tierSwitch} are";
            return config.BindSyncedEntry(
                SecuritySystemsSection,
                key,
                defaultValue,
                new ConfigDescription(
                    $"Chance in percent that camera security is armed on {moons}, rolled once per landing while {switches} on. Host decides.",
                    new AcceptableValueRange<float>(0f, 100f)));
        }

        private static ConfigEntry<string> BindTripResponses(ConfigFile config, string key, string moons)
        {
            return config.Bind(
                SecuritySystemsSection,
                key,
                Y4NGZCompany.Facility.Security.CctvSecurityConfig.DefaultTripResponses,
                $"Responses on {moons} at 25, 50, 75 and 100 heat. Separate steps with commas and combine responses with +. By default warning gives a cue, investigate sends a drone to the incident or gives a local warning, alert makes a noise nearby monsters can investigate, and burst sounds a three-second alarm without a blackout or lockdown. You can also choose drone, mark, siren, shutdown or meltdown. If FacilityMeltdown cannot start a meltdown, shutdown takes its place. Host decides.");
        }

        private static ConfigEntry<MainframeActionDifficulty> BindActionDifficulty(
            ConfigFile config, string key, MainframeActionDifficulty defaultValue, string action)
        {
            return config.Bind(
                MainframeSection,
                key,
                defaultValue,
                $"How hard the mainframe password game is for {action}: Easy, Medium or Hard. Host decides.");
        }
    }
}
