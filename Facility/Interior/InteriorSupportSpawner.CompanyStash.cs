using System.Collections.Generic;
using BepInEx.Configuration;
using Y4NGZCompany.Facility.Interior.Placement;
using Y4NGZCompany.Facility.Interior.Placement.Authored;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Facility.Security;
using Y4NGZCompany.Facility.Stash;
namespace Y4NGZCompany.Facility.Interior
{
    internal static partial class InteriorSupportSpawner
    {
        private static bool TrySelectCompanyStashes(
            IReadOnlyList<AuthoredInteriorPlacementPose> candidates,
            out List<AuthoredInteriorPlacementPose> selected,
            out int targetCount,
            out string riskLabel)
        {
            selected = new List<AuthoredInteriorPlacementPose>();
            riskLabel = ResolveCurrentRiskLabel();
            targetCount = 0;

            if (candidates == null || candidates.Count == 0)
                return false;

            var compatible = new List<AuthoredInteriorPlacementPose>(candidates.Count);
            for (int i = 0; i < candidates.Count; i++)
            {
                AuthoredInteriorPlacementPose candidate = candidates[i];
                if (candidate.Tile != null)
                    compatible.Add(candidate);
            }

            if (compatible.Count == 0)
                return false;

            compatible.Sort(CompareAuthoredPoseForDisplay);
            targetCount = RollCompanyStashTargetCount(riskLabel);
            Shuffle(compatible, new System.Random(BuildSelectionSeed("company-stash-authored")));
            int selectedCount = Mathf.Min(targetCount, compatible.Count);
            for (int i = 0; i < selectedCount; i++)
                selected.Add(compatible[i]);
            for (int i = selectedCount; i < compatible.Count; i++)
            {
                AuthoredPlacementRoundReport.RecordResolvedButUnused(
                    compatible[i].Record,
                    "consumer=company-stash reason=risk-count-selection");
            }

            return true;
        }

        private static int RollCompanyStashTargetCount(string riskLabel)
        {
            if (!(CctvModuleConfig.CompanyStashesEnabled?.Value ?? true))
                return 0;

            double oneVaultChance;
            switch (ResolveRiskTier(riskLabel))
            {
                case 'D':
                    oneVaultChance = 0.60;
                    break;
                case 'C':
                    oneVaultChance = 0.50;
                    break;
                case 'B':
                    oneVaultChance = 0.40;
                    break;
                case 'A':
                    oneVaultChance = 0.25;
                    break;
                case 'S':
                    oneVaultChance = 0.10;
                    break;
                default:
                    oneVaultChance = 0.40;
                    break;
            }

            var rng = new System.Random(BuildSelectionSeed("company-stash-count"));
            int rolled = rng.NextDouble() < oneVaultChance ? 1 : 2 + rng.Next(0, 3);
            ResolveCompanyStashCountBounds(riskLabel, out int minimum, out int maximum);
            return Mathf.Clamp(rolled, minimum, maximum);
        }

        private static int ResolveAutomaticCompanyStashTargetCount()
        {
            string riskLabel = ResolveCurrentRiskLabel();
            return RollCompanyStashTargetCount(riskLabel);
        }

        private static void ResolveCompanyStashCountBounds(string riskLabel, out int minimum, out int maximum)
        {
            ConfigEntry<int> minimumEntry;
            ConfigEntry<int> maximumEntry;
            switch (ResolveRiskTier(riskLabel))
            {
                case 'D':
                    minimumEntry = CctvModuleConfig.StashMinimumRiskD;
                    maximumEntry = CctvModuleConfig.StashMaximumRiskD;
                    break;
                case 'C':
                    minimumEntry = CctvModuleConfig.StashMinimumRiskC;
                    maximumEntry = CctvModuleConfig.StashMaximumRiskC;
                    break;
                case 'B':
                    minimumEntry = CctvModuleConfig.StashMinimumRiskB;
                    maximumEntry = CctvModuleConfig.StashMaximumRiskB;
                    break;
                case 'A':
                    minimumEntry = CctvModuleConfig.StashMinimumRiskA;
                    maximumEntry = CctvModuleConfig.StashMaximumRiskA;
                    break;
                case 'S':
                    minimumEntry = CctvModuleConfig.StashMinimumRiskS;
                    maximumEntry = CctvModuleConfig.StashMaximumRiskS;
                    break;
                default:
                    minimumEntry = CctvModuleConfig.StashMinimumUnknownRisk;
                    maximumEntry = CctvModuleConfig.StashMaximumUnknownRisk;
                    break;
            }

            minimum = Mathf.Clamp(minimumEntry?.Value ?? 1, 0, 12);
            maximum = Mathf.Clamp(maximumEntry?.Value ?? 4, 0, 12);
            if (maximum < minimum)
                maximum = minimum;
        }

        private static char ResolveRiskTier(string risk)
        {
            if (string.IsNullOrWhiteSpace(risk))
                return '\0';

            string normalized = risk.Trim().ToUpperInvariant()
                .Replace("RISK", string.Empty)
                .Replace("LEVEL", string.Empty)
                .Replace(":", string.Empty)
                .Trim();
            for (int i = 0; i < normalized.Length; i++)
            {
                char c = normalized[i];
                if (c == 'S' || c == 'A' || c == 'B' || c == 'C' || c == 'D')
                    return c;
            }

            return '\0';
        }

        private static string ResolveCurrentRiskLabel()
        {
            string risk = StartOfRound.Instance?.currentLevel?.riskLevel;
            return string.IsNullOrWhiteSpace(risk) ? "UNKNOWN" : risk.Trim();
        }

        private static FixtureFootprint GetCompanyStashFootprint()
        {
            FixtureFootprint vault = FixtureFootprint.Vault(GetPrefabBackOffset(_vaultPrefab, 0.36f));
            Vector3 size = vault.Size;
            size.y = CompanyStashController.BodyHeight;
            return new FixtureFootprint(
                vault.LocalFront,
                vault.LocalBack,
                vault.LocalUp,
                size,
                vault.BackPlaneOffset,
                vault.BottomOffset,
                vault.FrontClearance,
                vault.InteractionHeight);
        }

        private static bool SpawnVault(Vector3 position, Quaternion rotation, int index, string roomLabel)
        {
            if (!CctvNetworkRole.IsServer() || !(CctvModuleConfig.CompanyStashesEnabled?.Value ?? true) || _vaultPrefab == null)
                return false;

            if (!CctvSupportState.TryGetAssignedStashCode(index, out int assignedCode))
            {
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Cannot spawn Company Stash {index + 1}: no assigned code generated.");
                return false;
            }

            string reservationLabel = $"Company stash {index + 1}";
            if (!FixtureReservationRegistry.TryReserve(
                    reservationLabel,
                    "company-stash-spawn",
                    GetCompanyStashFootprint(),
                    position,
                    rotation,
                    out FixtureReservationHandle reservation,
                    out FixtureReservationConflict conflict))
            {
                CctvModuleConfig.Log?.LogWarning(
                    $"[MoonContracts.CompanyStash] Reservation rejected index={index} room='{roomLabel}' " +
                    conflict.ToDiagnosticString() + ".");
                return false;
            }

            var go = UnityEngine.Object.Instantiate(_vaultPrefab, position, rotation);
            go.transform.SetPositionAndRotation(position, rotation);
            // Do not parent runtime NetworkObjects before spawning. NGO throws
            // SpawnStateException and the support spawn path can abort the round.
            // Keep the object active while spawning so child InteractTrigger NetworkBehaviours
            // are not skipped by NGO as disabled components.
            go.transform.SetPositionAndRotation(position, rotation);

            var stash = go.GetComponent<CompanyStashController>();
            var keypad = go.GetComponentInChildren<CompanyStashKeypadInteractor>(includeInactive: true) ?? go.GetComponent<CompanyStashKeypadInteractor>();
            if (stash == null)
            {
                CctvModuleConfig.Log?.LogWarning("[MoonContracts] Company Stash prefab missing required controller.");
                FixtureReservationRegistry.Release(reservation);
                UnityEngine.Object.Destroy(go);
                return false;
            }

            if (keypad == null)
                keypad = go.AddComponent<CompanyStashKeypadInteractor>();

            string displayName = $"Company Stash {index + 1}";
            stash.InitializeAssignedCode(assignedCode, displayName);
            // The keypad resolves its owner from the parent chain; nothing to wire.
            ActivateInteriorSupportInstanceForNetworkSpawn(go, "Company Stash");
            var netObject = go.GetComponent<NetworkObject>();
            if (netObject == null) netObject = go.AddComponent<NetworkObject>();
            netObject.SynchronizeTransform = true;
            if (!netObject.IsSpawned)
            {
                try
                {
                    netObject.Spawn();
                }
                catch (System.Exception ex)
                {
                    CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Failed to spawn mini vault: {ex.Message}");
                }
            }
            RuntimeInstances.Add(go);
            LogSpawn("Company Stash", roomLabel, position, rotation);
            return true;
        }

        private static void EnsureVaultPrefabRegistered()
        {
            if (_vaultPrefab != null)
                return;

            GameObject bundledStash = LoadBundledFixturePrefab<CompanyStashController>(CompanyStashAssetName);
            if (bundledStash != null)
            {
                if (bundledStash.GetComponentInChildren<CompanyStashKeypadInteractor>(true) == null)
                    bundledStash.AddComponent<CompanyStashKeypadInteractor>();
                _vaultPrefab = bundledStash;
                LogPrefabDiagnostics("Company Stash", _vaultPrefab, "bundled CompanyStash");
            }
        }
    }
}
