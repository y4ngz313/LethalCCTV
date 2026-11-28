namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>Every LethalCCTV manual-render producer, in same-frame eligibility tie-break order.</summary>
    internal enum CctvRenderClient
    {
        FeedSnapshot = 0,
        LeftCompositor = 1,
        RightCompositor = 2,
    }
}
