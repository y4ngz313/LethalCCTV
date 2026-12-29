using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Core.Compat;
using Y4NGZCore.Modules.Security;
namespace Y4NGZCompany.Facility.Security
{
    public readonly struct CctvSecurityConfig
    {
        /// <summary>
        /// Global time-to-detection slowdown (#466). Deliberately a constant rather than a
        /// change to the config defaults: the dialled-in per-tier Detection Seconds keeps
        /// meaning what it always meant, and this rebalance rides on top of it.
        ///
        /// It is applied once, here, while the struct is built - so it lands after every
        /// config value (flat or per-tier) and, because the Chameleon upgrade instead
        /// stretches the *accumulator* in RunDetectionSweep, after that multiplier too.
        /// Effective time-to-trip is DetectionSeconds x 1.25 x chameleon. Baking it into
        /// the resolved window rather than into the sweep also keeps the lens ramp and the
        /// spotting arc honest, and guarantees it cannot compound across sweep ticks.
        /// </summary>
        private const float GlobalDetectionSlowdownMultiplier = 1.25f;

        public readonly bool Enabled;
        public readonly bool AllCamerasPassive;
        public readonly float ActiveCameraRatio;
        public readonly float ActiveCameraRatioRiskD;
        public readonly float ActiveCameraRatioRiskC;
        public readonly float ActiveCameraRatioRiskB;
        public readonly float ActiveCameraRatioRiskA;
        public readonly float ActiveCameraRatioRiskS;
        public readonly int ActiveCameraMin;
        public readonly int ActiveCameraMax;
        public readonly float RotationSeconds;
        public readonly float DetectionSeconds;
        public readonly float AlarmDurationSeconds;
        public readonly float AlarmBlackoutSeconds;
        public readonly bool BreakableCamerasEnabled;
        public readonly float CameraHealth;
        public readonly float AlarmLightIntensity;
        public readonly float AlarmAudioVolume;
        public readonly float AlarmCooldownSeconds;
        public readonly bool AwarenessPingEnabled;
        public readonly float AwarenessPingRange;
        public readonly float AwarenessPingLoudness;
        public readonly bool AwarenessSecondPingEnabled;
        public readonly float AwarenessSecondPingDelaySeconds;

        public CctvSecurityConfig(
            bool enabled,
            bool allCamerasPassive,
            float activeCameraRatio,
            float activeCameraRatioRiskD,
            float activeCameraRatioRiskC,
            float activeCameraRatioRiskB,
            float activeCameraRatioRiskA,
            float activeCameraRatioRiskS,
            int activeCameraMin,
            int activeCameraMax,
            float rotationSeconds,
            float detectionSeconds,
            float alarmDurationSeconds,
            float alarmBlackoutSeconds,
            bool breakableCamerasEnabled,
            float cameraHealth,
            float alarmLightIntensity,
            float alarmAudioVolume,
            float alarmCooldownSeconds,
            bool awarenessPingEnabled,
            float awarenessPingRange,
            float awarenessPingLoudness,
            bool awarenessSecondPingEnabled,
            float awarenessSecondPingDelaySeconds)
        {
            Enabled = enabled;
            AllCamerasPassive = allCamerasPassive;
            ActiveCameraRatio = UnityEngine.Mathf.Clamp(activeCameraRatio, 0f, 1f);
            ActiveCameraRatioRiskD = UnityEngine.Mathf.Clamp(activeCameraRatioRiskD, 0f, 1f);
            ActiveCameraRatioRiskC = UnityEngine.Mathf.Clamp(activeCameraRatioRiskC, 0f, 1f);
            ActiveCameraRatioRiskB = UnityEngine.Mathf.Clamp(activeCameraRatioRiskB, 0f, 1f);
            ActiveCameraRatioRiskA = UnityEngine.Mathf.Clamp(activeCameraRatioRiskA, 0f, 1f);
            ActiveCameraRatioRiskS = UnityEngine.Mathf.Clamp(activeCameraRatioRiskS, 0f, 1f);
            ActiveCameraMin = UnityEngine.Mathf.Max(0, activeCameraMin);
            ActiveCameraMax = UnityEngine.Mathf.Max(ActiveCameraMin, activeCameraMax);
            RotationSeconds = UnityEngine.Mathf.Max(1f, rotationSeconds);
            DetectionSeconds = UnityEngine.Mathf.Max(0.1f, detectionSeconds) * GlobalDetectionSlowdownMultiplier;
            AlarmDurationSeconds = UnityEngine.Mathf.Max(1f, alarmDurationSeconds);
            AlarmBlackoutSeconds = UnityEngine.Mathf.Max(0f, alarmBlackoutSeconds);
            BreakableCamerasEnabled = breakableCamerasEnabled;
            CameraHealth = UnityEngine.Mathf.Max(1f, cameraHealth);
            AlarmLightIntensity = UnityEngine.Mathf.Max(0f, alarmLightIntensity);
            AlarmAudioVolume = UnityEngine.Mathf.Clamp01(alarmAudioVolume);
            AlarmCooldownSeconds = UnityEngine.Mathf.Max(0f, alarmCooldownSeconds);
            AwarenessPingEnabled = awarenessPingEnabled;
            AwarenessPingRange = UnityEngine.Mathf.Max(0f, awarenessPingRange);
            AwarenessPingLoudness = UnityEngine.Mathf.Clamp01(awarenessPingLoudness);
            AwarenessSecondPingEnabled = awarenessSecondPingEnabled;
            AwarenessSecondPingDelaySeconds = UnityEngine.Mathf.Max(0.5f, awarenessSecondPingDelaySeconds);
        }

        public static CctvSecurityConfig Current
        {
            get
            {
                char tier = ContractsBridge.GetCurrentRiskTierCached();
                return new CctvSecurityConfig(
                    // Only the host's switches count. Its landing roll holds them, and every other machine
                    // gets the result as SecurityTripDirector.DetectionAllowed, so a joined player's own file
                    // cannot silence the host's cameras. Without a round (menu, after a disconnect) that is
                    // false, and nothing runs. A round the host's debug force turned on passes the switches.
                    !CctvNetworkRole.IsServer() || SecurityTripDirector.ForcedOnThisRoundServer || ResolveEnabledForTier(tier),
                    SurveillanceBootstrap.Config?.AllCamerasPassive?.Value ?? false,
                    CctvModuleConfig.CctvSecurityActiveCameraRatio?.Value ?? 0.20f,
                    CctvModuleConfig.CctvSecurityActiveCameraRatioRiskD?.Value ?? 0.10f,
                    CctvModuleConfig.CctvSecurityActiveCameraRatioRiskC?.Value ?? 0.15f,
                    CctvModuleConfig.CctvSecurityActiveCameraRatioRiskB?.Value ?? 0.25f,
                    CctvModuleConfig.CctvSecurityActiveCameraRatioRiskA?.Value ?? 0.25f,
                    CctvModuleConfig.CctvSecurityActiveCameraRatioRiskS?.Value ?? 0.35f,
                    CctvModuleConfig.CctvSecurityActiveCameraMin?.Value ?? 1,
                    CctvModuleConfig.CctvSecurityActiveCameraMax?.Value ?? 4,
                    CctvModuleConfig.CctvSecurityRotationSeconds?.Value ?? 90f,
                    ResolveDetectionSecondsForTier(tier),
                    CctvModuleConfig.CctvSecurityAlarmDurationSeconds?.Value ?? 10f,
                    // Unbound fallbacks track the bind defaults.
                    CctvModuleConfig.CctvSecurityAlarmBlackoutSeconds?.Value ?? 5f,
                    SurveillanceBootstrap.Config?.BreakableCameras?.Value ?? true,
                    SurveillanceBootstrap.Config?.CameraHealth?.Value ?? 3f,
                    CctvModuleConfig.CctvSecurityAlarmLightIntensity?.Value ?? 8f,
                    CctvModuleConfig.CctvSecurityAlarmAudioVolume?.Value ?? 0.85f,
                    CctvModuleConfig.CctvSecurityAlarmCooldownSeconds?.Value ?? 60f,
                    CctvModuleConfig.CctvSecurityAlarmAwarenessPingEnabled?.Value ?? true,
                    CctvModuleConfig.CctvSecurityAlarmAwarenessPingRange?.Value ?? 45f,
                    CctvModuleConfig.CctvSecurityAlarmAwarenessPingLoudness?.Value ?? 0.9f,
                    CctvModuleConfig.CctvSecurityAlarmAwarenessSecondPingEnabled?.Value ?? false,
                    CctvModuleConfig.CctvSecurityAlarmAwarenessSecondPingDelaySeconds?.Value ?? 4f);
            }
        }

        /// <summary>
        /// The master switch AND the landed moon's tier switch (#466). Folding the tier into
        /// the same <c>Enabled</c> flag every consumer already reads is what makes "D and C
        /// have no alarms" total: the director's tick early-out, the active-set rotation and
        /// the camera-count maths all gate on it already.
        ///
        /// An unrecognized tier ('?' - no contracts plugin, or a modded moon with an
        /// unparseable risk string) keeps the master value, so a CCTV-only profile is
        /// unchanged.
        /// </summary>
        internal static bool ResolveEnabledForTier(char tier)
        {
            bool master = CctvModuleConfig.CctvSecurityEnabled?.Value ?? true;
            if (!master) return false;

            switch (char.ToUpperInvariant(tier))
            {
                // Unbound fallbacks track the bind defaults.
                case 'D': return CctvModuleConfig.CctvSecurityEnabledRiskD?.Value ?? true;
                case 'C': return CctvModuleConfig.CctvSecurityEnabledRiskC?.Value ?? true;
                case 'B': return CctvModuleConfig.CctvSecurityEnabledRiskB?.Value ?? true;
                case 'A': return CctvModuleConfig.CctvSecurityEnabledRiskA?.Value ?? true;
                case 'S': return CctvModuleConfig.CctvSecurityEnabledRiskS?.Value ?? true;
                default: return true;
            }
        }

        private static float ResolveDetectionSecondsForTier(char tier)
        {
            float fallback = CctvModuleConfig.CctvSecurityDetectionSeconds?.Value ?? 2.0f;
            switch (char.ToUpperInvariant(tier))
            {
                case 'D': return CctvModuleConfig.CctvSecurityDetectionSecondsRiskD?.Value ?? fallback;
                case 'C': return CctvModuleConfig.CctvSecurityDetectionSecondsRiskC?.Value ?? fallback;
                case 'B': return CctvModuleConfig.CctvSecurityDetectionSecondsRiskB?.Value ?? fallback;
                case 'A': return CctvModuleConfig.CctvSecurityDetectionSecondsRiskA?.Value ?? fallback;
                case 'S': return CctvModuleConfig.CctvSecurityDetectionSecondsRiskS?.Value ?? fallback;
                default: return fallback;
            }
        }

        // The per-landing lottery and trip ladder. Read by the host only, at the roll and on a trip;
        // unbound fallbacks track the bind defaults.
        internal const string DefaultTripResponses = "warning, investigate, alert, burst";

        internal static float HeatGraceSeconds => CctvModuleConfig.CctvSecurityHeatGraceSeconds?.Value ?? 10f;
        internal static float CameraTripCooldownSeconds => CctvModuleConfig.CctvSecurityCameraTripCooldownSeconds?.Value ?? 30f;
        internal static float HeatDecayDelaySeconds => CctvModuleConfig.CctvSecurityHeatDecayDelaySeconds?.Value ?? 30f;
        internal static float HeatDecayPerSecond => CctvModuleConfig.CctvSecurityHeatDecayPerSecond?.Value ?? 0.5f;
        internal static bool ShutdownClosesSecurityDoors => CctvModuleConfig.CctvSecurityShutdownClosesSecurityDoors?.Value ?? true;

        internal static float ResolveActiveChanceForTier(char tier)
        {
            switch (char.ToUpperInvariant(tier))
            {
                case 'D': return CctvModuleConfig.CctvSecurityActiveChanceRiskD?.Value ?? 25f;
                case 'C': return CctvModuleConfig.CctvSecurityActiveChanceRiskC?.Value ?? 40f;
                case 'B': return CctvModuleConfig.CctvSecurityActiveChanceRiskB?.Value ?? 55f;
                case 'A': return CctvModuleConfig.CctvSecurityActiveChanceRiskA?.Value ?? 70f;
                case 'S': return CctvModuleConfig.CctvSecurityActiveChanceRiskS?.Value ?? 85f;
                default: return CctvModuleConfig.CctvSecurityActiveChanceRiskUnknown?.Value ?? 50f;
            }
        }

        /// <summary>
        /// True when the switches and chances of the landing roll are the host's: on the host itself, and
        /// on a joined player's machine once CSync has brought them (they arrive together). They stay out
        /// when the host runs a version that does not send them, and CSync drops them with the lobby.
        /// </summary>
        internal static bool HostRollSettingsKnown =>
            CctvNetworkRole.IsServer() || CctvModuleConfig.CctvSecurityEnabled?.ValueOverridden == true;

        /// <summary>
        /// What the landing roll would do on a moon of <paramref name="tier"/>, for the terminal
        /// MOONS page (#1760): the same enabled switch and chance expression as
        /// <c>SecurityTripDirector.RollProfileServer</c>, with the chance rounded to whole percent.
        /// The host's settings only while <see cref="HostRollSettingsKnown"/>. An unrecognized tier
        /// reports "?" and the unknown-risk settings, exactly as the roll applies them.
        /// </summary>
        internal static MoonSecurity ResolveMoonSecurity(char tier)
        {
            bool enabled = ResolveEnabledForTier(tier);
            float chance = enabled ? ResolveActiveChanceForTier(tier) : 0f;
            int percent = (int)System.Math.Round(chance, System.MidpointRounding.AwayFromZero);
            return new MoonSecurity(ResolveTierLetter(tier), enabled, percent);
        }

        /// <summary>The tier's upper-case letter, D/C/B/A/S, or "?" for an unrecognized tier.</summary>
        internal static string ResolveTierLetter(char tier)
        {
            switch (char.ToUpperInvariant(tier))
            {
                case 'D': return "D";
                case 'C': return "C";
                case 'B': return "B";
                case 'A': return "A";
                case 'S': return "S";
                default: return "?";
            }
        }

        internal static string ResolveTripResponsesForTier(char tier)
        {
            switch (char.ToUpperInvariant(tier))
            {
                case 'D': return CctvModuleConfig.CctvSecurityTripResponsesRiskD?.Value ?? DefaultTripResponses;
                case 'C': return CctvModuleConfig.CctvSecurityTripResponsesRiskC?.Value ?? DefaultTripResponses;
                case 'B': return CctvModuleConfig.CctvSecurityTripResponsesRiskB?.Value ?? DefaultTripResponses;
                case 'A': return CctvModuleConfig.CctvSecurityTripResponsesRiskA?.Value ?? DefaultTripResponses;
                case 'S': return CctvModuleConfig.CctvSecurityTripResponsesRiskS?.Value ?? DefaultTripResponses;
                default: return CctvModuleConfig.CctvSecurityTripResponsesRiskUnknown?.Value ?? DefaultTripResponses;
            }
        }
    }
}
