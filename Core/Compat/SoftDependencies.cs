using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.Core.Compat
{
    public sealed class SoftDependencies
    {
        public bool OpenBodyCams { get; }
        public bool FacilityMeltdown { get; }
        public bool Y4NGZUpgrades { get; }

        public SoftDependencies()
        {
            OpenBodyCams = OpenBodyCamsCompat.IsLoaded;
            FacilityMeltdown = FacilityMeltdownCompat.IsLoaded;
            Y4NGZUpgrades = Y4NGZUpgradesCompat.IsLoaded;
        }
    }
}
