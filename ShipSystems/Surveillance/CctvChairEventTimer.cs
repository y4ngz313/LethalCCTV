using System.Diagnostics;
using System.Text;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Child timers for the focus-entry <c>Enter.chair-event</c> bucket (#1478 K5). The chair
    /// event is a local synchronous multicast (<see cref="CCTVStationEvents.RaiseChairEntered"/>)
    /// that cost 122.6 ms in Playtest 2 with no breakdown. MonitorFocus arms this around the
    /// raise; the subscribers stamp named spans (<c>Start</c>/<c>Stop</c>) while it is armed,
    /// and one sibling <c>[EntryPerf]</c> line with the same frame number lists them. Spans
    /// nest (a subscriber total contains its children), so they are NOT additive.
    /// Disarmed, every hook is one bool test and no timestamp is read; nothing here changes
    /// the order or outcome of the chair path.
    /// </summary>
    internal static class CctvChairEventTimer
    {
        private const int MaxSpans = 32;
        private const double MinReportedMilliseconds = 0.05;

        private static readonly string[] _names = new string[MaxSpans];
        private static readonly long[] _ticks = new long[MaxSpans];
        private static readonly StringBuilder _builder = new StringBuilder(512);
        private static int _count;
        private static int _dropped;
        private static bool _armed;
        private static long _beganAt;
        private static long _endedAt;

        /// <summary>Arms capture for one chair event.</summary>
        internal static void Begin()
        {
            _count = 0;
            _dropped = 0;
            _endedAt = 0L;
            _armed = true;
            _beganAt = Stopwatch.GetTimestamp();
        }

        /// <summary>Timestamp for <see cref="Stop"/>; 0 (and no clock read) while disarmed.</summary>
        internal static long Start() => _armed ? Stopwatch.GetTimestamp() : 0L;

        /// <summary>Records <paramref name="name"/> (Parent.Child) as the time since <paramref name="startedAt"/>.</summary>
        internal static void Stop(string name, long startedAt)
        {
            if (!_armed)
                return;

            long elapsed = Stopwatch.GetTimestamp() - startedAt;
            if (_count >= MaxSpans)
            {
                _dropped++;
                return;
            }

            _names[_count] = name;
            _ticks[_count] = elapsed;
            _count++;
        }

        /// <summary>Disarms and fixes the chair-event total; call right after the raise.</summary>
        internal static void End()
        {
            if (!_armed)
                return;

            _endedAt = Stopwatch.GetTimestamp();
            _armed = false;
        }

        /// <summary>Emits the sibling line for the event closed by <see cref="End"/>. Kept
        /// separate so the formatting is outside the measured chair-event bucket.</summary>
        internal static void Report()
        {
            if (_endedAt == 0L)
                return;

            long endedAt = _endedAt;
            _endedAt = 0L;
            double ticksToMs = 1000.0 / Stopwatch.Frequency;
            double totalMs = (endedAt - _beganAt) * ticksToMs;

            // #1405: Warning only above 20 ms, Info only with Performance Timing Logging on,
            // otherwise no line and nothing is formatted.
            CctvLogTier tier = CctvDiagnosticLogPolicy.FocusProbe(totalMs, SurveillanceBootstrap.PerformanceTimingEnabled);
            if (tier == CctvLogTier.None)
                return;

            _builder.Length = 0;
            _builder.Append("[LethalCCTV][EntryPerf] phase=chair-event frame=").Append(Time.frameCount)
                .Append(" Enter.chair-event=").Append(totalMs.ToString("F2")).Append("ms (nested, not additive:");
            double belowFloorMs = 0.0;
            for (int i = 0; i < _count; i++)
            {
                double ms = _ticks[i] * ticksToMs;
                if (ms < MinReportedMilliseconds)
                {
                    belowFloorMs += ms;
                    continue;
                }

                _builder.Append(' ').Append(_names[i]).Append('=').Append(ms.ToString("F2"));
            }

            if (_dropped > 0)
                _builder.Append(" dropped=").Append(_dropped);
            if (belowFloorMs >= MinReportedMilliseconds)
                _builder.Append(" sub-floor=").Append(belowFloorMs.ToString("F2"));
            _builder.Append(')');

            SurveillanceBootstrap.LogAt(SurveillanceBootstrap.Log, tier, _builder.ToString());
        }
    }
}
