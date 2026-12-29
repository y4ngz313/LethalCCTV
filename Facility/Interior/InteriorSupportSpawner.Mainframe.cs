using System;
using System.Collections;
using System.Collections.Generic;
using DunGen;
using Y4NGZCompany.Facility.Interior.Placement;
using Y4NGZCompany.Facility.Interior.Placement.Authored;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCompany.Facility.Security;
namespace Y4NGZCompany.Facility.Interior
{
    internal static partial class InteriorSupportSpawner
    {
        private static bool TryFindExistingMainframe(out MainframeSupport existingMainframe)
        {
            existingMainframe = null;
            if (!(CctvModuleConfig.MainframeEnabled?.Value ?? true))
                return false;

            MainframeSupport active = MainframeSupport.Active;
            if (active != null && active.IsPhysicalMainframe && active.gameObject != null && active.gameObject.activeInHierarchy)
            {
                existingMainframe = active;
                return true;
            }

            MainframeSupport candidate = UnityEngine.Object.FindAnyObjectByType<MainframeSupport>(
                FindObjectsInactive.Exclude);
            if (candidate != null && candidate.IsPhysicalMainframe &&
                candidate.gameObject != null &&
                candidate.gameObject.activeInHierarchy)
            {
                existingMainframe = candidate;
                return true;
            }

            return false;
        }

        internal static void RegisterExistingMainframeBeforePlacementRequests()
        {
            if (!CctvNetworkRole.IsServer() || !(CctvModuleConfig.MainframeEnabled?.Value ?? true))
                return;
            if (!TryFindExistingMainframe(out MainframeSupport existingMainframe))
                return;

            Tile tile = FindCurrentDungeonTileContainingPosition(existingMainframe.transform.position);
            PlacementPose pose = BuildExistingMainframeSupportPose(existingMainframe, tile);
            TryRegisterMainframePlacement(pose, false, null, null);
        }

        private static void RemoveExtraMainframes(MainframeSupport keep)
        {
            if (keep == null)
                return;

            MainframeSupport[] mainframes = UnityEngine.Object.FindObjectsByType<MainframeSupport>(
                FindObjectsInactive.Exclude,
                FindObjectsSortMode.None);
            int removed = 0;
            for (int i = 0; i < mainframes.Length; i++)
            {
                MainframeSupport candidate = mainframes[i];
                if (candidate == null || candidate == keep || candidate.gameObject == null)
                    continue;

                GameObject go = candidate.gameObject;
                RuntimeInstances.Remove(go);
                try
                {
                    NetworkObject netObject = go.GetComponent<NetworkObject>();
                    if (netObject != null && netObject.IsSpawned)
                        netObject.Despawn(true);
                    else
                        UnityEngine.Object.Destroy(go);
                    removed++;
                }
                catch (Exception ex)
                {
                    CctvModuleConfig.Log?.LogWarning($"[MoonContracts.Mainframe] Failed removing duplicate MainframeSupport: {ex.Message}");
                }
            }

            if (removed > 0)
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts.Mainframe] Removed {removed} duplicate MainframeSupport instance(s); keeping '{keep.name}'.");
        }

        private static bool TryRegisterExistingMainframeSupportPose(
            MainframeSupport existingMainframe,
            Tile tile,
            List<PlacementPose> supportPoses,
            HashSet<Tile> usedTiles)
        {
            if (existingMainframe == null || supportPoses == null)
                return false;

            PlacementPose pose = BuildExistingMainframeSupportPose(existingMainframe, tile);
            return TryRegisterMainframePlacement(pose, false, supportPoses, usedTiles);
        }

        private static PlacementPose BuildExistingMainframeSupportPose(MainframeSupport existingMainframe, Tile tile)
        {
            FixtureFootprint footprint = FixtureFootprint.Mainframe(GetPrefabBackOffset(_mainframePrefab, 0.34f));
            Vector3 position = existingMainframe.transform.position;
            Quaternion rotation = existingMainframe.transform.rotation;
            Vector3 forward = ResolveLogicalForward(rotation, footprint);
            Vector3 interactionPoint = position
                + forward * Mathf.Max(0.65f, footprint.FrontClearance * 0.55f)
                + Vector3.up * footprint.InteractionHeight;
            List<Vector3> entrances = InteriorAnchorService.GetInteriorEntrancePositions();
            float path = InteriorAnchorService.EstimateNearestPathDistance(entrances, position);

            return new PlacementPose(
                position,
                rotation,
                forward,
                interactionPoint,
                tile,
                "existing-mainframe",
                30000f,
                path,
                forward);
        }

        private static bool TryRegisterMainframePlacement(
            PlacementPose placementPose,
            bool spawnFixture,
            List<PlacementPose> supportPoses,
            HashSet<Tile> usedTiles)
        {
            if (!CctvNetworkRole.IsServer() || !(CctvModuleConfig.MainframeEnabled?.Value ?? true))
                return false;

            FixtureFootprint footprint = FixtureFootprint.Mainframe(GetPrefabBackOffset(_mainframePrefab, 0.34f));
            const string label = "Company mainframe";
            string source = string.IsNullOrWhiteSpace(placementPose.Source)
                ? "unknown-mainframe-source"
                : placementPose.Source;

            if (!FixtureReservationRegistry.TryReserve(
                    label,
                    source,
                    footprint,
                    placementPose.Position,
                    placementPose.Rotation,
                    out FixtureReservationHandle reservation,
                    out FixtureReservationConflict conflict))
            {
                CctvModuleConfig.Log?.LogWarning(
                    $"[MoonContracts.Mainframe] Reservation rejected source='{source}' {conflict.ToDiagnosticString()}.");
                return false;
            }

            bool spawnSucceeded = !spawnFixture;
            if (spawnFixture)
            {
                try
                {
                    spawnSucceeded = SpawnFixture(
                        _mainframePrefab,
                        placementPose.Position,
                        placementPose.Rotation,
                        "Mainframe",
                        placementPose.TileName);
                }
                catch (Exception ex)
                {
                    CctvModuleConfig.Log?.LogWarning(
                        $"[MoonContracts.Mainframe] Spawn operation aborted source='{source}' tile='{placementPose.TileName}': {ex.Message}");
                }
            }

            if (!spawnSucceeded)
            {
                FixtureReservationRegistry.Release(reservation);
                if (_mainframePrefab != null || Y4NGZCore.Diagnostics.LogGate.Once("LethalCCTV.Mainframe.releasedWithoutPrefab")) CctvModuleConfig.Log?.LogWarning(
                    $"[MoonContracts.Mainframe] Released reservation after spawn failure source='{source}' tile='{placementPose.TileName}'.");
                return false;
            }

            supportPoses?.Add(placementPose);
            if (placementPose.Tile != null)
                usedTiles?.Add(placementPose.Tile);
            return true;
        }

        /// <summary>The authored-mainframe spawn as a budgeted routine: it yields between
        /// rejected candidates when <paramref name="shouldYield"/> reports the frame budget spent.
        /// Validation and
        /// the spawn of the selected candidate still run in one frame, so the pose it validated
        /// is the pose it reserves. <paramref name="onSpawned"/> receives the tile only on success.</summary>
        private static IEnumerator TrySpawnAuthoredMainframeBudgeted(
            List<PlacementPose> supportPoses,
            HashSet<Tile> usedTiles,
            Func<bool> shouldYield,
            Action<Tile> onSpawned)
        {
            var request = FixtureRequest(mainframe: true, authored: true);

            bool selectedCanonical = false;
            AuthoredInteriorPlacementPose canonicalPose = default;
            PlacementPose placementPose = default;
            PlayerRouteResult route = default;
            IEnumerator select = SelectViableAuthoredMainframeBudgeted(request, shouldYield, (pose, supportPose, selectedRoute) =>
            {
                selectedCanonical = true;
                canonicalPose = pose;
                placementPose = supportPose;
                route = selectedRoute;
            });
            while (select.MoveNext())
                yield return select.Current;

            if (!selectedCanonical)
                yield break;

            Tile tile = canonicalPose.Tile;
            Vector3 worldPosition = canonicalPose.WorldPosition;
            Quaternion worldRotation = canonicalPose.WorldRotation;
            Vector3 local = canonicalPose.Record != null ? canonicalPose.Record.tileLocalPosition : Vector3.zero;
            string source = string.IsNullOrWhiteSpace(canonicalPose.Source) ? "canonical-authored" : canonicalPose.Source;

            if (tile == null)
                yield break;

            placementPose = TagMainframeSupportPose(placementPose, "authored-mainframe-");
            if (!TryRegisterMainframePlacement(placementPose, true, supportPoses, usedTiles))
            {
                AuthoredPlacementRoundReport.RecordResolvedButUnused(
                    canonicalPose.Record,
                    "consumer=mainframe reason=reservation-or-spawn-failed");
                yield break;
            }

            AuthoredPlacementRoundReport.RecordSpawned(canonicalPose.Record);
            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.Mainframe] AUTHORED_SPAWN tile='{tile.name}' world=({worldPosition.x:F2},{worldPosition.y:F2},{worldPosition.z:F2}) local=({local.x:F2},{local.y:F2},{local.z:F2}) yaw={worldRotation.eulerAngles.y:F1} source={source} {route.Describe()}.");

            onSpawned?.Invoke(tile);
        }

        private static PlacementPose WithSupportPoseSource(PlacementPose pose, string source)
        {
            return new PlacementPose(
                pose.Position,
                pose.Rotation,
                pose.WallNormal,
                pose.InteractionPoint,
                pose.Tile,
                source,
                pose.Score,
                pose.EntrancePathDistance,
                pose.Forward);
        }

        private static PlacementPose TagMainframeSupportPose(PlacementPose pose, string prefix)
        {
            string source = string.IsNullOrWhiteSpace(pose.Source) ? "unknown" : pose.Source.Trim();
            if (source.IndexOf("mainframe", StringComparison.OrdinalIgnoreCase) < 0)
                source = prefix + source;
            return WithSupportPoseSource(pose, source);
        }

        private static IEnumerator SelectViableAuthoredMainframeBudgeted(
            InteriorPlacementRequest request,
            Func<bool> shouldYield,
            Action<AuthoredInteriorPlacementPose, PlacementPose, PlayerRouteResult> onSelected)
        {
            if (!AuthoredInteriorPlacementStore.TryResolvePoses(AuthoredInteriorPlacementKinds.Mainframe, out List<AuthoredInteriorPlacementPose> candidates)
                || candidates == null
                || candidates.Count == 0)
            {
                yield break;
            }

            var compatible = new List<AuthoredInteriorPlacementPose>(candidates.Count);
            for (int i = 0; i < candidates.Count; i++)
            {
                AuthoredInteriorPlacementPose candidate = candidates[i];
                if (candidate.Tile != null)
                    compatible.Add(candidate);
            }

            if (compatible.Count == 0)
                yield break;

            // Every authored pose must show a player route, which never starts at an unvalidated anchor.
            InteriorAnchorService.ReresolveProvisionalEntranceAnchors();
            Shuffle(compatible, new System.Random(BuildSelectionSeed("mainframe")));
            for (int i = 0; i < compatible.Count; i++)
            {
                AuthoredInteriorPlacementPose candidate = compatible[i];
                string source = string.IsNullOrWhiteSpace(candidate.Source) ? "canonical-authored" : candidate.Source;
                if (!ValidateAuthoredPlacementPose(
                        request,
                        candidate.Tile,
                        candidate.WorldPosition,
                        candidate.WorldRotation,
                        "Mainframe",
                        source,
                        25000f,
                        out PlacementPose candidatePose,
                        out PlayerRouteResult route,
                        candidate.Record))
                {
                    if (shouldYield != null && shouldYield())
                        yield return null;
                    continue;
                }

                for (int unusedIndex = i + 1; unusedIndex < compatible.Count; unusedIndex++)
                {
                    AuthoredPlacementRoundReport.RecordResolvedButUnused(
                        compatible[unusedIndex].Record,
                        "consumer=mainframe reason=seed-selection");
                }
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts.Mainframe] Selected authored mainframe id='{candidate.Record?.objectId ?? "<unknown>"}' from compatible={compatible.Count}.");
                onSelected(candidate, candidatePose, route);
                yield break;
            }
        }

        private static bool HasAuthoredMainframeRecordsForCurrentFlow()
        {
            IReadOnlyList<AuthoredInteriorPlacementRecord> records =
                AuthoredInteriorPlacementStore.GetRecordsForFlow(AuthoredInteriorPlacementKinds.Mainframe, ResolveCurrentDungeonFlowName());
            return records != null && records.Count > 0;
        }

        private static GameObject _alarmOwnerPrefabContainer;

        private static GameObject EnsureAlarmOwnerPrefabContainer()
        {
            if (_alarmOwnerPrefabContainer != null)
                return _alarmOwnerPrefabContainer;

            _alarmOwnerPrefabContainer = new GameObject("LethalCCTV_MainframeAlarmOwnerPrefabContainer");
            _alarmOwnerPrefabContainer.hideFlags = HideFlags.HideAndDontSave;
            _alarmOwnerPrefabContainer.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(_alarmOwnerPrefabContainer);
            return _alarmOwnerPrefabContainer;
        }

        private static GameObject BuildAlarmOwnerPrefab()
        {
            // Keep activeSelf == true and HideFlags.None under a persistent inactive DontDestroyOnLoad
            // container (mirroring CCTVStickyNoteItem.EnsurePrefabContainer and SecurityDroneAssets):
            // the template stays dormant while every Instantiate — including client-side NGO replication —
            // produces an immediately active clone whose MainframeSupport runs OnNetworkSpawn.
            var prefab = new GameObject("MoonContracts_MainframeAlarmOwnerPrefab");
            prefab.transform.SetParent(EnsureAlarmOwnerPrefabContainer().transform, false);
            prefab.hideFlags = HideFlags.None;
            NetworkObject netObject = prefab.AddComponent<NetworkObject>();
            netObject.SynchronizeTransform = false;
            prefab.AddComponent<MainframeSupport>().ConfigureAsAlarmOwner();
            CctvFixtureAssets.AssignStableNetworkHash(netObject, "InteriorSupport", prefab.name);
            return prefab;
        }

        private static void EnsureMainframeAlarmOwnerPrefabRegistered()
        {
            if (_mainframeAlarmOwnerPrefab != null)
                return;

            GameObject prefab = BuildAlarmOwnerPrefab();
            RegisterRuntimePrefab(prefab);
            _mainframeAlarmOwnerPrefab = prefab;
        }

        private static bool TrySpawnMainframeAlarmOwner()
        {
            if (!CctvNetworkRole.IsServer())
                return false;

            EnsureMainframeAlarmOwnerPrefabRegistered();
            GameObject owner = null;
            try
            {
                owner = UnityEngine.Object.Instantiate(_mainframeAlarmOwnerPrefab);
                owner.hideFlags = HideFlags.None;
                if (!owner.activeSelf)
                    owner.SetActive(true);
                NetworkObject netObject = owner.GetComponent<NetworkObject>();
                netObject.Spawn();
                if (!netObject.IsSpawned)
                    throw new InvalidOperationException("NetworkObject did not enter the spawned state.");

                // Lifecycle tracking only: no physical fixture count, support pose,
                // placement reservation, camera promotion or navmesh work.
                RuntimeInstances.Add(owner);
                return true;
            }
            catch (Exception ex)
            {
                if (owner != null)
                    UnityEngine.Object.Destroy(owner);
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Failed to spawn mainframe alarm owner: {ex.Message}");
                return false;
            }
        }

        // The round's security roll, once the pass knows how many stashes it really
        // spawned. The profile replicates through a MainframeSupport, so a pass that ends
        // without one (physical mainframe off or failed to place) spawns the hidden alarm owner.
        private static void RollSecurityProfile(int spawnedStashes, bool stashesEnabled)
        {
            if (MainframeSupport.Active == null)
            {
                bool spawned = TrySpawnMainframeAlarmOwner();
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts.CctvSecurity] SECURITY_CARRIER no mainframe after the support pass; hidden alarm owner spawned={(spawned ? "true" : "false")}.");
            }

            SecurityTripDirector.RollProfileServer(spawnedStashes, stashesEnabled);
        }
    }
}
