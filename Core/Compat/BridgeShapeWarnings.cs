using LethalCCTV;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Interop;

namespace Y4NGZCompany.Core.Compat
{
    /// <summary>
    /// The changed-shape Warning of every LethalCCTV reflection bridge: one line per bridge per session,
    /// written only when the other plugin is loaded. Bridges that off-engine rows compile on their own
    /// declare a <c>ReportShape</c> partial method and implement it here, so those rows need no logger.
    /// </summary>
    internal static class BridgeShapeWarnings
    {
        internal static void Report(string bridge, string otherGuid, string member, string effect)
        {
            PluginPresence.WarnShapeChanged(
                SurveillanceBootstrap.Log ?? LethalCCTVPlugin.Log,
                "LethalCCTV.Bridge",
                bridge,
                otherGuid,
                member,
                effect,
                LethalCCTVPlugin.PluginName,
                LethalCCTVPlugin.PluginVersion);
        }
    }

    internal static partial class ContractsBridge
    {
        static partial void ReportShape(string otherGuid, string member, string effect) =>
            BridgeShapeWarnings.Report(nameof(ContractsBridge), otherGuid, member, effect);
    }

    internal static partial class CompanyAssemblyBridge
    {
        static partial void ReportShape(string otherGuid, string member, string effect) =>
            BridgeShapeWarnings.Report(nameof(CompanyAssemblyBridge), otherGuid, member, effect);
    }
}
