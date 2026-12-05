using System;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static class CctvIntroTiming
    {
        internal const float Duration = 0.95f;
        internal const float PressContact = 0.35f;
        internal const float PressRelease = 0.43f;
        internal const float GripArrival = 0.84f;
        internal static float Ease(float progress)
        {
            float t = Math.Max(0f, Math.Min(1f, progress));
            return t * t * t * (t * (t * 6f - 15f) + 10f);
        }
        internal static float ClipSeconds(float presentationSeconds, float clipLength)
            => Math.Max(0f, presentationSeconds) * clipLength / Duration;
    }
}
