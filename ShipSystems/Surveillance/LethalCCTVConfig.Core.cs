using System;
using BepInEx.Configuration;
using CSync.Extensions;
using CSync.Lib;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    public partial class LethalCCTVConfig : SyncedConfig2<LethalCCTVConfig>
    {
        // === Monitor Transform ===
        // A placement fact about the HangarShip, not a player preference; a
        // constant so a stale entry in an old cfg cannot put the wall through the hull.
        public Vector3 MonitorPosition => new Vector3(11.0f, 3.0f, -13.0f);
        public Quaternion MonitorRotation => Quaternion.Euler(0.0f, 90.0f, 0.0f);

        internal const string GeneralSection = "General";
        internal const string CameraPlacementSection = "Camera Placement";
        internal const string RadarSection = "Radar";
        internal const string ShipMonitorSection = "Ship Monitor";
        internal const string DiagnosticsSection = "Diagnostics";

        // === Diagnostics ===
        public ConfigEntry<bool> ReconLoggingEnabled { get; private set; }
        public ConfigEntry<bool> PlacementDebugLoggingEnabled { get; private set; }
        public ConfigEntry<bool> PerformanceTimingLogging { get; private set; }
        public ConfigEntry<bool> CameraTraceEnabled { get; private set; }

        // === Camera Exclusion ===
        [SyncedEntryField] public SyncedEntry<bool> ExcludeEntranceTiles;
        [SyncedEntryField] public SyncedEntry<bool> ExcludeFireExitTiles;
        [SyncedEntryField] public SyncedEntry<bool> ExcludeMineshaftTunnels;
        [SyncedEntryField] public SyncedEntry<bool> ExcludeTinyTiles;
        [SyncedEntryField] public SyncedEntry<float> TinyTileMaxFloorAreaM2;
        [SyncedEntryField] public SyncedEntry<string> TileNameExclusionPatterns;

        // === Standalone (no Contracted) vanilla store price ===
        [SyncedEntryField] public SyncedEntry<int> CctvTerminalPrice;

        // === GeneralImprovements better-monitors screen placement ===
        // Per-client on purpose: GI's UseBetterMonitors/AddMoreBetterMonitors are
        // client-side, so the valid index range differs between host and client.
        public ConfigEntry<int> GeneralImprovementsFeedScreenIndex { get; private set; }
        public ConfigEntry<int> GeneralImprovementsRadarScreenIndex { get; private set; }

        // Stops the vanilla ship-monitor cameras rendering while no screen
        // of theirs is in view. Per-client: it only changes this client's rendering.
        public ConfigEntry<bool> VanillaMonitorRenderGateEnabled { get; private set; }

        // === Render Performance ===
        public ConfigEntry<int> RenderHzPerMonitor { get; private set; }
        public ConfigEntry<int> BodycamRenderHz { get; private set; }
        public ConfigEntry<int> BodycamResolutionWidth { get; private set; }
        public ConfigEntry<bool> DynamicActiveRendererEnabled { get; private set; }
        public ConfigEntry<int> InactivePaneRenderHz { get; private set; }
        // Idle rate for the single feed left on the monitor wall when
        // nobody is operating the station.
        public ConfigEntry<int> UnmannedIdleRenderHz { get; private set; }
        public ConfigEntry<int> RenderRTWidth { get; private set; }
        public ConfigEntry<float> FarClipPlane { get; private set; }
        public ConfigEntry<float> FieldOfView { get; private set; }
        public ConfigEntry<bool> CCTVShadowMapsEnabled { get; private set; }
        public ConfigEntry<bool> UseVanillaRadarFeed { get; private set; }
        // A facility can hold 40 pieces of scrap. Item blips are the one
        // marker class that can swamp the map, so they get their own switch.
        public ConfigEntry<bool> ShowRadarItemBlips { get; private set; }
        // One dial over every radar marker class. The authored per-class
        // ratios are unaffected, so raising it can never reorder the size
        // hierarchy the map is read by.
        public ConfigEntry<float> RadarBlipScale { get; private set; }

        // === Room-Aware Placement ===
        // Threshold knobs that gate which tiles get cameras are synced, same
        // pattern as the exclusion config: the host's choice propagates so
        // every client spawns cameras on the same tiles.
        [SyncedEntryField] public SyncedEntry<bool> ExcludeCorridors;
        [SyncedEntryField] public SyncedEntry<int> CorridorMaxConnectedDoorways;
        [SyncedEntryField] public SyncedEntry<float> MinHorizontalDimensionM;
        [SyncedEntryField] public SyncedEntry<float> MinFloorAreaM2;
        [SyncedEntryField] public SyncedEntry<int> JunctionMinDegree;
        [SyncedEntryField] public SyncedEntry<int> MinimumCameraCount;
        [SyncedEntryField] public SyncedEntry<int> MaximumCameraCount;
        public int NormalizedMaximumCameraCount => Mathf.Max(0, MaximumCameraCount.Value);
        public int NormalizedMinimumCameraCount =>
            Mathf.Clamp(MinimumCameraCount.Value, 0, NormalizedMaximumCameraCount);
        [SyncedEntryField] public SyncedEntry<string> CameraBudgetPriority;
        [SyncedEntryField] public SyncedEntry<string> LinearChainCoverage;
        [SyncedEntryField] public SyncedEntry<float> LeafCameraMinAreaM2;
        [SyncedEntryField] public SyncedEntry<bool> OneCameraPerTile;
        // Mount-mode threshold and wall-mount height are keyed off measured tile
        // geometry (8.0 sits between every real low-ceiling room and every
        // tall-tile shaft; 3.0 clears head height), so they are calibration
        // rather than preference, and being synced they are never a per-client
        // choice anyway.
        public float WallMountMinRoomHeightM => 8.0f;
        public float WallMountHeightM => 3.0f;

        // === Display ===
        public ConfigEntry<bool> NightVisionEnabled { get; private set; }
        public ConfigEntry<float> NightVisionGain { get; private set; }
        public ConfigEntry<bool> NightVisionAutoGain { get; private set; }
        public ConfigEntry<bool> NightVisionAutomaticLowLight { get; private set; }
        public ConfigEntry<bool> CCTVAmbientOcclusionEnabled { get; private set; }
        public ConfigEntry<bool> NightVisionFlipY { get; private set; }

        // Analog-artifact block. Every one of these maps 1:1 onto a float property
        // on the night-vision bake material and is pushed by
        // QuadMonitor.ApplyNightVisionParams behind a Material.HasProperty guard,
        // so a bundle that predates any of them just ignores that knob.
        public ConfigEntry<float> FeedColorRetention { get; private set; }
        public ConfigEntry<float> FeedScanlineStrength { get; private set; }
        public ConfigEntry<float> FeedNoiseStrength { get; private set; }
        public ConfigEntry<float> FeedVignetteStrength { get; private set; }
        public ConfigEntry<float> FeedChromaAberration { get; private set; }
        public ConfigEntry<float> FeedRollBarStrength { get; private set; }
        public ConfigEntry<float> FeedRollBarSpeed { get; private set; }
        public ConfigEntry<float> FeedCurvatureStrength { get; private set; }
        public ConfigEntry<float> FeedInterlaceStrength { get; private set; }
        public ConfigEntry<float> FeedDropoutStrength { get; private set; }

        public ConfigEntry<bool> CCTVFillLightEnabled { get; private set; }
        public ConfigEntry<bool> CCTVRenderFillLightEnabled { get; private set; }
        public ConfigEntry<float> CCTVFillLightIntensity { get; private set; }
        public ConfigEntry<float> CCTVFillLightRange { get; private set; }

        // === Physical Camera Visuals ===
        public ConfigEntry<bool> PhysicalCameraVisualsEnabled { get; private set; }
        public ConfigEntry<float> PhysicalCameraVisualScale { get; private set; }
        // The snap budget is a property of the bundled camera mesh's mount
        // geometry, not a player dial.
        public float PhysicalCameraVisualMaxSnapOffsetM => 0.9f;
        [SyncedEntryField] public SyncedEntry<bool> SecuritySweepEnabled;
        [SyncedEntryField] public SyncedEntry<float> SecuritySweepYawDegrees;
        [SyncedEntryField] public SyncedEntry<float> SecuritySweepSeconds;
        [SyncedEntryField] public SyncedEntry<float> SecurityTrackDegreesPerSecond;
        public ConfigEntry<float> SecurityDetectionIndicatorIntensity { get; private set; }
        public ConfigEntry<float> SecurityIdleConeIntensity { get; private set; }
        public ConfigEntry<float> SecurityLensDotGlow { get; private set; }

        /// <summary>
        /// Fires when display or scoped fill-light parameters change. Plugin listens
        /// and pushes shader values into the live bake material without a respawn;
        /// fill-light values are read on each CCTV camera render.
        /// </summary>
        public event Action NightVisionParamsChanged;

        // === Operator control surface ===
        // The overlay switch is a per-client presentation preference.
        public ConfigEntry<bool> ShowOperatorControlsOverlay { get; private set; }
        [SyncedEntryField] public SyncedEntry<bool> AllowRadarView;
        [SyncedEntryField] public SyncedEntry<bool> AllowCameraPings;
        [SyncedEntryField] public SyncedEntry<bool> AllowWalkieTalkie;
        [SyncedEntryField] public SyncedEntry<bool> AllowTargetScanning;

        // === Physical security and semantic tracking ===
        [SyncedEntryField] public SyncedEntry<bool> AllCamerasPassive;
        [SyncedEntryField] public SyncedEntry<bool> BreakableCameras;
        [SyncedEntryField] public SyncedEntry<float> CameraHealth;
        [SyncedEntryField] public SyncedEntry<bool> AlarmLockdownGates;
        [SyncedEntryField] public SyncedEntry<bool> ShowMainEntranceTrackingBox;
        [SyncedEntryField] public SyncedEntry<bool> ShowFireExitTrackingBoxes;
        [SyncedEntryField] public SyncedEntry<bool> ShowApparatusTrackingBox;

        // What the landing roll reads, for a joined player's MOONS page. CctvModuleConfig binds these before this
        // object is made and every reader uses its fields; CSync sends only what is a field of this class.
        [SyncedEntryField] public SyncedEntry<bool> SecurityEnabled = CctvModuleConfig.CctvSecurityEnabled;
        [SyncedEntryField] public SyncedEntry<bool> SecurityEnabledRiskD = CctvModuleConfig.CctvSecurityEnabledRiskD;
        [SyncedEntryField] public SyncedEntry<bool> SecurityEnabledRiskC = CctvModuleConfig.CctvSecurityEnabledRiskC;
        [SyncedEntryField] public SyncedEntry<bool> SecurityEnabledRiskB = CctvModuleConfig.CctvSecurityEnabledRiskB;
        [SyncedEntryField] public SyncedEntry<bool> SecurityEnabledRiskA = CctvModuleConfig.CctvSecurityEnabledRiskA;
        [SyncedEntryField] public SyncedEntry<bool> SecurityEnabledRiskS = CctvModuleConfig.CctvSecurityEnabledRiskS;
        [SyncedEntryField] public SyncedEntry<float> SecurityActiveChanceRiskD = CctvModuleConfig.CctvSecurityActiveChanceRiskD;
        [SyncedEntryField] public SyncedEntry<float> SecurityActiveChanceRiskC = CctvModuleConfig.CctvSecurityActiveChanceRiskC;
        [SyncedEntryField] public SyncedEntry<float> SecurityActiveChanceRiskB = CctvModuleConfig.CctvSecurityActiveChanceRiskB;
        [SyncedEntryField] public SyncedEntry<float> SecurityActiveChanceRiskA = CctvModuleConfig.CctvSecurityActiveChanceRiskA;
        [SyncedEntryField] public SyncedEntry<float> SecurityActiveChanceRiskS = CctvModuleConfig.CctvSecurityActiveChanceRiskS;
        [SyncedEntryField] public SyncedEntry<float> SecurityActiveChanceRiskUnknown = CctvModuleConfig.CctvSecurityActiveChanceRiskUnknown;

        // === Focus Mouselook ===
        // Per-client. Mouselook on the active pane in focus mode; tuned camera
        // calibration keeps a ±90° yaw arc and ±75° pitch arc.
        public float PitchClampDeg => 75.0f;
        public float YawClampDeg => 90.0f;
        public ConfigEntry<float> MouselookSensitivityMul { get; private set; }

        public LethalCCTVConfig(ConfigFile cfg) : base(SurveillancePluginInfo.PLUGIN_GUID)
        {
            BindDiagnostics(cfg);
            BindCameraSelection(cfg);
            BindShipTerminalStore(cfg);
            BindShipMonitorHijack(cfg);
            BindRendering(cfg);
            BindOperatorControls(cfg);
            BindRoomAwarePlacement(cfg);
            BindDisplay(cfg);
            BindPhysicalCameras(cfg);
            BindFocusMouselook(cfg);
            BindSecurityAndTracking(cfg);
            BindSecurityDrone(cfg);

            ConfigManager.Register(this);
        }
    }
}
