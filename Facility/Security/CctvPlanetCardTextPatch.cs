using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using TMPro;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// StartOfRound.openingDoorsSequence writes summary at 2909 and risk at 2910, then yields ten seconds.
    /// Inject after that final text setter, not after an arbitrary MoveNext that might precede the intro.
    /// </summary>
    [HarmonyPatch]
    internal static class CctvPlanetCardTextPatch
    {
        private static MethodBase TargetMethod() => AccessTools.EnumeratorMoveNext(
            AccessTools.Method(typeof(StartOfRound), "openingDoorsSequence"));

        [HarmonyTranspiler]
        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
        {
            FieldInfo riskText = AccessTools.Field(typeof(HUDManager), "planetRiskLevelText");
            MethodInfo setText = AccessTools.PropertySetter(typeof(TMP_Text), "text");
            MethodInfo begin = AccessTools.Method(typeof(CctvPlanetCardPresentation), nameof(CctvPlanetCardPresentation.Begin));
            bool writingRisk = false;
            int matches = 0;
            foreach (CodeInstruction instruction in instructions)
            {
                yield return instruction;
                if (instruction.LoadsField(riskText))
                    writingRisk = true;
                if (writingRisk && instruction.Calls(setText))
                {
                    yield return new CodeInstruction(OpCodes.Call, begin);
                    writingRisk = false;
                    matches++;
                }
            }
            if (matches != 1)
                throw new InvalidOperationException("Planet intro risk text write was not unique; security card hook not installed.");
        }
    }
}
