using System;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Pure bounds for the one-time session monitor fit (#1418). Unity-free on
    /// purpose so the regression suite drives the exact production limits.
    /// A wrong screen frame (e.g. the map-screen canvas fallback following the
    /// radar target) produced an unbounded pullback that flung the operator
    /// camera backwards and tripped the Interactions displacement guard.
    /// </summary>
    internal static class CctvMonitorFitPolicy
    {
        /// <summary>Clean sessions measure about 0.09 m; the #1418 runaway exceeded 1.2 m.</summary>
        internal const float MaxPullbackMeters = 0.35f;

        /// <summary>The main monitor centre measures about 1.9 m from the focus anchor eye on a clean entry; a frame farther than this is not the monitor wall.</summary>
        internal const float MaxScreenCenterDistanceMeters = 3.0f;

        /// <summary>The main monitor face is under a metre across in either axis.</summary>
        internal const float MaxHalfExtentMeters = 1.0f;

        /// <summary>
        /// Bounds the fitted eye pullback to [0, <see cref="MaxPullbackMeters"/>] (#1418).
        /// </summary>
        internal static float ClampPullback(float pullback)
            => Math.Min(Math.Max(0f, pullback), MaxPullbackMeters);

        /// <summary>
        /// Whether a resolved monitor screen frame is plausible enough to fit (#1418):
        /// its centre lies within <see cref="MaxScreenCenterDistanceMeters"/> of the eye
        /// and both half extents are positive and at most <see cref="MaxHalfExtentMeters"/>.
        /// </summary>
        internal static bool IsPlausibleScreenFrame(float centerDistanceFromEye, float halfWidth, float halfHeight)
            => centerDistanceFromEye <= MaxScreenCenterDistanceMeters
                && halfWidth > 0f && halfWidth <= MaxHalfExtentMeters
                && halfHeight > 0f && halfHeight <= MaxHalfExtentMeters;
    }
}
