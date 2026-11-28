namespace Y4NGZCompany.Facility.Cameras
{
    // Mount mode surfaced on each pick so the placement diagnostic
    // log can be read at a glance, and so the prefab workstream can
    // route to wall-prop vs hanging-ceiling-prop without re-deriving the
    // branch from geometry. Stored on CCTVCamera alongside the corner data.
    internal enum CameraMountMode
    {
        Ceiling,
        Wall,
        Exterior,
    }

    // Config-derived placement float bundled. Geometry inputs
    // (Tile, worldAABB, sortedIndex) stay as their own parameters — they
    // come from different sources and at different lifecycle points than
    // this tuning knob, so unifying them would obscure the data flow.
    // SurfaceMount.Compute reads WallMountHeightM.
    internal readonly struct PlacementParams
    {
        public readonly float WallMountHeightM;        // wall-mount camera height above worldAABB.min.y

        public PlacementParams(float wallMountHeightM)
        {
            WallMountHeightM = wallMountHeightM;
        }
    }
}
