namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>
    /// The stock arc and marker colours. They never depend on a HUD theme or the colour
    /// preset; a theme package restyles the CCTV surfaces through its renderers.
    /// </summary>
    internal static class CctvHudSkinState
    {
        internal static CctvHudSkinColors Colors => CctvHudSkinPalette.Stock;
    }
}
