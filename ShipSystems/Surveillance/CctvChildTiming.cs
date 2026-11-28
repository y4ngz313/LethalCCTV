using System.Diagnostics;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>Disabled child diagnostics acquire no timestamps and do no aggregation.</summary>
    internal static class CctvChildTiming
    {
        internal static long Start() =>
            SurveillanceBootstrap.PerformanceTimingEnabled ? Stopwatch.GetTimestamp() : 0L;

        internal static long Record(string name, long startedAt, int count = -1)
        {
            if (!SurveillanceBootstrap.PerformanceTimingEnabled || startedAt == 0L) return 0L;
            long finishedAt = Stopwatch.GetTimestamp();
            long ticks = finishedAt - startedAt;
            SurveillanceBootstrap.RecordLateUpdateNestedStep(name, ticks);
            double milliseconds = ticks * 1000.0 / Stopwatch.Frequency;
            bool hitch = milliseconds > CctvDiagnosticLogPolicy.ReportAboveMilliseconds;
            if (hitch || milliseconds >= 0.5)
            {
                SurveillanceBootstrap.LogAt(SurveillanceBootstrap.Log,
                    hitch ? CctvLogTier.Warning : CctvLogTier.Info,
                    $"[LethalCCTV.Timing] {name} took {milliseconds:0.00}ms; items={count}");
            }
            return finishedAt;
        }

        /// <summary>
        /// #1498 B5 — a rare receipt that must show even when fast (a cache hit, a once-per-batch
        /// scene query), so a capture can count it and read its cost. Same gate and nested-step
        /// record as <see cref="Record"/>, but always one line while timing is on.
        /// <paramref name="detail"/> is appended verbatim; build it only when
        /// <paramref name="startedAt"/> is nonzero.
        /// </summary>
        internal static long RecordReceipt(string name, long startedAt, int count, string detail)
        {
            if (!SurveillanceBootstrap.PerformanceTimingEnabled || startedAt == 0L) return 0L;
            long finishedAt = Stopwatch.GetTimestamp();
            long ticks = finishedAt - startedAt;
            SurveillanceBootstrap.RecordLateUpdateNestedStep(name, ticks);
            double milliseconds = ticks * 1000.0 / Stopwatch.Frequency;
            SurveillanceBootstrap.LogAt(SurveillanceBootstrap.Log,
                milliseconds > CctvDiagnosticLogPolicy.ReportAboveMilliseconds ? CctvLogTier.Warning : CctvLogTier.Info,
                $"[LethalCCTV.Timing] {name} took {milliseconds:0.00}ms; items={count}; {detail}");
            return finishedAt;
        }
    }
}
