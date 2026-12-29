using System.Diagnostics;
using Y4NGZCompany.ShipSystems.Surveillance;
using UnityEngine;

namespace Y4NGZCompany.Bootstrap
{
    /// <summary>
    /// One "heavy" ship-setup stage per frame, so the first ship arrival does not stack the station
    /// build, the sticky-note visual bind, the station warm-ups, the night-vision shader load and
    /// the whole monitor spawn into one or two LateUpdates. Every stage claims the frame before it
    /// runs; a stage that finds the frame already claimed returns without doing anything and tries
    /// again next frame, so the stages are serialized in the order
    /// SurveillanceBootstrap.LateUpdate calls them (station, note, monitor, HUD scan).
    ///
    /// A claim is only held while the stage actually did work: a stage that had nothing to do
    /// (latched, throttled or failed its precondition) releases the claim so a later stage in the
    /// same frame can use it. Main-thread only; the claim is the frame number, so it needs no
    /// reset and cannot survive a frame.
    /// </summary>
    internal static class ShipStageGate
    {
        // The station's first build, one stage per frame: pose, anchors, control rig, publish.
        internal const string StationBuildPose = "SurveillanceBootstrap.ShipStage.StationBuild.Pose";
        internal const string StationBuildAnchors = "SurveillanceBootstrap.ShipStage.StationBuild.Anchors";
        internal const string StationBuildControlRig = "SurveillanceBootstrap.ShipStage.StationBuild.ControlRig";
        internal const string StationBuildPublish = "SurveillanceBootstrap.ShipStage.StationBuild.Publish";
        internal const string NoteVisualBind = "SurveillanceBootstrap.ShipStage.NoteVisualBind";
        internal const string NoteSafetyScan = "SurveillanceBootstrap.ShipStage.NoteSafetyScan";
        internal const string ShaderProbe = "SurveillanceBootstrap.ShipStage.ShaderProbe";
        internal const string NightVisionLoad = "SurveillanceBootstrap.ShipStage.NightVisionLoad";
        internal const string CameraVisualWarm = "SurveillanceBootstrap.ShipStage.CameraVisualWarm";
        internal const string FocusHudPrewarm = "SurveillanceBootstrap.ShipStage.FocusHudPrewarm";
        internal const string DriverRegistry = "SurveillanceBootstrap.ShipStage.DriverRegistry";
        internal const string FocusChromeFontWarm = "SurveillanceBootstrap.ShipStage.FocusChromeFontWarm";

        internal const string FirstEntryWarm = "SurveillanceBootstrap.ShipStage.FirstEntryWarm";

        private static int _claimedFrame = -1;

        /// <summary>Claims this frame for one heavy stage. False when another stage already did.</summary>
        internal static bool TryBegin(out long startedAt)
        {
            int frame = Time.frameCount;
            if (_claimedFrame == frame)
            {
                startedAt = 0L;
                return false;
            }
            _claimedFrame = frame;
            startedAt = Stopwatch.GetTimestamp();
            return true;
        }

        /// <summary>
        /// Closes a stage opened by <see cref="TryBegin"/>. <paramref name="didWork"/> false hands
        /// the frame back; true records the stage's duration as a nested timer on this pass's
        /// slow-pass line and, with Performance Timing Logging on, as one line carrying the frame
        /// number so Playtest logs show one stage per frame.
        /// </summary>
        internal static void End(string timerName, long startedAt, bool didWork)
        {
            if (!didWork)
            {
                _claimedFrame = -1;
                return;
            }

            long ticks = Stopwatch.GetTimestamp() - startedAt;
            SurveillanceBootstrap.RecordLateUpdateNestedStep(timerName, ticks);
            if (!SurveillanceBootstrap.PerformanceTimingEnabled)
                return;

            double milliseconds = ticks * 1000.0 / Stopwatch.Frequency;
            SurveillanceBootstrap.LogAt(
                SurveillanceBootstrap.Log,
                milliseconds > CctvDiagnosticLogPolicy.ReportAboveMilliseconds ? CctvLogTier.Warning : CctvLogTier.Info,
                $"[LethalCCTV.Timing] {timerName} frame={Time.frameCount} took {milliseconds:0.00}ms");
        }
    }
}
