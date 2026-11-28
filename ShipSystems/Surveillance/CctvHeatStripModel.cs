using System;
using Y4NGZCompany.Facility.Security;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal enum HeatStripMode
    {
        Inactive,
        Active,
        Shutdown,
        SecurityOff
    }

    internal enum HeatPip
    {
        Empty,
        Filled,
        Locked
    }

    internal readonly struct HeatStripView
    {
        internal readonly HeatStripMode Mode;
        internal readonly string StateText;
        private readonly HeatPip _pip1;
        private readonly HeatPip _pip2;
        private readonly HeatPip _pip3;
        private readonly HeatPip _pip4;

        internal HeatStripView(HeatStripMode mode, string stateText, HeatPip pip1, HeatPip pip2, HeatPip pip3, HeatPip pip4)
        {
            Mode = mode;
            StateText = stateText;
            _pip1 = pip1;
            _pip2 = pip2;
            _pip3 = pip3;
            _pip4 = pip4;
        }

        internal HeatPip this[int index] => index switch
        {
            0 => _pip1,
            1 => _pip2,
            2 => _pip3,
            3 => _pip4,
            _ => throw new ArgumentOutOfRangeException(nameof(index))
        };
    }

    internal static class CctvHeatStripModel
    {
        private static readonly string[] RiskStateTexts = { "RISK D", "RISK C", "RISK B", "RISK A", "RISK S", "RISK ?" };

        internal static HeatStripView Build(in SecurityProfile profile)
        {
            if (!profile.Known || !profile.Active)
                return new HeatStripView(HeatStripMode.Inactive, "INACTIVE", HeatPip.Locked, HeatPip.Locked, HeatPip.Locked, HeatPip.Locked);

            int heatTier = Math.Max(0, Math.Min(4, profile.HeatTier));
            HeatStripMode mode = profile.SecurityOff ? HeatStripMode.SecurityOff
                : profile.Shutdown ? HeatStripMode.Shutdown : HeatStripMode.Active;
            string stateText = mode == HeatStripMode.SecurityOff ? "SECURITY OFF"
                : mode == HeatStripMode.Shutdown ? "SHUTDOWN" : RiskStateTexts[RiskIndex(profile.TierLetter)];
            return new HeatStripView(mode, stateText,
                Pip(1, heatTier, profile.CapTier), Pip(2, heatTier, profile.CapTier),
                Pip(3, heatTier, profile.CapTier), Pip(4, heatTier, profile.CapTier));
        }

        private static HeatPip Pip(int tier, int heatTier, int capTier) =>
            tier > capTier ? HeatPip.Locked : tier <= heatTier ? HeatPip.Filled : HeatPip.Empty;

        private static int RiskIndex(string tierLetter) => tierLetter switch
        {
            "D" => 0,
            "C" => 1,
            "B" => 2,
            "A" => 3,
            "S" => 4,
            _ => 5
        };
    }
}
