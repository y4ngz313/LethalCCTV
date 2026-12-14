using UnityEngine;
using Y4NGZCompany.ShipSystems.Surveillance;

namespace LethalCCTV.Api
{
    /// <summary>
    /// What the left monitor draws for one moving feed. <see cref="MovingCameraFeeds"/> writes it; the
    /// station reads it from the feed's holder (<c>CCTVCamera.MovingFeed</c>). Local to this peer.
    /// </summary>
    internal sealed class MovingFeedState
    {
        internal LeftFeedStyle Style;
        internal string StatusText = string.Empty;
        internal MovingFeedTone Tone;
        internal Transform Target;
        internal bool HasTargetPoint;
        internal Vector3 TargetPoint;
        // Metres shown beside TARGET; below zero the station measures it each repaint.
        internal float TargetDistance = -1f;
        internal bool SignalLost;

        /// <summary>A live target transform, or a fixed point.</summary>
        internal bool HasTarget => Target != null || HasTargetPoint;
    }
}
