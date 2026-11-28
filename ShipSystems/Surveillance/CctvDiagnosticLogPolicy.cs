namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>Log level a diagnostic line is emitted at; None means no line at all.</summary>
    internal enum CctvLogTier
    {
        None = 0,
        Debug = 1,
        Info = 2,
        Warning = 3,
    }

    /// <summary>
    /// #1405 S15: Unity-free threshold/level rules for the focus, spawn and round timing
    /// lines, so ordinary play stays quiet while a real hitch still warns. Emitters in
    /// MonitorFocus, SurveillanceBootstrap, CCTVOperatorStation, DungeonCameraSpawner and
    /// InteriorSupportSpawner call these; source-linked into tests/CctvGameplayRegression.
    /// "timing" is the plugin's existing Performance Timing Logging switch.
    /// </summary>
    internal static class CctvDiagnosticLogPolicy
    {
        /// <summary>A measured cost strictly above this is worth a line in ordinary play.</summary>
        internal const double ReportAboveMilliseconds = 20.0;

        /// <summary>Focus entry/exit telemetry: Warning above 20 ms, Info only with timing on, else nothing.</summary>
        internal static CctvLogTier FocusProbe(double elapsedMilliseconds, bool timing)
        {
            if (elapsedMilliseconds > ReportAboveMilliseconds)
                return CctvLogTier.Warning;
            return timing ? CctvLogTier.Info : CctvLogTier.None;
        }

        /// <summary>Spawn receipts (persistent monitor, station split): Warning above 20 ms, else Debug.</summary>
        internal static CctvLogTier SpawnReceipt(double totalMilliseconds)
            => totalMilliseconds > ReportAboveMilliseconds ? CctvLogTier.Warning : CctvLogTier.Debug;

        /// <summary>Once-per-round receipts (camera spawn, support spawn): Info above 20 ms, else Debug.</summary>
        internal static CctvLogTier RoundReceipt(double totalMilliseconds)
            => totalMilliseconds > ReportAboveMilliseconds ? CctvLogTier.Info : CctvLogTier.Debug;

        /// <summary>
        /// Support-spawn receipt: the diagnostics Warning tier (timing on and a startup step or
        /// the startup CPU above its threshold) is kept; otherwise the round-receipt rule.
        /// </summary>
        internal static CctvLogTier SupportSpawnReceipt(
            double totalMilliseconds,
            bool timing,
            double slowestStartupStepMilliseconds,
            double startupCpuMilliseconds,
            double stepWarningMilliseconds,
            double cpuWarningMilliseconds)
        {
            if (timing
                && (slowestStartupStepMilliseconds > stepWarningMilliseconds
                    || startupCpuMilliseconds > cpuWarningMilliseconds))
            {
                return CctvLogTier.Warning;
            }

            return RoundReceipt(totalMilliseconds);
        }
    }
}
