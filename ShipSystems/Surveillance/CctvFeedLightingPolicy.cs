namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal readonly struct CctvFeedLightingTarget
    {
        internal readonly bool ShouldOverride;
        internal readonly bool TargetSunlightEnabled;
        internal readonly float TargetBlackSkyWeight;
        internal readonly float TargetIndirectLightDimmer;

        internal CctvFeedLightingTarget(
            bool shouldOverride,
            bool targetSunlightEnabled,
            float targetBlackSkyWeight,
            float targetIndirectLightDimmer)
        {
            ShouldOverride = shouldOverride;
            TargetSunlightEnabled = targetSunlightEnabled;
            TargetBlackSkyWeight = targetBlackSkyWeight;
            TargetIndirectLightDimmer = targetIndirectLightDimmer;
        }
    }

    /// <summary>
    /// Pure-logic lighting isolation policy for CCTV cameras.
    /// Vanilla TimeOfDay toggles sunDirect/sunIndirect and blackSkyVolume solely off the local
    /// player's isInsideFactory state, so an interior CCTV camera rendered while the operator
    /// stands outside on the ship otherwise receives full shadowless outdoor sunlight through
    /// the underground dungeon ceiling.
    /// </summary>
    internal static class CctvFeedLightingPolicy
    {
        internal static CctvFeedLightingTarget Evaluate(
            bool isCctvFeed,
            bool isInteriorFeed,
            bool inShipPhase,
            bool localPlayerInside)
        {
            if (!isCctvFeed || inShipPhase)
                return default;

            if (isInteriorFeed)
            {
                return new CctvFeedLightingTarget(
                    shouldOverride: true,
                    targetSunlightEnabled: false,
                    targetBlackSkyWeight: 1f,
                    targetIndirectLightDimmer: 0f);
            }

            if (localPlayerInside)
            {
                return new CctvFeedLightingTarget(
                    shouldOverride: true,
                    targetSunlightEnabled: true,
                    targetBlackSkyWeight: 0f,
                    targetIndirectLightDimmer: 1f);
            }

            return default;
        }
    }
}
