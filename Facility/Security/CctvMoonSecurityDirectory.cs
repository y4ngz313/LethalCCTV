using Y4NGZCompany.Core.Compat;
using Y4NGZCore.Modules;
using Y4NGZCore.Modules.Security;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// Publishes per-moon facility security for the terminal's MOONS page (#1760). Each answer is
    /// read on demand from this machine's <c>[Security Systems]</c> config, with the tier resolved
    /// the way the landing roll resolves it; nothing is replicated, so a client sees its own
    /// config, not the host's. A moon that never takes a contract (#1760 W14-B,
    /// <see cref="ContractsBridge.IsNoContractLevel"/>) has no answer, so the page shows no
    /// security line for it, the way the landing roll never activates security there.
    /// </summary>
    internal sealed class CctvMoonSecurityDirectory : IMoonSecurityDirectory
    {
        internal static readonly CctvMoonSecurityDirectory Instance = new CctvMoonSecurityDirectory();

        private CctvMoonSecurityDirectory()
        {
        }

        internal static void Register() => ModuleCapabilityRegistry.Register(
            ModuleCapabilities.MoonSecurityDirectory, Instance);

        public bool TryGet(int levelId, out MoonSecurity info)
        {
            info = default;
            StartOfRound round = StartOfRound.Instance;
            if (round == null || round.levels == null)
                return false;

            // Keyed by levelID only: a route or array index is not the same number on modded lists.
            SelectableLevel[] levels = round.levels;
            for (int i = 0; i < levels.Length; i++)
            {
                SelectableLevel level = levels[i];
                if (level != null && level.levelID == levelId)
                {
                    if (ContractsBridge.IsNoContractLevel(level))
                        return false;

                    info = CctvSecurityConfig.ResolveMoonSecurity(ContractsBridge.GetRiskTier(level));
                    return true;
                }
            }

            return false;
        }
    }
}
