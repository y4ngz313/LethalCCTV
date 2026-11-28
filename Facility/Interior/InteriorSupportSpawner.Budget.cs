using System;
using Stopwatch = System.Diagnostics.Stopwatch;

using Y4NGZCompany.Bootstrap;
namespace Y4NGZCompany.Facility.Interior
{
    internal static partial class InteriorSupportSpawner
    {
        private const double SpawnFrameBudgetMilliseconds = 3.0;

        /// <summary>
        /// One synchronous startup step longer than this is a frame drop the coroutine
        /// budget could not prevent, which is what the perf summary exists to flag.
        /// </summary>
        private const double StartupStepWarningMilliseconds = 12.0;
        private const double StartupCpuWarningMilliseconds = 50.0;

        private static bool ShouldYieldFrame(SpawnBudgetContext perf)
        {
            if (perf == null)
                return false;

            if (perf.Frame.Elapsed.TotalMilliseconds < SpawnFrameBudgetMilliseconds)
                return false;

            perf.Frames++;
            perf.Frame.Restart();
            return true;
        }

        private static object YieldNextFrame(SpawnBudgetContext perf)
        {
            if (perf != null)
            {
                perf.Frames++;
                perf.Frame.Restart();
            }

            return null;
        }

        /// <summary>With the CCTV terminal unpurchased,
        /// InteriorSupportCameraInjector returns zero results by design, so "no support camera
        /// could confirm coverage" would be a guaranteed warning every single round on the most
        /// common install. It stays a warning only when cameras were actually possible.</summary>
        private static void LogMainframeCoverageUnconfirmed()
        {
            const string message =
                "[MoonContracts.Mainframe] Mainframe spawned but no CCTV support camera could confirm coverage.";
            if (!Y4NGZCompany.ShipSystems.Surveillance.CCTVTerminalUnlockable.IsPurchased())
            {
                CctvModuleConfig.Log?.LogInfo(message + " (CCTV terminal unpurchased; support cameras are disabled by design.)");
                return;
            }

            CctvModuleConfig.Log?.LogWarning(message);
        }

        private static void LogSupportSpawnPerf(SpawnBudgetContext perf, SpawnRoundResult result)
        {
            if (perf == null || result == null)
                return;

            int navmeshPaths = Math.Max(0, InteriorAnchorService.NavMeshPathCalculationCount - perf.NavMeshPathStart);
            int physicsCasts = Math.Max(0, InteriorAnchorService.PhysicsQueryCount - perf.PhysicsQueryStart);
            string message =
                $"[MoonContracts.Perf] support-spawn total={Math.Max(0, perf.Total.ElapsedMilliseconds):0.00}ms " +
                $"frames={Math.Max(1, perf.Frames)} startupCpu={Math.Max(0, perf.StartupCpuMilliseconds):0.00}ms " +
                $"slowestStartup={perf.SlowestStartupStep}:{Math.Max(0, perf.SlowestStartupStepMilliseconds):0.00}ms " +
                $"navmeshPaths={navmeshPaths} physicsCasts~={physicsCasts} fixtures={result.FixturesSpawned} cameras={result.CamerasTouched}";
            // The budgeted coroutine holds every sliced step near the frame budget, so a
            // healthy round is routine telemetry; only a synchronous startup step big enough
            // to be a visible hitch earns a warning.
            // The Warning tier is a diagnostics signal, so it is gated on the
            // PerformanceTimingLogging bind; otherwise the line is Info only above 20 ms
            // (a healthy round is Debug).
            double totalMilliseconds = Math.Max(0.0, perf.Total.Elapsed.TotalMilliseconds);
            Y4NGZCompany.ShipSystems.Surveillance.CctvLogTier tier =
                Y4NGZCompany.ShipSystems.Surveillance.CctvDiagnosticLogPolicy.SupportSpawnReceipt(
                    totalMilliseconds,
                    SurveillanceBootstrap.PerformanceTimingEnabled,
                    perf.SlowestStartupStepMilliseconds,
                    perf.StartupCpuMilliseconds,
                    StartupStepWarningMilliseconds,
                    StartupCpuWarningMilliseconds);
            SurveillanceBootstrap.LogAt(CctvModuleConfig.Log, tier, message);
        }

        private static void RecordStartupStep(SpawnBudgetContext perf, string stepName, long startTicks)
        {
            if (perf == null)
                return;

            double elapsed = (Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency;
            perf.StartupCpuMilliseconds += elapsed;
            if (elapsed <= perf.SlowestStartupStepMilliseconds)
                return;

            perf.SlowestStartupStepMilliseconds = elapsed;
            perf.SlowestStartupStep = stepName;
        }

        private sealed class SpawnBudgetContext
        {
            internal readonly Stopwatch Total = Stopwatch.StartNew();
            internal readonly Stopwatch Frame = Stopwatch.StartNew();
            internal readonly int NavMeshPathStart = InteriorAnchorService.NavMeshPathCalculationCount;
            internal readonly int PhysicsQueryStart = InteriorAnchorService.PhysicsQueryCount;
            internal int Frames = 1;
            internal double StartupCpuMilliseconds;
            internal double SlowestStartupStepMilliseconds;
            internal string SlowestStartupStep = "none";
        }

        private sealed class SpawnRoundResult
        {
            internal int RoomsUsed;
            internal int FixturesSpawned;
            internal int CamerasTouched;
            internal bool Succeeded;
        }
    }
}
