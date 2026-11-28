using System;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Where the local operator is in the CCTV operating-mode sequence, as far as the
    /// first-person arms root (<c>PlayerControllerB.localArmsTransform</c>) is concerned.
    /// <see cref="CctvOperatorArmsOwnership.ResolvePhase"/> maps MonitorFocus's
    /// focus/settle/camera-animation flags and the local session state to it.
    /// </summary>
    internal enum CctvOperatorArmsPhase
    {
        /// <summary>No settle, no focus, no session still winding down.</summary>
        Idle,
        /// <summary>The body settles onto the station; the session has not begun.</summary>
        EntrySettle,
        /// <summary>The enter camera path travels from the standing eye to the seated eye.</summary>
        EnterPath,
        /// <summary>The camera holds the seated operating eye.</summary>
        Seated,
        /// <summary>The exit camera glide (hand-release delay included) returns to the standing eye.</summary>
        ExitGlide,
        /// <summary>Root, camera and special-interact state are already handed back.</summary>
        HandedBack,
    }

    /// <summary>Which writer owns the local arms root in a <see cref="CctvOperatorArmsPhase"/>.</summary>
    internal enum CctvOperatorArmsOwner
    {
        /// <summary>Vanilla's arms glue; the operator session must not write the root.</summary>
        Vanilla,
        /// <summary>The arms renderers are hidden and nothing writes the root.</summary>
        Hidden,
        /// <summary>The session blends between the standing camera relation and the station pin.</summary>
        SessionBlend,
        /// <summary>The session pins the shoulders to the station frame.</summary>
        SessionStation,
    }

    /// <summary>
    /// #1614 P7: pure ownership rules for the local first-person arms root in CCTV
    /// operating mode. Unity-free on purpose so the regression suite drives the exact
    /// rules production uses; MonitorFocus supplies its flags and camera clock,
    /// OperatorAnimSession applies the result and asks whether it may write at all.
    ///
    /// The station pin alone separated the arms from the view: on enter the arms
    /// reached up from the seat while the camera still stood, and on exit (and after
    /// handback) they stayed at the seat while the camera stood up. The blend keeps
    /// the shoulders on the rendered camera at the standing relation at both ends of
    /// the camera move, and hands the root back to vanilla at handback.
    /// </summary>
    internal static class CctvOperatorArmsOwnership
    {
        // Shortest retract window; also the floor for a degenerate glide length.
        internal const float MinRetractSeconds = 0.05f;

        internal static CctvOperatorArmsOwner Resolve(CctvOperatorArmsPhase phase)
        {
            switch (phase)
            {
                case CctvOperatorArmsPhase.EntrySettle:
                    return CctvOperatorArmsOwner.Hidden;
                case CctvOperatorArmsPhase.EnterPath:
                case CctvOperatorArmsPhase.ExitGlide:
                    return CctvOperatorArmsOwner.SessionBlend;
                case CctvOperatorArmsPhase.Seated:
                    return CctvOperatorArmsOwner.SessionStation;
                default:
                    return CctvOperatorArmsOwner.Vanilla;
            }
        }

        /// <summary>
        /// The arms phase from MonitorFocus's flags and the local session state. The
        /// handback window (glide complete, cleanup running, or focus over while the
        /// session still runs) is <see cref="CctvOperatorArmsPhase.HandedBack"/>.
        /// </summary>
        internal static CctvOperatorArmsPhase ResolvePhase(
            bool entrySettleActive,
            bool focused,
            bool exitingFocus,
            bool focusViewAnimating,
            bool focusViewExitPending,
            bool hasEnterPath,
            bool sessionActive,
            bool sessionWindingDown)
        {
            if (entrySettleActive)
                return CctvOperatorArmsPhase.EntrySettle;
            if (focused && !exitingFocus)
            {
                if (focusViewAnimating)
                {
                    if (focusViewExitPending)
                        return CctvOperatorArmsPhase.ExitGlide;
                    return hasEnterPath
                        ? CctvOperatorArmsPhase.EnterPath
                        : CctvOperatorArmsPhase.Seated;
                }
                if (!focusViewExitPending)
                    return CctvOperatorArmsPhase.Seated;
            }
            return focused || exitingFocus || sessionActive || sessionWindingDown
                ? CctvOperatorArmsPhase.HandedBack
                : CctvOperatorArmsPhase.Idle;
        }

        /// <summary>
        /// Raw progress (0..1) of the focus-view camera animation (enter path or exit
        /// glide), as ApplyPhysicalFocusViewCore drives it: the camera holds its start pose
        /// (and the clock does not advance) until <paramref name="delayUntil"/>, then
        /// rawT = elapsed / duration.
        /// </summary>
        internal static float GlideRawProgress(float now, float delayUntil, float elapsedSeconds, float durationSeconds)
            => now < delayUntil ? 0f : Clamp01(elapsedSeconds / Math.Max(0.0001f, durationSeconds));

        /// <summary>
        /// Whether the local operator session may write the first-person arms this frame
        /// (root pin, hand targets, manual IK). False only where vanilla owns the root and
        /// its arms glue runs; the glue runs only while <c>inSpecialInteractAnimation</c> is
        /// false (<paramref name="vanillaArmsGlueActive"/>), so with the glue off the session
        /// stays the writer and no frame is left without one.
        /// </summary>
        internal static bool SessionMayWriteLocalArms(CctvOperatorArmsPhase phase, bool vanillaArmsGlueActive)
            => !vanillaArmsGlueActive || Resolve(phase) != CctvOperatorArmsOwner.Vanilla;

        /// <summary>
        /// Weight of the station pin against the standing camera relation:
        /// 0 = the shoulders ride the camera at the standing relation, 1 = the station pin.
        /// <paramref name="easedProgress01"/> is the camera's own eased progress for the
        /// phase, so the shoulders arrive and leave with the view.
        /// </summary>
        internal static float SeatedWeight(CctvOperatorArmsPhase phase, float easedProgress01)
        {
            switch (phase)
            {
                case CctvOperatorArmsPhase.EnterPath:
                    return Clamp01(easedProgress01);
                case CctvOperatorArmsPhase.ExitGlide:
                    return 1f - Clamp01(easedProgress01);
                case CctvOperatorArmsPhase.Seated:
                    return 1f;
                default:
                    return 0f;
            }
        }

        /// <summary>
        /// Exit hand retract driven by the exit glide's raw progress instead of wall time:
        /// smoothstep over the last <paramref name="retractSeconds"/> of the glide, so the
        /// hands reach their rest exactly when the glide (and the camera handback) completes.
        /// The retract is clamped to [<see cref="MinRetractSeconds"/>, glide].
        /// </summary>
        internal static float ExitHandRetractBlend(float exitRawT, float glideSeconds, float retractSeconds)
        {
            float glide = Math.Max(MinRetractSeconds, glideSeconds);
            float retract = Math.Min(Math.Max(MinRetractSeconds, retractSeconds), glide);
            float t = Clamp01((Clamp01(exitRawT) * glide - (glide - retract)) / retract);
            return t * t * (3f - 2f * t);
        }

        private static float Clamp01(float value) => Math.Max(0f, Math.Min(1f, value));
    }
}
