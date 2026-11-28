namespace Y4NGZCompany.Facility.Cameras.Placement
{
    internal static class PlacementGateTally
    {
        internal static int FixtureRenderer;
        internal static int NearPlane;
        internal static int NearPlanePan;

        internal static void Reset()
        {
            FixtureRenderer = 0;
            NearPlane = 0;
            NearPlanePan = 0;
        }

        internal static void RejectNearPlane(bool runtimePan)
        {
            if (runtimePan) NearPlanePan++;
            else NearPlane++;
        }
    }
}
