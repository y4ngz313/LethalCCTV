using System;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>The security profile snapshot for this round.</summary>
    public readonly struct SecurityProfile : IEquatable<SecurityProfile>
    {
        public readonly bool Known;
        public readonly bool Active;
        public readonly string TierLetter;
        public readonly int CapTier;
        public readonly int Trips;
        public readonly float Heat;
        public int HeatTier => (int)(Heat / 25f);
        public readonly bool Shutdown;
        public readonly bool SecurityOff;

        public SecurityProfile(bool known, bool active, string tierLetter, int capTier, int trips, float heat, bool shutdown, bool securityOff)
        {
            Known = known;
            Active = active;
            TierLetter = tierLetter ?? "?";
            CapTier = capTier;
            Trips = trips;
            Heat = heat;
            Shutdown = shutdown;
            SecurityOff = securityOff;
        }

        public static readonly SecurityProfile Unknown = new SecurityProfile(false, false, "?", 2, 0, 0f, false, false);

        public bool Equals(SecurityProfile other)
        {
            return Known == other.Known
                && Active == other.Active
                && string.Equals(TierLetter, other.TierLetter, StringComparison.Ordinal)
                && CapTier == other.CapTier
                && Trips == other.Trips
                && Heat.Equals(other.Heat)
                && Shutdown == other.Shutdown
                && SecurityOff == other.SecurityOff;
        }

        public override bool Equals(object obj) => obj is SecurityProfile other && Equals(other);

        public override int GetHashCode() => HashCode.Combine(Known, Active, TierLetter, CapTier, Trips, Heat, Shutdown, SecurityOff);

        public static bool operator ==(SecurityProfile left, SecurityProfile right) => left.Equals(right);
        public static bool operator !=(SecurityProfile left, SecurityProfile right) => !left.Equals(right);
    }

    /// <summary>The current replicated security profile, readable on every peer.</summary>
    public static class CctvSecurityState
    {
        public static SecurityProfile Current { get; private set; } = SecurityProfile.Unknown;
        public static event Action<SecurityProfile> Changed;

        internal static void Publish(SecurityProfile profile)
        {
            if (profile == Current)
                return;

            Current = profile;
            Action<SecurityProfile> handlers = Changed;
            if (handlers == null)
                return;

            foreach (Delegate handler in handlers.GetInvocationList())
            {
                try
                {
                    ((Action<SecurityProfile>)handler)(profile);
                }
                catch (Exception ex)
                {
                    CctvModuleConfig.Log?.LogWarning(
                        $"[MoonContracts.CctvSecurity] Security profile listener failed: {ex}");
                }
            }
        }

        internal static void Reset() => Publish(SecurityProfile.Unknown);
    }
}
