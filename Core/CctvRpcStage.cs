using System;
using System.Globalization;
using System.Reflection;
using HarmonyLib;
using Unity.Netcode;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Core
{
    /// <summary>
    /// LethalCCTV's one reader of a vanilla RPC method's stage. NGO-woven RPC methods are entered once to send and once
    /// more when the delivery runs the body (the host enters both for its own calls); only the execute stage is the
    /// event happening on this machine. The RPC body resets the stage before it returns, so patches read it in their
    /// prefix.
    ///
    /// The field and its enum are protected NGO internals, bound once on first use through a Harmony field ref (no
    /// per-call allocation), independent of any patch that reads it. The member is resolved by name because NGO
    /// renumbered the enum between releases. When the field cannot be bound, <see cref="IsExecuting"/> answers false
    /// and one warning is logged.
    /// </summary>
    internal static class CctvRpcStage
    {
        private const string StageFieldName = "__rpc_exec_stage";
        private const string ExecuteMemberName = "Execute";

        private static AccessTools.FieldRef<NetworkBehaviour, int> _stage;
        private static int _execute;
        private static bool _resolved;

        /// <summary>The stage field is bound, so <see cref="IsExecuting"/> can answer true.</summary>
        internal static bool IsBound
        {
            get
            {
                if (!_resolved)
                    Resolve();
                return _stage != null;
            }
        }

        /// <summary>True while NGO is delivering an RPC to <paramref name="behaviour"/> (its execute stage); false while unbound.</summary>
        internal static bool IsExecuting(NetworkBehaviour behaviour)
        {
            return IsBound && behaviour != null && _stage(behaviour) == _execute;
        }

        private static void Resolve()
        {
            _resolved = true;
            try
            {
                FieldInfo field = AccessTools.Field(typeof(NetworkBehaviour), StageFieldName);
                Type stageType = field != null ? field.FieldType : null;
                if (stageType == null || !stageType.IsEnum || Enum.GetUnderlyingType(stageType) != typeof(int)
                    || !Enum.IsDefined(stageType, ExecuteMemberName))
                {
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] NetworkBehaviour." + StageFieldName + " ('" + ExecuteMemberName
                        + "') not found; RPC patches that need the execute stage stay off.");
                    return;
                }

                _execute = Convert.ToInt32(Enum.Parse(stageType, ExecuteMemberName), CultureInfo.InvariantCulture);
                _stage = AccessTools.FieldRefAccess<NetworkBehaviour, int>(field);
            }
            catch (Exception ex)
            {
                _stage = null;
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Could not bind NetworkBehaviour." + StageFieldName
                    + "; RPC patches that need the execute stage stay off. " + ex.Message);
            }
        }
    }
}
