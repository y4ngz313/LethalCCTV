using System;
using System.Collections;
using System.Collections.Generic;
using DunGen;
using Y4NGZCompany.Facility.Interior.Placement;
using Y4NGZCompany.Facility.Interior.Placement.Authored;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Mainframe;
namespace Y4NGZCompany.Facility.Interior
{
    internal static partial class InteriorSupportSpawner
    {
        private const float MountSearchDistance = 18f;
        private const string MainframeAssetName = "CCTVMainframeSupport";
        private const string MainframeScreenControllerTypeName = "Y4NGZCompany.ShipSystems.Surveillance.MainframeScreenController";
        private const string MainframeInteractionControllerTypeName = "Y4NGZCompany.ShipSystems.Surveillance.MainframeInteractionController";
        private const string CompanyStashAssetName = "CompanyStash";

        private static bool _spawnAttemptedThisRound;
        private static bool _reportedBudgetedStartupThisRound;
        private static readonly List<GameObject> RuntimeInstances = new List<GameObject>();
        private static GameObject _mainframePrefab;
        private static GameObject _mainframeAlarmOwnerPrefab;
        private static GameObject _vaultPrefab;
        private static Coroutine _spawnCoroutine;
        private static InteriorSupportSpawnRunner _spawnRunner;

        internal static void ResetRunState()
        {
            StopSpawnCoroutine();
            _spawnAttemptedThisRound = false;
            _reportedBudgetedStartupThisRound = false;
            MainframeSpawnDiagnostics.ResetRunState();
            CleanupRuntimeInstances("run reset");
            _exteriorCameraAttemptedThisRound = false;
            Y4NGZCompany.Facility.Cameras.ExteriorEntranceCamera.Cleanup("run reset");
            InteriorPlacementService.ResetRunState();
        }

        internal static void WarmUpRuntimePrefabs()
        {
            try
            {
                EnsureMainframeAlarmOwnerPrefabRegistered();
                EnsureRuntimePrefabsRegistered();
                EnsureVaultPrefabRegistered();
            }
            catch (Exception ex)
            {
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Interior support prefab warm-up failed: {ex.Message}; the support pass registers the prefabs again at landing, after the network starts, so clients may not spawn the mainframe, stash or alarm owner; check the fixture bundle lines above.");
            }
            EnsureExteriorEntranceCameraPrefabRegistered();
            EnsureDroneBayPrefabRegistered();
        }

        internal static void UpdateRuntime()
        {
            MainframeSpawnDiagnostics.UpdateRuntime();
            CommitCameraReservationsIfLanded();
            TrySpawnExteriorEntranceCameraOnce();
            if (_spawnAttemptedThisRound) return;
            if (_spawnCoroutine != null) return;
            var start = StartOfRound.Instance;
            if (start == null) return;
            RoundManager round = RoundManager.Instance;
            if (!IsSupportSpawnReady(start, round)) return;

            StartSpawnForRoundCoroutine();
        }

        /// <summary>The host support pass has settled: it placed its fixtures, found
        /// nothing to place, or failed. The camera reservations queued since the camera pass
        /// are committed before the report opens the facility placement gate, so the registry
        /// holds the supports first and then every camera.</summary>
        private static void CompleteHostFixturePass(string outcome)
        {
            Y4NGZCompany.Facility.Cameras.CameraReservationQueue.Commit(outcome);
            AuthoredPlacementRoundReport.NotifyHostFixturePassComplete();
            Y4NGZCompany.Facility.Cameras.SupportCameraSync.CompleteHostPass();
        }

        /// <summary>Contract fixtures plan from the landing on. A support pass that has
        /// not settled by then (not host-ready yet, still running, or thrown) does not hold
        /// the camera reservations back. A no-op once this round's claims are committed.</summary>
        private static void CommitCameraReservationsIfLanded()
        {
            StartOfRound start = StartOfRound.Instance;
            RoundManager round = RoundManager.Instance;
            if (start != null && start.shipHasLanded && round != null && round.IsServer)
                Y4NGZCompany.Facility.Cameras.CameraReservationQueue.Commit("landed");
        }

        private static bool IsSupportSpawnReady(StartOfRound start, RoundManager round)
        {
            if (start == null || round == null) return false;
            if (start.inShipPhase || start.shipIsLeaving) return false;
            if (!round.IsServer) return false;
            if (!round.bakedNavMesh) return false;
            if (!round.dungeonFinishedGeneratingForAllPlayers) return false;
            return IsCurrentDungeonReady();
        }

        private static bool IsCurrentDungeonReady()
        {
            Dungeon dungeon = RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
            return dungeon?.AllTiles != null && dungeon.AllTiles.Count > 0;
        }

        private static void StartSpawnForRoundCoroutine()
        {
            InteriorSupportSpawnRunner runner = EnsureSpawnRunner();
            if (runner == null)
                return;

            _spawnAttemptedThisRound = true;
            if (!_reportedBudgetedStartupThisRound)
            {
                _reportedBudgetedStartupThisRound = true;
                CctvModuleConfig.Log?.LogDebug(
                    $"[MoonContracts.Perf] Interior support spawn is deferring its synchronous coroutine startup " +
                    $"out of UpdateRuntime and enforcing a {SpawnFrameBudgetMilliseconds:0.00}ms frame budget between startup steps.");
            }
            _spawnCoroutine = runner.StartCoroutine(SpawnForRoundCoroutine());
        }

        private static IEnumerator SpawnForRoundCoroutine()
        {
            var result = new SpawnRoundResult();
            var perf = new SpawnBudgetContext();
            IEnumerator routine = SpawnForRoundRoutine(result, perf);
            while (true)
            {
                bool moved;
                try
                {
                    moved = routine.MoveNext();
                }
                catch (Exception ex)
                {
                    result.Succeeded = false;
                    CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Interior support auto-spawn coroutine failed: {ex.Message}");
                    break;
                }

                if (!moved)
                    break;

                yield return routine.Current;
                // Every nested yield resumes here; restart so the suspended frame gap is not billed to this frame's budget.
                perf.Frame.Restart();
            }

            perf.Total.Stop();
            _spawnCoroutine = null;
            LogSupportSpawnPerf(perf, result);
            if (result.Succeeded)
                CctvModuleConfig.Log?.LogInfo($"[MoonContracts] Interior support auto-spawn placed fixtures in {result.RoomsUsed} room(s); {result.FixturesSpawned} fixture(s) total.");
            CompleteHostFixturePass(result.Succeeded ? "support-complete" : "support-failed");
        }

        private static InteriorSupportSpawnRunner EnsureSpawnRunner()
        {
            if (_spawnRunner != null)
                return _spawnRunner;

            GameObject host = RoundManager.Instance != null ? RoundManager.Instance.gameObject : null;
            if (host == null)
                return null;

            _spawnRunner = host.GetComponent<InteriorSupportSpawnRunner>();
            if (_spawnRunner == null)
                _spawnRunner = host.AddComponent<InteriorSupportSpawnRunner>();
            return _spawnRunner;
        }

        private static void StopSpawnCoroutine()
        {
            if (_spawnCoroutine == null)
                return;

            if (_spawnRunner != null)
                _spawnRunner.StopCoroutine(_spawnCoroutine);

            _spawnCoroutine = null;
        }

        private sealed class InteriorSupportSpawnRunner : MonoBehaviour
        {
        }
    }
}
