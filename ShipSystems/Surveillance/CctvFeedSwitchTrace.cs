using System.Globalization;
using System.Text;
using UnityEngine;
using UnityEngine.Rendering;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Camera Trace only: while the local player is seated at the CCTV station, the pose the
    /// active camera renders with (sampled as HDRP begins rendering it, once a frame) and the
    /// frame time, kept for the last <see cref="FramesBefore"/> frames. When the shown feed
    /// changes, those frames and the next <see cref="FramesAfter"/> are written to the log as one
    /// block, so a view that jolts on a feed switch shows as a pose step or a long frame.
    /// </summary>
    internal static class CctvFeedSwitchTrace
    {
        private const int FramesBefore = 15;
        private const int FramesAfter = 15;
        private const int NoFeed = int.MinValue;

        private struct Sample
        {
            internal int Frame;
            internal float DtMs;
            internal Vector3 Position;
            internal Vector3 Euler;
            internal int Feed;
        }

        private static readonly Sample[] Before = new Sample[FramesBefore];
        private static readonly StringBuilder Block = new StringBuilder(4096);
        private static int _beforeCount;
        private static int _beforeNext;
        private static int _afterLeft;
        private static int _lastFeed = NoFeed;
        private static int _lastFrame = -1;
        private static int _switches;
        private static bool _hasPrevious;
        private static Sample _previous;
        private static bool _subscribed;

        /// <summary>From the LateUpdate pass while Camera Trace is on.</summary>
        internal static void Tick()
        {
            if (_subscribed)
                return;
            _subscribed = true;
            RenderPipelineManager.beginCameraRendering += OnBeginCameraRendering;
        }

        internal static void Shutdown()
        {
            if (_subscribed)
                RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
            _subscribed = false;
            Reset();
        }

        private static void Reset()
        {
            _beforeCount = 0;
            _beforeNext = 0;
            _afterLeft = 0;
            _lastFeed = NoFeed;
            _hasPrevious = false;
            Block.Clear();
        }

        private static void OnBeginCameraRendering(ScriptableRenderContext context, Camera camera)
        {
            StartOfRound round = StartOfRound.Instance;
            if (round == null || camera != round.activeCamera || Time.frameCount == _lastFrame)
                return;
            _lastFrame = Time.frameCount;
            bool traceOn = SurveillanceBootstrap.Config?.CameraTraceEnabled?.Value == true;
            if (!MonitorFocus.IsFocused || !traceOn)
            {
                // A block cut short by leaving the seat is still written.
                if (_afterLeft > 0)
                    SurveillanceBootstrap.Log?.LogInfo(Block.ToString());
                if (_lastFeed != NoFeed)
                    Reset();
                // Camera Trace turned off: stop sampling camera renders until it is on again.
                if (!traceOn)
                {
                    RenderPipelineManager.beginCameraRendering -= OnBeginCameraRendering;
                    _subscribed = false;
                }
                return;
            }

            Transform transform = camera.transform;
            var sample = new Sample
            {
                Frame = Time.frameCount,
                DtMs = Time.unscaledDeltaTime * 1000f,
                Position = transform.position,
                Euler = transform.eulerAngles,
                // Bodycam feeds as 1000 + roster index, facility feeds as their page.
                Feed = MonitorFocus.IsBodycamFeedActive
                    ? 1000 + MonitorFocus.ActiveBodycamFeedIndex
                    : QuadCameraAssignment.CurrentPage,
            };

            if (_lastFeed != NoFeed && sample.Feed != _lastFeed && _afterLeft == 0)
                BeginBlock(sample.Feed);
            _lastFeed = sample.Feed;

            if (_afterLeft > 0)
            {
                Append(sample);
                if (--_afterLeft == 0)
                {
                    SurveillanceBootstrap.Log?.LogInfo(Block.ToString());
                    Block.Clear();
                    _beforeCount = 0;
                }
                return;
            }

            Before[_beforeNext] = sample;
            _beforeNext = (_beforeNext + 1) % FramesBefore;
            if (_beforeCount < FramesBefore)
                _beforeCount++;
            _previous = sample;
            _hasPrevious = true;
        }

        private static void BeginBlock(int toFeed)
        {
            _switches++;
            Block.Clear();
            Block.Append("[LethalCCTV][FeedSwitchTrace] switch ").Append(_switches)
                .Append(' ').Append(FeedName(_lastFeed)).Append(" -> ").Append(FeedName(toFeed))
                .Append(" (frame dt_ms x y z pitch yaw roll dPos_mm dPitch dYaw feed; the first ")
                .Append(_beforeCount).Append(" rows are before the switch)");
            int start = (_beforeNext - _beforeCount + FramesBefore) % FramesBefore;
            _hasPrevious = false;
            for (int i = 0; i < _beforeCount; i++)
                Append(Before[(start + i) % FramesBefore]);
            _afterLeft = FramesAfter;
        }

        private static void Append(Sample sample)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            float dPos = _hasPrevious ? (sample.Position - _previous.Position).magnitude * 1000f : 0f;
            float dPitch = _hasPrevious ? Mathf.DeltaAngle(_previous.Euler.x, sample.Euler.x) : 0f;
            float dYaw = _hasPrevious ? Mathf.DeltaAngle(_previous.Euler.y, sample.Euler.y) : 0f;
            Block.Append('\n')
                .Append(sample.Frame.ToString(inv)).Append(' ')
                .Append(sample.DtMs.ToString("F2", inv)).Append(' ')
                .Append(sample.Position.x.ToString("F4", inv)).Append(' ')
                .Append(sample.Position.y.ToString("F4", inv)).Append(' ')
                .Append(sample.Position.z.ToString("F4", inv)).Append(' ')
                .Append(sample.Euler.x.ToString("F3", inv)).Append(' ')
                .Append(sample.Euler.y.ToString("F3", inv)).Append(' ')
                .Append(sample.Euler.z.ToString("F3", inv)).Append(' ')
                .Append(dPos.ToString("F2", inv)).Append(' ')
                .Append(dPitch.ToString("F3", inv)).Append(' ')
                .Append(dYaw.ToString("F3", inv)).Append(' ')
                .Append(FeedName(sample.Feed));
            _previous = sample;
            _hasPrevious = true;
        }

        private static string FeedName(int feed)
        {
            return feed >= 1000 ? "bodycam" + (feed - 1000) : "facility" + feed;
        }
    }
}
