using System;
using Y4NGZCore.Modules.Security;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>Publishes CCTV's replicated profile without exposing CCTV types to Core or UI.</summary>
    internal sealed class CctvFacilitySecurityStatus : IFacilitySecurityStatus
    {
        internal static readonly CctvFacilitySecurityStatus Instance = new CctvFacilitySecurityStatus();
        private bool _known;
        private bool _active;

        private CctvFacilitySecurityStatus()
        {
            _known = CctvSecurityState.Current.Known;
            _active = CctvSecurityState.Current.Active;
            CctvSecurityState.Changed += OnProfileChanged;
        }

        public event Action Changed;

        public bool TryGetStatus(out bool known, out bool active)
        {
            SecurityProfile profile = CctvSecurityState.Current;
            known = profile.Known;
            active = profile.Active;
            return true;
        }

        private void OnProfileChanged(SecurityProfile profile)
        {
            if (_known == profile.Known && _active == profile.Active)
                return;
            _known = profile.Known;
            _active = profile.Active;
            Changed?.Invoke();
        }
    }
}
