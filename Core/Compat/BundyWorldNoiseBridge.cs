using System;
using System.Collections.Generic;
using System.Reflection;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZCompany.Core.Compat
{
    /// <summary>
    /// Soft bridge to Y4NGZCompany's Bundy world-noise bus.
    ///
    /// The CCTV operator station is an audible event. Calling
    /// <c>BundyWorldNoisePatchSupport.Report</c> directly would be a hard reference from
    /// this plugin into the contracts plugin, which LethalCCTV must run without. Everything is
    /// resolved by name once and cached; when Y4NGZCompany is absent every report is a silent
    /// no-op, and when its internals move one Warning names what is missing.
    ///
    /// The meaning is passed as its integer value and boxed back into the real enum here, so
    /// this file never needs the enum type at compile time. The values mirror
    /// <c>Y4NGZCompany.Escalations.Bundy.AI.BundyWorldNoise</c>; they are explicit ordinals
    /// upstream, so they are stable to reorder-refactors on the other side.
    /// </summary>
    internal static class BundyWorldNoiseBridge
    {
        /// <summary>Mirror of <c>BundyWorldNoise.CctvStationUse</c>.</summary>
        internal const int CctvStationUse = 8;

        private const string SupportTypeName =
            "Y4NGZCompany.Escalations.Bundy.BundyWorldNoisePatchSupport";

        private const string NoiseEnumTypeName =
            "Y4NGZCompany.Escalations.Bundy.AI.BundyWorldNoise";

        private static bool _resolved;
        private static MethodInfo _report;
        private static Type _noiseEnumType;
        private static bool _failureReported;

        private const string NoEffect = "the CCTV operator station makes no noise Bundy can hear for the session";

        /// <summary>
        /// Reports one world noise. Never throws: a bus failure must not take down the
        /// interaction that produced the sound, which was the contract on the direct call too.
        /// </summary>
        internal static void Report(Vector3 position, int meaning, PlayerControllerB causedBy)
        {
            Resolve();
            if (_report == null || _noiseEnumType == null)
                return;

            try
            {
                _report.Invoke(null, new object[]
                {
                    position,
                    Enum.ToObject(_noiseEnumType, meaning),
                    causedBy,
                });
            }
            catch (Exception ex)
            {
                if (!_failureReported)
                {
                    _failureReported = true;
                    Exception cause = ex.InnerException ?? ex;
                    BridgeShapeWarnings.Report(
                        nameof(BundyWorldNoiseBridge),
                        CompanyAssemblyBridge.CONTRACTED_PLUGIN_GUID,
                        $"a working BundyWorldNoisePatchSupport.Report ({cause.GetType().Name}: {cause.Message})",
                        NoEffect);
                }
            }
        }

        private static void Resolve()
        {
            if (_resolved)
                return;
            _resolved = true;

            var missing = new List<string>();
            try
            {
                Type support = CompanyAssemblyBridge.ResolveContractedType(SupportTypeName);
                _noiseEnumType = CompanyAssemblyBridge.ResolveContractedType(NoiseEnumTypeName);
                if (support == null)
                    missing.Add(SupportTypeName);
                if (_noiseEnumType == null)
                    missing.Add(NoiseEnumTypeName);
                if (support == null || _noiseEnumType == null)
                    return;

                // Internal on the other side, hence NonPublic; the optional `causedBy`
                // parameter is not optional through reflection, so all three are passed.
                _report = CompanyAssemblyBridge.Found(
                    support.GetMethod(
                        "Report",
                        BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic,
                        binder: null,
                        types: new[] { typeof(Vector3), _noiseEnumType, typeof(PlayerControllerB) },
                        modifiers: null),
                    "BundyWorldNoisePatchSupport.Report(Vector3, BundyWorldNoise, PlayerControllerB)",
                    missing);
            }
            catch (Exception ex)
            {
                _report = null;
                _noiseEnumType = null;
                Exception cause = ex.InnerException ?? ex;
                missing.Add($"the Bundy noise types ({cause.GetType().Name}: {cause.Message})");
            }
            finally
            {
                if (missing.Count != 0)
                    BridgeShapeWarnings.Report(nameof(BundyWorldNoiseBridge), CompanyAssemblyBridge.CONTRACTED_PLUGIN_GUID, string.Join(", ", missing), NoEffect);
            }
        }
    }
}
