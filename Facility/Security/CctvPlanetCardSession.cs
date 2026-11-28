using System;
using TMPro;
using Y4NGZCore.Modules.Security;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>Owns just the security suffix during one vanilla intro, including a late profile.</summary>
    internal sealed class CctvPlanetCardSession
    {
        private TMP_Text _summary;
        private IFacilitySecurityStatus _status;
        private string _description;
        private string _lastStatus;
        private string _writtenSummary;

        internal void Begin(TMP_Text summary, IFacilitySecurityStatus status)
        {
            End();
            if (summary == null || status == null)
                return;
            _summary = summary;
            _description = FacilitySecurityText.WithoutStatus(summary.text);
            _status = status;
            _status.Changed += Refresh;
            Refresh();
        }

        private void Refresh()
        {
            if (_summary == null || _status == null)
                return;
            string text = _status.TryGetStatus(out bool known, out bool active) && known
                ? (active ? FacilitySecurityText.Active : FacilitySecurityText.Inactive) : string.Empty;
            if (text == _lastStatus)
                return;
            string current = CurrentDescription();
            if (current == null)
                return;
            _description = current;
            _lastStatus = text;
            _writtenSummary = FacilitySecurityText.WithStatus(current, text);
            if (_summary.text != _writtenSummary)
                _summary.text = _writtenSummary;
        }

        private string CurrentDescription()
        {
            string current = _summary.text;
            if (!current.StartsWith(_description, StringComparison.Ordinal))
                return null;
            if (_writtenSummary != null && current.StartsWith(_writtenSummary, StringComparison.Ordinal))
                return current.Length == _writtenSummary.Length ? _description
                    : _description + current.Substring(_writtenSummary.Length);
            return FacilitySecurityText.WithoutStatus(current);
        }

        internal void End()
        {
            if (_status != null)
                _status.Changed -= Refresh;
            // A new vanilla write owns the text already; teardown must not restore the old moon over it.
            if (_summary != null)
            {
                string current = CurrentDescription();
                if (current != null && current != _summary.text)
                    _summary.text = current;
            }
            _summary = null;
            _status = null;
            _description = null;
            _lastStatus = null;
            _writtenSummary = null;
        }
    }
}
