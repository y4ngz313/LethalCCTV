using System.Collections;
using System.Collections.Generic;
using DunGen;
using Y4NGZCompany.Facility.Interior.Placement;
using Y4NGZCompany.Facility.Interior.Placement.Authored;
using UnityEngine;
using Stopwatch = System.Diagnostics.Stopwatch;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCompany.Facility.Security;
using Y4NGZCompany.Facility.Security.Drone;
namespace Y4NGZCompany.Facility.Interior
{
    internal static partial class InteriorSupportSpawner
    {
        private static void ReportDisabledSupportRecords(bool mainframeEnabled, bool stashesEnabled)
        {
            if (!mainframeEnabled)
                MarkResolvedKindUnused(AuthoredInteriorPlacementKinds.Mainframe, "consumer=mainframe reason=disabled");
            if (!stashesEnabled)
                MarkResolvedKindUnused(AuthoredInteriorPlacementKinds.Vault, "consumer=company-stash reason=disabled");
        }

        private static void MarkResolvedKindUnused(string objectKind, string reason)
        {
            if (!AuthoredInteriorPlacementStore.TryResolvePoses(objectKind, out List<AuthoredInteriorPlacementPose> poses) ||
                poses == null)
            {
                return;
            }

            for (int i = 0; i < poses.Count; i++)
                AuthoredPlacementRoundReport.RecordResolvedButUnused(poses[i].Record, reason);
        }

        private static IEnumerator SpawnForRoundRoutine(SpawnRoundResult result, SpawnBudgetContext perf)
        {
            int roomsUsed = 0;
            int fixturesSpawned = 0;

            // Unity advances a coroutine synchronously through its first yield, so the first yield
            // sits before all startup discovery and UpdateRuntime never inherits the one-shot burst.
            yield return YieldNextFrame(perf);
            if (!CctvNetworkRole.IsServer())
                yield break;

            bool mainframeEnabled = CctvModuleConfig.MainframeEnabled?.Value ?? true;
            bool stashesEnabled = CctvModuleConfig.CompanyStashesEnabled?.Value ?? true;

            long startupStep = Stopwatch.GetTimestamp();
            CleanupRuntimeInstances("pre-spawn");
            RecordStartupStep(perf, "CleanupRuntimeInstances", startupStep);
            if (ShouldYieldFrame(perf))
                yield return null;

            startupStep = Stopwatch.GetTimestamp();
            CctvSupportState.EnsureInitialized();
            ReportDisabledSupportRecords(mainframeEnabled, stashesEnabled);
            if (!stashesEnabled)
                CctvSupportState.ConfigureStashCodesForRound(0);
            if (!mainframeEnabled && !TrySpawnMainframeAlarmOwner())
            {
                RollSecurityProfile(0, stashesEnabled);
                yield break;
            }
            if (!mainframeEnabled && !stashesEnabled)
            {
                RollSecurityProfile(0, stashesEnabled);
                // Bays need neither fixture; with no support poses every candidate clears the support distance.
                var bayOnlyStats = new DroneBayPassStats();
                IEnumerator bayOnlyRoutine = SpawnDroneBaysRoutine(new List<PlacementPose>(0), () => ShouldYieldFrame(perf), bayOnlyStats);
                while (bayOnlyRoutine.MoveNext())
                    yield return bayOnlyRoutine.Current;
                fixturesSpawned += bayOnlyStats.Placed;
                result.FixturesSpawned = fixturesSpawned;
                result.Succeeded = true;
                yield break;
            }
            if (mainframeEnabled)
                EnsureRuntimePrefabsRegistered();
            RecordStartupStep(perf, "EnsureRuntimeStateAndPrefabs", startupStep);
            if (ShouldYieldFrame(perf))
                yield return null;

            var supportPoses = new List<PlacementPose>(4);
            var usedTiles = new HashSet<Tile>();
            var occupiedStashTiles = new HashSet<Tile>();
            startupStep = Stopwatch.GetTimestamp();
            Tile mansionMainframeTile = mainframeEnabled ? FindCurrentDungeonTileByName("garagetileclone") : null;
            RecordStartupStep(perf, "FindMansionMainframeTile", startupStep);
            if (mansionMainframeTile != null)
            {
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts] Mansion authored support tile: mainframe='{FormatTileName(mansionMainframeTile)}'.");
            }
            if (ShouldYieldFrame(perf))
                yield return null;

            Tile spawnedMainframeTile = null;
            startupStep = Stopwatch.GetTimestamp();
            MainframeSupport existingMainframe = null;
            bool hasExistingMainframe = mainframeEnabled && TryFindExistingMainframe(out existingMainframe);
            if (hasExistingMainframe)
            {
                RemoveExtraMainframes(existingMainframe);
                spawnedMainframeTile = FindCurrentDungeonTileContainingPosition(existingMainframe.transform.position);
                TryRegisterExistingMainframeSupportPose(existingMainframe, spawnedMainframeTile, supportPoses, usedTiles);
                CctvModuleConfig.Log?.LogInfo("[MoonContracts.Mainframe] Mainframe spawn skipped because one already exists.");
                MainframeSpawnDiagnostics.ScheduleLiveInstanceDump(existingMainframe.gameObject, "mainframe-already-exists");
            }
            RecordStartupStep(perf, "DiscoverExistingMainframe", startupStep);

            if (ShouldYieldFrame(perf))
                yield return null;

            bool configuredStashCodes = false;
            int desiredStashCount = 0;
            int spawnedAuthoredVaults = 0;
            bool hadAuthoredVaultRecords = false;
            if (stashesEnabled && AuthoredInteriorPlacementStore.TryResolvePoses(AuthoredInteriorPlacementKinds.Vault, out List<AuthoredInteriorPlacementPose> authoredVaults)
                && TrySelectCompanyStashes(authoredVaults, out List<AuthoredInteriorPlacementPose> selectedVaults, out int targetVaultCount, out string riskLabel))
            {
                hadAuthoredVaultRecords = true;
                desiredStashCount = targetVaultCount;
                EnsureVaultPrefabRegistered();
                CctvSupportState.ConfigureStashCodesForRound(desiredStashCount);
                configuredStashCodes = true;
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts] Company Stash selection risk='{riskLabel}' target={targetVaultCount} compatible={authoredVaults.Count} selected={selectedVaults.Count} desired={desiredStashCount}.");

                var authoredVaultRequest = new InteriorPlacementRequest
                {
                    Role = InteriorPlacementRole.VaultWallOrFloorSafe,
                    Footprint = GetCompanyStashFootprint(),
                    MinEntranceDistance = 28f,
                    AllowEntranceRoom = false,
                    PreferImportantRoom = true,
                    RequireImportantRoomWhenReviewed = false,
                    DisallowHallway = true,
                    RequireWallContact = true,
                    RequireFloorContact = true,
                    RequireBodyClearance = true,
                    RequireReachableInteractionPoint = true,
                    DebugLabel = "AuthoredVault"
                };

                int authoredIndex = 0;
                for (; authoredIndex < selectedVaults.Count && spawnedAuthoredVaults < desiredStashCount; authoredIndex++)
                {
                    AuthoredInteriorPlacementPose vaultPose = selectedVaults[authoredIndex];
                    if (vaultPose.Tile == null)
                    {
                        AuthoredPlacementRoundReport.RecordResolvedButUnused(vaultPose.Record, "consumer=company-stash reason=resolved-tile-null");
                        continue;
                    }

                    if (occupiedStashTiles.Contains(vaultPose.Tile))
                    {
                        AuthoredPlacementRoundReport.RecordResolvedButUnused(vaultPose.Record, "consumer=company-stash reason=duplicate-tile");
                        CctvModuleConfig.Log?.LogWarning(
                            $"[MoonContracts.CompanyStash] Skipped authored Company Stash id='{vaultPose.Record?.objectId ?? "<unknown>"}' tile='{vaultPose.Tile.name}' because another stash already uses that tile.");
                        continue;
                    }

                    string source = string.IsNullOrWhiteSpace(vaultPose.Source) ? "authored-company-stash" : vaultPose.Source;
                    if (!ValidateAuthoredPlacementPose(
                            authoredVaultRequest,
                            vaultPose.Tile,
                            vaultPose.WorldPosition,
                            vaultPose.WorldRotation,
                            "Company Stash",
                            source,
                            20000f,
                            out PlacementPose supportPose,
                            out _,
                            vaultPose.Record))
                    {
                        if (ShouldYieldFrame(perf))
                            yield return null;
                        continue;
                    }

                    if (SpawnVault(supportPose.Position, supportPose.Rotation, spawnedAuthoredVaults, vaultPose.Tile.name))
                    {
                        AuthoredPlacementRoundReport.RecordSpawned(vaultPose.Record);
                        fixturesSpawned++;
                        spawnedAuthoredVaults++;
                        supportPoses.Add(supportPose);
                        usedTiles.Add(vaultPose.Tile);
                        occupiedStashTiles.Add(vaultPose.Tile);
                        // Yield only when the frame budget is spent, not after every fixture.
                        if (ShouldYieldFrame(perf))
                            yield return null;
                    }
                    else
                    {
                        AuthoredPlacementRoundReport.RecordResolvedButUnused(vaultPose.Record, "consumer=company-stash reason=spawn-failed");
                        if (ShouldYieldFrame(perf))
                            yield return null;
                    }
                }

                for (; authoredIndex < selectedVaults.Count; authoredIndex++)
                {
                    AuthoredPlacementRoundReport.RecordResolvedButUnused(
                        selectedVaults[authoredIndex].Record,
                        "consumer=company-stash reason=round-cap");
                }
            }

            bool spawnedAuthoredMainframe = false;
            if (mainframeEnabled && !hasExistingMainframe)
            {
                Tile authoredMainframeTile = null;
                IEnumerator authoredMainframe = TrySpawnAuthoredMainframeBudgeted(
                    supportPoses, usedTiles, () => ShouldYieldFrame(perf), spawned => authoredMainframeTile = spawned);
                while (authoredMainframe.MoveNext())
                    yield return authoredMainframe.Current;
                spawnedMainframeTile = authoredMainframeTile;
                spawnedAuthoredMainframe = authoredMainframeTile != null;
                if (spawnedAuthoredMainframe)
                {
                    fixturesSpawned++;
                    if (ShouldYieldFrame(perf))
                        yield return null;
                }
            }

            if (mainframeEnabled && !hasExistingMainframe && !spawnedAuthoredMainframe && HasAuthoredMainframeRecordsForCurrentFlow())
            {
                CctvModuleConfig.Log?.LogWarning("[MoonContracts.Mainframe] Authored mainframe records exist for this flow, but none resolved on generated tiles; continuing to reviewed/automatic fallback.");
            }

            float mainframeBackOffset = mainframeEnabled ? GetPrefabBackOffset(_mainframePrefab, 0.34f) : 0f;
            var mainframeRequest = mainframeEnabled ? new InteriorPlacementRequest
            {
                Role = InteriorPlacementRole.MainframeStandingBackToWall,
                Footprint = FixtureFootprint.Mainframe(mainframeBackOffset),
                PreferredTile = mansionMainframeTile,
                ForcePreferredTile = false,
                MinEntranceDistance = 36f,
                AllowEntranceRoom = false,
                PreferImportantRoom = true,
                RequireImportantRoomWhenReviewed = false,
                DisallowHallway = true,
                HardDisallowHallway = true,
                RequireWallContact = true,
                RequireStructuralWallPatch = true,
                RequireDoorwayApproachPath = true,
                PreferDeadEndRoom = true,
                RequireFloorContact = true,
                RequireBodyClearance = true,
                RequireReachableInteractionPoint = true,
                RequirePlayerRoute = true,
                DebugLabel = "Mainframe"
            } : null;

            if (mainframeEnabled && !hasExistingMainframe && !spawnedAuthoredMainframe)
            {
                // TryPreparePlan runs as one unsplittable unit on the plan's first MoveNext; start it on a fresh frame when this resume already spent the budget.
                if (ShouldYieldFrame(perf))
                    yield return null;
                InteriorPlacementPlan mainframePlan = null;
                bool mainframePlanBuilt = false;
                IEnumerator buildMainframe = InteriorPlacementService.TryBuildPlanBudgeted(mainframeRequest, (ok, plan) =>
                {
                    mainframePlanBuilt = ok;
                    mainframePlan = plan;
                }, () => ShouldYieldFrame(perf));
                while (buildMainframe.MoveNext())
                    yield return buildMainframe.Current;

                if (mainframePlanBuilt && mainframePlan != null)
                {
                    PlacementPose mainframePose = mainframePlan.Pose;
                    mainframePose = TagMainframeSupportPose(mainframePose, "automatic-mainframe-");

                    if (TryRegisterMainframePlacement(mainframePose, true, supportPoses, usedTiles))
                    {
                        fixturesSpawned++;
                        spawnedMainframeTile = mainframePose.Tile;
                        if (ShouldYieldFrame(perf))
                            yield return null;
                    }
                }
            }

            if (stashesEnabled && !configuredStashCodes)
            {
                desiredStashCount = ResolveAutomaticCompanyStashTargetCount();
                EnsureVaultPrefabRegistered();
                CctvSupportState.ConfigureStashCodesForRound(desiredStashCount);
                configuredStashCodes = true;
            }

            var automaticStashExcludedTiles = new HashSet<Tile>();
            if (spawnedMainframeTile != null)
                automaticStashExcludedTiles.Add(spawnedMainframeTile);
            foreach (Tile tile in occupiedStashTiles)
            {
                if (tile != null)
                    automaticStashExcludedTiles.Add(tile);
            }

            int automaticStashTargetCount = Mathf.Max(0, desiredStashCount - spawnedAuthoredVaults);
            if (hadAuthoredVaultRecords && spawnedAuthoredVaults < desiredStashCount)
            {
                CctvModuleConfig.Log?.LogWarning(
                    $"[MoonContracts.CompanyStash] Authored stashes spawned {spawnedAuthoredVaults}/{desiredStashCount}; filling {automaticStashTargetCount} missing stash(es) with automatic fallback.");
            }

            int spawnedTotalVaults = spawnedAuthoredVaults;
            for (int automaticIndex = 0; automaticIndex < automaticStashTargetCount; automaticIndex++)
            {
                int vaultIndex = spawnedTotalVaults;
                var vaultRequest = new InteriorPlacementRequest
                {
                    Role = InteriorPlacementRole.VaultWallOrFloorSafe,
                    Footprint = GetCompanyStashFootprint(),
                    PreferredTile = null,
                    MustDifferFromTile = spawnedMainframeTile,
                    ExcludedTiles = automaticStashExcludedTiles,
                    MinEntranceDistance = 28f,
                    AllowEntranceRoom = false,
                    PreferImportantRoom = true,
                    RequireImportantRoomWhenReviewed = false,
                    DisallowHallway = true,
                    HardDisallowHallway = true,
                    PreferDeadEndRoom = true,
                    RequireWallContact = true,
                    RequireStructuralWallPatch = true,
                    RequireDoorwayApproachPath = true,
                    RequireFloorContact = true,
                    RequireBodyClearance = true,
                    RequireReachableInteractionPoint = true,
                    RequirePlayerRoute = true,
                    VariantIndex = vaultIndex + 1,
                    DebugLabel = $"Vault{vaultIndex + 1}"
                };

                InteriorPlacementPlan vaultPlan = null;
                bool vaultPlanBuilt = false;
                IEnumerator buildVault = InteriorPlacementService.TryBuildPlanBudgeted(vaultRequest, (ok, plan) =>
                {
                    vaultPlanBuilt = ok;
                    vaultPlan = plan;
                }, () => ShouldYieldFrame(perf));
                while (buildVault.MoveNext())
                    yield return buildVault.Current;

                if (vaultPlanBuilt && vaultPlan != null)
                {
                    if (SpawnVault(vaultPlan.Pose.Position, vaultPlan.Pose.Rotation, vaultIndex, vaultPlan.Pose.TileName))
                    {
                        fixturesSpawned++;
                        spawnedTotalVaults++;
                        supportPoses.Add(vaultPlan.Pose);
                        if (vaultPlan.Pose.Tile != null)
                        {
                            usedTiles.Add(vaultPlan.Pose.Tile);
                            automaticStashExcludedTiles.Add(vaultPlan.Pose.Tile);
                        }
                    }
                    else
                    {
                        if (_vaultPrefab != null || Y4NGZCore.Diagnostics.LogGate.Once("LethalCCTV.CompanyStash.spawnFailedWithoutPrefab")) CctvModuleConfig.Log?.LogWarning(
                            $"[MoonContracts.CompanyStash] Automatic fallback plan produced tile='{vaultPlan.Pose.TileName}' but spawn failed for stashIndex={vaultIndex}.");
                    }
                }
                else
                {
                    CctvModuleConfig.Log?.LogWarning(
                        $"[MoonContracts.CompanyStash] Automatic fallback failed to build plan for stashIndex={vaultIndex}.");
                }

                if (ShouldYieldFrame(perf))
                    yield return null;
            }

            if (configuredStashCodes && spawnedTotalVaults != desiredStashCount)
            {
                CctvSupportState.FinalizeStashCodesForSpawnedCount(spawnedTotalVaults);
                CctvModuleConfig.Log?.LogWarning(
                    $"[MoonContracts.CompanyStash] Adjusted configured stash codes to spawned count {spawnedTotalVaults}/{desiredStashCount}.");
            }

            RollSecurityProfile(spawnedTotalVaults, stashesEnabled);

            roomsUsed = usedTiles.Count;
            var droneBayStats = new DroneBayPassStats();
            IEnumerator droneBayRoutine = SpawnDroneBaysRoutine(supportPoses, () => ShouldYieldFrame(perf), droneBayStats);
            while (droneBayRoutine.MoveNext())
                yield return droneBayRoutine.Current;
            fixturesSpawned += droneBayStats.Placed;
            bool automaticMainframeCovered = true;
            IEnumerator cameraRoutine = EnsureCamerasCoverSupportPosesBudgeted(supportPoses, perf, result, covered => automaticMainframeCovered = covered);
            while (cameraRoutine.MoveNext())
                yield return cameraRoutine.Current;
            if (!automaticMainframeCovered)
                LogMainframeCoverageUnconfirmed();

            result.RoomsUsed = roomsUsed;
            result.FixturesSpawned = fixturesSpawned;
            result.Succeeded = roomsUsed > 0;
        }
    }
}
