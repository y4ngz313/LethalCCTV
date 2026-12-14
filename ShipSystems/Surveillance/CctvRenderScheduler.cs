using System;
using System.Diagnostics;
using UnityEngine;
using Y4NGZCore.Modules;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// The only caller of <c>Camera.Render()</c> in LethalCCTV. Producers state
    /// what they want with <see cref="Request"/>; <see cref="Pump"/> runs once per frame at
    /// the end of <c>SurveillanceBootstrap.LateUpdateCore</c> and performs at most one
    /// manual render per <see cref="Time.frameCount"/>, across every producer.
    ///
    /// Cadence: a request is eligible once <c>cadenceSeconds</c> have passed since that
    /// producer's last render. A bypass request (dirty content, a switch flash, an outline
    /// fade) shortens the wait to
    /// <see cref="CctvRenderQueue.DirtyBypassMinIntervalSeconds"/> but never below it, so
    /// animation cannot turn into a per-frame render.
    ///
    /// Unfocused budget: while the local player is not at the station
    /// (<see cref="MonitorFocus.IsFocused"/> false), every producer's wait is raised to
    /// <see cref="CctvRenderQueue.UnfocusedFloorEligibleFraction"/> of one period of
    /// <c>Unmanned Idle Render Hz</c> (1 s when that is 0), counted from that producer's own
    /// last render, so with nobody at the station each ship monitor stays within that rate on
    /// its own. While another player is seated (<see cref="CCTVMonitorFeedSync.HasOperator"/>)
    /// the producers share that one period, as one budget.
    ///
    /// Fairness: eligible requests are served oldest-eligible first, ties by
    /// <see cref="CctvRenderClient"/> order, so with three producers every eligible request is
    /// served within three frames. A request stays pending until it is served or cancelled,
    /// so a delayed snapshot still lands; producers keep their own dirty flags until their
    /// render callback actually runs. The request state and selection live in
    /// <see cref="CctvRenderQueue"/>.
    ///
    /// The render callbacks are fixed static methods held in one array, so requesting and
    /// pumping allocate nothing.
    /// </summary>
    internal static class CctvRenderScheduler
    {
        private const int ClientCount = 3;

        private static readonly CctvRenderQueue Queue = new CctvRenderQueue(ClientCount);
        private static readonly string[] RenderErrorKeys =
        {
            "cctv.render.snapshot",
            "cctv.render.left",
            "cctv.render.right",
        };
        // Nested timing names on the LateUpdate Slow/EXTREME line, CctvRenderClient order.
        private static readonly string[] ClientStepNames =
        {
            "Pump.FeedSnapshot",
            "Pump.LeftCompositor",
            "Pump.RightCompositor",
        };

        // Each returns true when it issued a Camera.Render, false when its target has gone
        // (no camera, page no longer shown) and the request should simply be dropped.
        private static readonly Func<bool>[] _renderers =
        {
            QuadCameraAssignment.RenderScheduledFeedSnapshot,
            CCTVVanillaMonitorDisplay.RenderScheduledLeftCompositor,
            CCTVVanillaMonitorDisplay.RenderScheduledRightCompositor,
        };

        private static int _lastPumpFrame = -1;
        private static int _lastRenderFrame = -1;
        private static int _rendersInLastRenderFrame;

        internal static long TotalRenders { get; private set; }
        /// <summary>Highest number of manual renders observed in one frame; the contract is 1.</summary>
        internal static int MaxRendersInOneFrame { get; private set; }
        internal static long LastPumpElapsedTicks { get; private set; }
        internal static long WorstPumpElapsedTicks { get; private set; }

        internal static long GetRenderCount(CctvRenderClient client) => Queue.GetRenderCount((int)client);
        internal static bool IsPending(CctvRenderClient client) => Queue.IsPending((int)client);

        /// <summary>
        /// Asks for one render of <paramref name="client"/>. Repeating the request while it
        /// is pending only refreshes the cadence; a bypass stays set until served.
        /// </summary>
        internal static void Request(CctvRenderClient client, float cadenceSeconds, bool bypassCadence)
        {
            Queue.Request((int)client, cadenceSeconds, bypassCadence);
        }

        internal static void Cancel(CctvRenderClient client)
        {
            Queue.Cancel((int)client);
        }

        internal static void CancelAll()
        {
            for (int i = 0; i < ClientCount; i++)
                Cancel((CctvRenderClient)i);
        }

        internal static void Pump()
        {
            int frame = Time.frameCount;
            if (frame == _lastPumpFrame)
                return;
            _lastPumpFrame = frame;

            long startedAt = Stopwatch.GetTimestamp();
            float now = Time.unscaledTime;
            try
            {
                float floorSeconds = CctvRenderQueue.ResolveUnfocusedFloorSeconds(
                    MonitorFocus.IsFocused,
                    QuadCameraAssignment.ResolveUnmannedIdleCameraFps());
                bool sharedFloor = CCTVMonitorFeedSync.HasOperator;

                // A callback that finds nothing to render does not spend the frame's
                // render, so the next-oldest request gets it. Bounded by ClientCount.
                for (int attempt = 0; attempt < ClientCount; attempt++)
                {
                    int chosen = Queue.SelectForFrame(now, frame, floorSeconds, sharedFloor);
                    if (chosen < 0)
                        break;
                    if (Serve(chosen, now, frame))
                        break;
                }
            }
            finally
            {
                long elapsed = Stopwatch.GetTimestamp() - startedAt;
                LastPumpElapsedTicks = elapsed;
                if (elapsed > WorstPumpElapsedTicks)
                    WorstPumpElapsedTicks = elapsed;
            }
        }

        internal static void ResetStats()
        {
            TotalRenders = 0;
            MaxRendersInOneFrame = 0;
            LastPumpElapsedTicks = 0;
            WorstPumpElapsedTicks = 0;
            _lastRenderFrame = -1;
            _rendersInLastRenderFrame = 0;
            Queue.ResetRenderCounts();
        }

        private static bool Serve(int index, float now, int frame)
        {
            bool rendered = false;
            long startedAt = Stopwatch.GetTimestamp();
            try
            {
                rendered = _renderers[index]();
            }
            catch (Exception ex)
            {
                // A throwing callback still spent its render attempt; count it so the
                // one-per-frame bound holds even on the failure path.
                rendered = true;
                if (!ModuleDiagnostics.HasWarned(RenderErrorKeys[index]))
                {
                    ModuleDiagnostics.WarnOnce(RenderErrorKeys[index],
                        $"[LethalCCTV] Scheduled {(CctvRenderClient)index} render failed: {ex.Message}");
                }
            }
            finally
            {
                SurveillanceBootstrap.RecordLateUpdateNestedStep(
                    ClientStepNames[index], Stopwatch.GetTimestamp() - startedAt);
            }

            Queue.Complete(index, now, rendered);
            if (!rendered)
                return false;

            TotalRenders++;
            _rendersInLastRenderFrame = _lastRenderFrame == frame ? _rendersInLastRenderFrame + 1 : 1;
            _lastRenderFrame = frame;
            if (_rendersInLastRenderFrame > MaxRendersInOneFrame)
                MaxRendersInOneFrame = _rendersInLastRenderFrame;
            return true;
        }
    }
}
