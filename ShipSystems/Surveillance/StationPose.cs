using System;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal readonly struct StationPose
    {
        internal const float TapDuration = 0.54f;
        internal const float MainframePitchLevelDuration = 0.40f;
        internal const float MainframePitchExitDuration = 0.35f;
        internal readonly float Contact;
        internal readonly float Framing;
        internal readonly float Approach;
        internal readonly float Release;

        internal StationPose(bool keyboard, float elapsed, float exitElapsed, float tapRemaining = 0f)
        {
            // Freeze the entry and tap clocks at release so an interrupted approach
            // cannot acquire the controls as the exit clip pulls the arms away.
            float release = Math.Max(0f, exitElapsed);
            float approach = Math.Max(0f, elapsed - release);
            Approach = approach;
            Release = release;
            float grip = keyboard ? CctvIntroTiming.Ease((approach - 0.21f) / 0.19f)
                : CctvIntroTiming.Ease((approach - 0.58f) / (CctvIntroTiming.GripArrival - 0.58f));
            float tap = tapRemaining + release;
            if (!keyboard && tap > 0f)
                grip *= 1f - CctvIntroTiming.Ease(Math.Min(tap, TapDuration - tap) / 0.11f);
            Contact = grip * (1f - CctvIntroTiming.Ease(release / 0.15f));
            Framing = CctvIntroTiming.Ease((approach - 0.58f) / (keyboard ? 0.52f : 0.40f))
                * (1f - CctvIntroTiming.Ease(release / 0.26f));
        }

        // Home transforms sit at 1.514 m, keycap tops at 1.463 m. Leave a
        // fingertip thickness at full depression and a little travel at rest.
        internal static float PadOffset(float lift)
            => -0.042f + Math.Max(-0.005f, Math.Min(0.04f, lift));

        internal float Pullback(bool keyboard, float depth)
            => Framing * Math.Max(0f, Math.Min(keyboard ? 0.07f : 0.09f, depth - (keyboard ? 0.30f : -0.175f)));

        // The clip supplies the parent pitch. Only the remaining angle belongs on the child.
        internal static float EntryLocalPitch(float standingPitch, float containerPitch, float elapsed)
        {
            float remaining = 1f - CctvIntroTiming.Ease(elapsed / CctvIntroTiming.PressContact);
            // Keep the next vanilla Euler read on the same yaw and roll branch.
            return Math.Max(-89f, Math.Min(89f, (standingPitch - containerPitch) * remaining));
        }

        // Signed world pitch in degrees (positive = looking down) from eye to target.
        internal static float TargetPitchDegrees(float deltaY, float planarDistance)
        {
            if (planarDistance <= 0.001f)
                return 0f;
            float pitch = (float)(Math.Atan2(-deltaY, planarDistance) * (180.0 / Math.PI));
            return Math.Max(-45f, Math.Min(45f, pitch));
        }

        // Smoothly levels the mainframe world pitch from the entering standing look onto
        // MainframeScreenCenter within MainframePitchLevelDuration without additive overshoot.
        internal static float MainframeWorldPitch(float standingPitch, float screenPitch, float elapsed)
        {
            float blend = CctvIntroTiming.Ease(elapsed / MainframePitchLevelDuration);
            return standingPitch + (screenPitch - standingPitch) * blend;
        }

        // Smoothly returns the mainframe world pitch to level horizon during graceful exit.
        internal static float MainframeExitWorldPitch(float exitStartWorldPitch, float exitElapsed)
        {
            float release = CctvIntroTiming.Ease(exitElapsed / MainframePitchExitDuration);
            return exitStartWorldPitch * (1f - release);
        }

        // Compensates the animated CameraContainer pitch so the child camera achieves
        // desiredWorldPitch directly without additive child + container pitch overshoot.
        internal static float CompensatedLocalPitch(float desiredWorldPitch, float containerPitch)
            => Math.Max(-89f, Math.Min(89f, desiredWorldPitch - containerPitch));

        internal static float IdleWeight(float elapsed, float duration, float fade)
            => CctvIntroTiming.Ease((elapsed - (duration - fade)) / fade);

        // Intersection of the upper-arm and forearm reach spheres.
        internal static void ElbowCircle(float upper, float lower, float distance,
            out float along, out float radius)
        {
            along = (upper * upper + distance * distance - lower * lower) / (2f * distance);
            along = Math.Max(-upper, Math.Min(upper, along));
            radius = (float)Math.Sqrt(Math.Max(0f, upper * upper - along * along));
        }
    }
}
