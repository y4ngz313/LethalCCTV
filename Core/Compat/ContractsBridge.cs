using System;
using System.Collections.Generic;
using System.Reflection;

namespace Y4NGZCompany.Core.Compat
{
    /// <summary>
    /// Soft bridge to the parts of Y4NGZCompany's contract layer that CCTV security reads.
    ///
    /// Four things cross this boundary:
    /// - which contract is running, so Containment Breach can suspend hostile cameras;
    /// - the moon's risk tier, which scales how many cameras go security-active, and any
    ///   route moon's tier, which the terminal MOONS page shows security for (#1760);
    /// - whether a moon never takes a contract (the host's verdict, carried by Contracted's
    ///   assignment snapshot), which keeps security off that moon entirely (#1760 W14-B);
    /// - whether the Containment Breach contract is holding the lockdown gates, so the
    ///   mainframe drill and CCTV alarm never open them under it.
    ///
    /// All members are resolved by name once and cached. With Y4NGZCompany absent, the
    /// contract/risk fallbacks mean "no contract is running" and "no recognized tier", and
    /// the no-contract verdict falls back to Core's local <c>SpecialMoonRule</c>.
    /// </summary>
    internal static partial class ContractsBridge
    {
        private const string StateTypeName =
            "Y4NGZCompany.Contracts._Shared.MoonContractState";

        /// <summary>
        /// Risk tier reported when the contracts plugin is absent. CctvSecurityDirector treats
        /// any unrecognized tier as "use the flat ActiveCameraRatio/ActiveCameraMax fallback",
        /// which is exactly the intended behaviour here.
        /// </summary>
        private const char UnknownRiskTier = '?';

        private static bool _resolved;
        private static MethodInfo _getCurrentContract;
        private static object _namedContract;
        private static bool _namedContractIsBreach;
        private static MethodInfo _getCurrentRiskTier;
        private static MethodInfo _getRiskTier;
        private static MethodInfo _isNoContractLevel;
        private static PropertyInfo _containmentLockdownHeld;

        /// <summary>True while the Containment Breach contract is the active contract.</summary>
        internal static bool IsContainmentBreachContractActive()
        {
            Resolve();
            if (_getCurrentContract == null)
                return false;

            try
            {
                // Compared by enum name rather than by value: this assembly cannot see
                // MoonContractType, and the numeric values are free to shift when a
                // contract is added upstream.
                object contract = _getCurrentContract.Invoke(null, null);
                if (contract == null)
                    return false;
                // Asked every frame: turn each contract into its name once, not on every call.
                if (!contract.Equals(_namedContract))
                {
                    _namedContract = contract;
                    _namedContractIsBreach = string.Equals(contract.ToString(), "ContainmentBreach", StringComparison.Ordinal);
                }
                return _namedContractIsBreach;
            }
            catch (Exception ex)
            {
                SlotFailed(_getCurrentContract, ex, "CCTV stops reading the active contract, so Containment Breach no longer suspends hostile cameras, for the session");
                _getCurrentContract = null;
                return false;
            }
        }

        /// <summary>The current moon's C/B/A/S risk tier, or '?' when it cannot be resolved.</summary>
        internal static char GetCurrentRiskTier()
        {
            Resolve();
            if (_getCurrentRiskTier == null)
                return UnknownRiskTier;

            try
            {
                return _getCurrentRiskTier.Invoke(null, null) is char tier ? tier : UnknownRiskTier;
            }
            catch (Exception ex)
            {
                SlotFailed(_getCurrentRiskTier, ex, "CCTV stops reading the risk tier and uses its flat camera ratio for the session");
                _getCurrentRiskTier = null;
                return UnknownRiskTier;
            }
        }

        /// <summary>
        /// <paramref name="level"/>'s D/C/B/A/S risk tier through the same Contracted parser the
        /// landing roll's <see cref="GetCurrentRiskTier"/> uses, or '?' when Contracted is absent,
        /// the level is null or the call fails (#1760).
        /// </summary>
        internal static char GetRiskTier(SelectableLevel level)
        {
            Resolve();
            if (_getRiskTier == null || level == null)
                return UnknownRiskTier;

            try
            {
                return _getRiskTier.Invoke(null, new object[] { level }) is char tier ? tier : UnknownRiskTier;
            }
            catch (Exception ex)
            {
                SlotFailed(_getRiskTier, ex, "CCTV stops reading route-moon risk tiers, so the terminal shows none, for the session");
                _getRiskTier = null;
                return UnknownRiskTier;
            }
        }

        /// <summary>
        /// True when <paramref name="level"/> never takes a contract, so it never gets facility
        /// security either (#1760 W14-B). Contracted's <c>MoonContractState.IsNoContractLevel</c>
        /// answers with the host's verdict on a client (it carries it in the assignment
        /// snapshot); without Contracted, on an older Contracted without that method, or when
        /// the call fails, this machine's <see cref="SpecialMoonRule.IsSpecial(SelectableLevel)"/>
        /// decides. False for a null level.
        /// </summary>
        internal static bool IsNoContractLevel(SelectableLevel level)
        {
            if (level == null)
                return false;

            Resolve();
            MethodInfo method = _isNoContractLevel;
            if (method != null)
            {
                try
                {
                    if (method.Invoke(null, new object[] { level }) is bool verdict)
                        return verdict;
                }
                catch (Exception ex)
                {
                    SlotFailed(method, ex, "CCTV uses its own special-moon rule for the session");
                    _isNoContractLevel = null;
                }
            }

            return SpecialMoonRule.IsSpecial(level);
        }

        /// <summary>
        /// <see cref="GetCurrentRiskTier"/> behind a short-lived cache (#466).
        ///
        /// The per-risk-level security block made the tier part of
        /// <c>CctvSecurityConfig.Current</c>, which presentation code reads per camera per
        /// frame; a reflection <c>Invoke</c> at that rate is not free and the answer only
        /// changes when the crew lands on another moon. One second of staleness is
        /// invisible - the tier is fixed for the whole round.
        /// </summary>
        internal static char GetCurrentRiskTierCached()
        {
            float now = UnityEngine.Time.unscaledTime;
            if (_riskTierCachedAt > 0f && now - _riskTierCachedAt < RiskTierCacheSeconds && now >= _riskTierCachedAt)
                return _cachedRiskTier;

            _cachedRiskTier = GetCurrentRiskTier();
            _riskTierCachedAt = now;
            return _cachedRiskTier;
        }

        private const float RiskTierCacheSeconds = 1f;
        private static char _cachedRiskTier = UnknownRiskTier;
        private static float _riskTierCachedAt;

        /// <summary>True while the Containment Breach contract itself is holding the gates shut.</summary>
        internal static bool ContainmentLockdownHeld => ReadBool(ref _containmentLockdownHeld);

        private static bool ReadBool(ref PropertyInfo slot)
        {
            Resolve();
            PropertyInfo property = slot;
            if (property == null)
                return false;

            try
            {
                return property.GetValue(null) is bool value && value;
            }
            catch (Exception ex)
            {
                SlotFailed(property, ex, "CCTV stops reading that lockdown flag and treats it as off for the session");
                slot = null;
                return false;
            }
        }

        // One line per session, never per call: a failed slot is nulled, so each catch above runs once.
        private static void SlotFailed(MemberInfo member, Exception ex, string effect)
        {
            Exception cause = ex.InnerException ?? ex;
            ReportShape(
                CompanyAssemblyBridge.CONTRACTED_PLUGIN_GUID,
                $"a working {member.DeclaringType?.Name}.{member.Name} ({cause.GetType().Name}: {cause.Message})",
                effect);
        }

        // Writes the changed-shape Warning when Contracted is loaded; the implementation reaches the
        // plugin log, which the off-engine rows that compile this file do not have.
        static partial void ReportShape(string otherGuid, string member, string effect);

        private static void Resolve()
        {
            if (_resolved)
                return;
            _resolved = true;

            const BindingFlags StaticMembers =
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

            var missing = new List<string>();
            try
            {
                Type state = CompanyAssemblyBridge.ResolveContractedType(StateTypeName);
                if (state == null)
                {
                    missing.Add(StateTypeName);
                }
                else
                {
                    _getCurrentContract = CompanyAssemblyBridge.Found(state.GetMethod("GetCurrentContract", StaticMembers, null, Type.EmptyTypes, null), "MoonContractState.GetCurrentContract", missing);
                    _getCurrentRiskTier = CompanyAssemblyBridge.Found(state.GetMethod("GetCurrentRiskTier", StaticMembers, null, Type.EmptyTypes, null), "MoonContractState.GetCurrentRiskTier", missing);
                    _getRiskTier = CompanyAssemblyBridge.Found(state.GetMethod("GetRiskTier", StaticMembers, null, new[] { typeof(SelectableLevel) }, null), "MoonContractState.GetRiskTier", missing);
                    _isNoContractLevel = CompanyAssemblyBridge.Found(state.GetMethod("IsNoContractLevel", StaticMembers, null, new[] { typeof(SelectableLevel) }, null), "MoonContractState.IsNoContractLevel", missing);
                    _containmentLockdownHeld = CompanyAssemblyBridge.Found(state.GetProperty("ContainmentLockdownHeld", StaticMembers), "MoonContractState.ContainmentLockdownHeld", missing);
                }
            }
            catch (Exception ex)
            {
                _getCurrentContract = null;
                _getCurrentRiskTier = null;
                _getRiskTier = null;
                _isNoContractLevel = null;
                _containmentLockdownHeld = null;
                Exception cause = ex.InnerException ?? ex;
                missing.Add($"the Contracted types ({cause.GetType().Name}: {cause.Message})");
            }

            if (missing.Count != 0)
            {
                ReportShape(
                    CompanyAssemblyBridge.CONTRACTED_PLUGIN_GUID,
                    string.Join(", ", missing),
                    "the missing parts fall back to CCTV's flat camera ratio and its own special-moon rule for the session");
            }
        }
    }
}
