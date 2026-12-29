using System;
using System.Collections.Generic;
using System.Text;
using DunGen;
using UnityEngine;
using Y4NGZCompany.Facility.Cameras.Placement;
using Y4NGZCompany.ShipSystems.Surveillance;
using Y4NGZCompany.Facility.Interior.Placement.Authored;
using Y4NGZCompany.Bootstrap;
using Stopwatch = System.Diagnostics.Stopwatch;

namespace Y4NGZCompany.Facility.Cameras
{
    public sealed partial class DungeonCameraSpawner
    {
        private readonly LethalCCTVConfig _config;
        private readonly TileExclusionFilter _filter;
        private readonly List<CCTVCamera> _spawnedCameras = new List<CCTVCamera>();

        private RoundManager _subscribedTo;
        private bool _boundsProbeDone;

        // #1283 — per-pass inputs read from the dungeon's SpawnSyncedObject markers
        // (CollectSpawnMarkerInputs), reused across passes. The two prefab lists are scratch
        // space for one marker prefab's components at a time.
        private static readonly List<DungeonEntrancePad> s_markerPads = new List<DungeonEntrancePad>(4);
        private static readonly List<Vector3> s_markerApparatus = new List<Vector3>(1);
        private static readonly List<EntranceTeleport> s_prefabTeleports = new List<EntranceTeleport>(2);
        private static readonly List<LungProp> s_prefabApparatus = new List<LungProp>(1);

        private static bool s_spawnPipelineRunning;

        /// <summary>True from the start of the placement pass until CamerasReady has been raised
        /// and returned. #1516: placement and camera index assignment still complete inside the
        /// dungeon-finished event, but the physical props are then built a budgeted slice per frame
        /// (StepStagedPropPass) and the flag stays set until that staged pass raises CamerasReady.
        /// Anything that snapshots the live CCTVCamera set to derive a free camera index or
        /// registers a supplementary camera (see InteriorSupportCameraInjector) consults this to
        /// avoid racing the pipeline, and CCTVCameraVisual leaves its LateUpdate retry to the
        /// staged pass while it is set.</summary>
        public static bool SpawnPipelineInProgress => s_spawnPipelineRunning;

        // #1516: the staged prop pass. Its queue is _spawnedCameras itself, in camera order from
        // this cursor, so it can never hold a camera the pass did not place; a regenerated or
        // vanished dungeon cancels it and the pending builds go with it. The arming frame is the
        // dungeon-finished event's; the first slice runs on the frame after it. 3 ms is the slice
        // the other round-start passes use (InteriorAlarmSpawner, RadarOverlay prewarm).
        private const double StagedPropFrameBudgetMilliseconds = 3.0;
        private static readonly long StagedPropFrameBudgetTicks =
            (long)(StagedPropFrameBudgetMilliseconds * Stopwatch.Frequency / 1000.0);
        private bool _stagedPropPassPending;
        private int _stagedPropCursor;
        private int _stagedPropArmedFrame;
        private Dungeon _stagedPropDungeon;

        // #1516: one id per camera pass, advanced when a pass starts or a staged one is cancelled.
        // The CamerasReady follow-ups capture it and stop once it moves on, because the next pass
        // refills _spawnedCameras, the list they were handed, with its own holders.
        private int _passGeneration;

        // #1516: stage timers behind the one camera-spawn line, in Stopwatch ticks. The props
        // stage is the sum of its per-frame slices; _placementStartedAt is stamped by
        // RunSpawnPipeline where selection ends and placement begins.
        private long _physicsSyncTicks;
        private long _selectionTicks;
        private long _placementTicks;
        private long _placementStartedAt;
        private long _propTicks;
        private long _propWorstSliceTicks;
        private int _propFrames;
        private long _camerasReadyTicks;

        // MAIN entrance (entranceId == 0) captured during BuildEntranceTileSets:
        // the promotion pass guarantees this tile a camera and the mount pass
        // aims that camera at the entrance door itself.
        private Tile _mainEntranceTile;
        private Vector3 _mainEntrancePadWorld;
        private bool _hasMainEntrancePad;
        // Fire-exit room to the position of its door.
        private readonly Dictionary<Tile, Vector3> _fireExitPads = new Dictionary<Tile, Vector3>();

        // Vanilla apparatus resolved after DunGen finishes. Its room receives a
        // post-cap promotion and its camera aims at the apparatus instead of a generic
        // doorway, making the guarantee useful rather than merely co-located.
        private Tile _apparatusTile;
        private Vector3 _apparatusWorldPosition;
        private bool _hasApparatusTarget;

        private static readonly string[] s_roomNameHints = new[]
        {
            "Room", "Bedroom", "Study", "Cellar", "Storage", "Kitchen",
            "Dining", "Library", "Ballroom", "Office", "Bathroom",
        };

        public DungeonCameraSpawner(LethalCCTVConfig config, TileExclusionFilter filter)
        {
            _config = config;
            _filter = filter;
        }

        public IReadOnlyList<CCTVCamera> SpawnedCameras => _spawnedCameras;
        public event Action<IReadOnlyList<CCTVCamera>> CamerasReady;

        /// <summary>#1516: the current camera pass's id. It changes when a pass starts or a staged
        /// pass is cancelled.</summary>
        internal int PassGeneration => _passGeneration;

        /// <summary>#1516: raised when a camera pass starts or a staged one is cancelled. The
        /// previous pass's CamerasReady follow-ups must stop: its holders are about to go, and the
        /// camera list it was handed is reused by the next pass.</summary>
        internal event Action PassSuperseded;

        public void Subscribe(RoundManager roundManager)
        {
            if (roundManager == null) return;
            if (_subscribedTo == roundManager) return;
            roundManager.OnFinishedGeneratingDungeon += OnDungeonFinished;
            _subscribedTo = roundManager;
        }

        public void Unsubscribe()
        {
            if (_subscribedTo == null) return;
            if (_subscribedTo)
            {
                _subscribedTo.OnFinishedGeneratingDungeon -= OnDungeonFinished;
            }
            _subscribedTo = null;
        }

        // #1283. Raised inside vanilla RoundManager.FinishGeneratingLevel, after the NavMesh
        // bake and before FinishedGeneratingLevelServerRpc: under the loading screen and before
        // "Players finished generating the new floor". Selection, placement, camera index
        // assignment and the host reservations complete inside this call, so their cost lands in
        // the loading freeze instead of a hitch after it. #1516: the physical props are then
        // built a budgeted slice per frame and CamerasReady follows the last one. Nothing may
        // escape: an exception here would skip the ServerRpc and hang the level load for every
        // player.
        private void OnDungeonFinished()
        {
            try
            {
                RunSpawnPipelineSafe();
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogError($"[LethalCCTV] DungeonCameraSpawner dungeon-finished handler threw: {ex}");
            }
        }

        // Runs the synchronous part of the pass and stages its props. An exception inside it is
        // logged once and ends the pass without CamerasReady; the in-progress flag, the perf line
        // and the authored placement report complete either way.
        private void RunSpawnPipelineSafe()
        {
            // #1516: a pass still building the previous dungeon's props is dropped first, so its
            // pending builds never reach this pass, and the previous pass's CamerasReady follow-ups
            // stop; ClearPriorRunIfAny then destroys its cameras, built or not.
            CancelStagedPropPass("regen");
            SupersedePreviousPass();
            ResetStageTimers();

            // #1271: the pass raycasts inside this frame, before a physics step would sync the
            // transforms of objects moved or spawned since the last one.
            long syncStartedAt = Stopwatch.GetTimestamp();
            Physics.SyncTransforms();
            long passStartedAt = Stopwatch.GetTimestamp();
            _physicsSyncTicks = passStartedAt - syncStartedAt;
            s_spawnPipelineRunning = true;
            bool placed = false;
            try
            {
                RunSpawnPipeline();
                placed = true;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log.LogError($"[LethalCCTV] DungeonCameraSpawner threw: {ex}");
            }

            long passEndedAt = Stopwatch.GetTimestamp();
            long placementStartedAt = _placementStartedAt != 0L ? _placementStartedAt : passEndedAt;
            _selectionTicks = placementStartedAt - passStartedAt;
            _placementTicks = passEndedAt - placementStartedAt;

            if (placed)
                BeginStagedPropPass();
            else
                FinishSpawnPass();
        }

        // #1516: stages the props of the cameras this pass placed. With nothing to build (no
        // cameras, or physical visuals off) the pass completes here, inside the event, as before.
        private void BeginStagedPropPass()
        {
            _stagedPropCursor = 0;
            _stagedPropDungeon = ResolveDungeonOrNull();
            if (_stagedPropDungeon == null || !AnyPropBuildPending())
            {
                CompleteSpawnPass();
                return;
            }

            _stagedPropArmedFrame = Time.frameCount;
            _stagedPropPassPending = true;
        }

        private bool AnyPropBuildPending()
        {
            for (int i = 0; i < _spawnedCameras.Count; i++)
            {
                if (CCTVCameraVisual.IsBuildPending(_spawnedCameras[i]))
                    return true;
            }
            return false;
        }

        /// <summary>#1516: one budgeted slice of the staged prop pass. SurveillanceBootstrap's
        /// LateUpdate calls it while <see cref="SpawnPipelineInProgress"/>; the arming frame is
        /// skipped so the dungeon-finished event carries none of the prop work. Props are built in
        /// camera order, at least one per slice, until the next build would cross the budget at
        /// the pass's mean build cost; the slice that builds the last one raises CamerasReady.
        /// Building a prop never touches a camera's index, label, pose or list position. The
        /// pending flag is this continuation's token: every cancel clears it before the pass id
        /// moves on, so a slice only ever runs for the pass that armed it.</summary>
        internal void StepStagedPropPass()
        {
            if (!_stagedPropPassPending || Time.frameCount == _stagedPropArmedFrame) return;

            // A dungeon that went away (scene unload, disconnect) takes its cameras with it.
            Dungeon dungeon = ResolveDungeonOrNull();
            if (dungeon == null || !ReferenceEquals(dungeon, _stagedPropDungeon))
            {
                CancelStagedPropPass("dungeon-changed");
                return;
            }

            long sliceStartedAt = Stopwatch.GetTimestamp();
            long deadline = sliceStartedAt + StagedPropFrameBudgetTicks;
            int count = _spawnedCameras.Count;
            bool builtThisSlice = false;
            while (_stagedPropCursor < count)
            {
                if (builtThisSlice)
                {
                    long now = Stopwatch.GetTimestamp();
                    long meanBuildTicks = (_propTicks + now - sliceStartedAt) / _stagedPropCursor;
                    if (now + meanBuildTicks > deadline) break;
                }

                CCTVCameraVisual.BuildNow(_spawnedCameras[_stagedPropCursor++]);
                builtThisSlice = true;
            }

            long sliceTicks = Stopwatch.GetTimestamp() - sliceStartedAt;
            _propTicks += sliceTicks;
            _propFrames++;
            if (sliceTicks > _propWorstSliceTicks) _propWorstSliceTicks = sliceTicks;

            if (_stagedPropCursor >= count)
                CompleteSpawnPass();
        }

        /// <summary>#1516: drops a staged prop pass that has not raised CamerasReady: a newer
        /// dungeon (regen), a vanished one, the round reset, or the bootstrap going down. Its
        /// unbuilt props are discarded with it (their visuals disabled, so the LateUpdate retry
        /// does not build them all in one frame either), nothing is raised, the in-progress flag
        /// clears and the pass id moves on.</summary>
        internal void CancelStagedPropPass(string reason)
        {
            if (!_stagedPropPassPending) return;

            _stagedPropPassPending = false;
            _stagedPropDungeon = null;
            s_spawnPipelineRunning = false;
            for (int i = _stagedPropCursor; i < _spawnedCameras.Count; i++)
                CCTVCameraVisual.DiscardPendingBuild(_spawnedCameras[i]);
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV.Perf] camera-spawn cancelled reason={reason} cameras={_spawnedCameras.Count} " +
                $"propsDone={_stagedPropCursor} propFrames={_propFrames}");
            SupersedePreviousPass();
        }

        private void SupersedePreviousPass()
        {
            _passGeneration++;
            try
            {
                PassSuperseded?.Invoke();
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogError($"[LethalCCTV] DungeonCameraSpawner PassSuperseded handler threw: {ex}");
            }
        }

        // CamerasReady is raised while SpawnPipelineInProgress is still set; the flag clears once
        // the handlers have returned (or thrown).
        private void CompleteSpawnPass()
        {
            _stagedPropPassPending = false;
            _stagedPropDungeon = null;
            long startedAt = Stopwatch.GetTimestamp();
            try
            {
                CamerasReady?.Invoke(_spawnedCameras);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogError($"[LethalCCTV] DungeonCameraSpawner CamerasReady handler threw: {ex}");
            }
            _camerasReadyTicks = Stopwatch.GetTimestamp() - startedAt;
            FinishSpawnPass();
        }

        private void FinishSpawnPass()
        {
            s_spawnPipelineRunning = false;

            // #716 — one line per round; #1516 splits it by stage. total is the CCTV main-thread
            // work of the pass: the in-event stages, the prop slices over propFrames frames, and
            // the CamerasReady follow-ups that run inside the raise. #1405: Info only above
            // 20 ms; a healthy round is Debug.
            double physicsSync = TicksToMilliseconds(_physicsSyncTicks);
            double selection = TicksToMilliseconds(_selectionTicks);
            double placement = TicksToMilliseconds(_placementTicks);
            double props = TicksToMilliseconds(_propTicks);
            double camerasReady = TicksToMilliseconds(_camerasReadyTicks);
            double totalMilliseconds = physicsSync + selection + placement + props + camerasReady;
            SurveillanceBootstrap.LogAt(
                SurveillanceBootstrap.Log,
                CctvDiagnosticLogPolicy.RoundReceipt(totalMilliseconds),
                $"[LethalCCTV.Perf] camera-spawn total={totalMilliseconds:0.00}ms " +
                $"cameras={_spawnedCameras.Count} mode=load physicsSync={physicsSync:0.00}ms " +
                $"selection={selection:0.00}ms placement={placement:0.00}ms props={props:0.00}ms " +
                $"propFrames={_propFrames} propWorstSlice={TicksToMilliseconds(_propWorstSliceTicks):0.00}ms " +
                $"camerasReady={camerasReady:0.00}ms");
            AuthoredPlacementRoundReport.NotifyCameraPassComplete(
                RoundManager.Instance != null && RoundManager.Instance.IsServer);
        }

        private void ResetStageTimers()
        {
            _physicsSyncTicks = 0L;
            _selectionTicks = 0L;
            _placementTicks = 0L;
            _placementStartedAt = 0L;
            _propTicks = 0L;
            _propWorstSliceTicks = 0L;
            _propFrames = 0;
            _camerasReadyTicks = 0L;
        }

        private static double TicksToMilliseconds(long ticks)
        {
            return ticks * 1000.0 / Stopwatch.Frequency;
        }

        // #1283 — a dungeon-side EntranceTeleport's pad where its spawned prop will hold it.
        // IsMain is entranceId == 0; any other id is a fire exit.
        private readonly struct DungeonEntrancePad
        {
            internal readonly bool IsMain;
            internal readonly Vector3 PadWorld;

            internal DungeonEntrancePad(bool isMain, Vector3 padWorld)
            {
                IsMain = isMain;
                PadWorld = padWorld;
            }
        }

        // #1283. The dungeon-side main entrance (EntranceTeleportA), the fire exits
        // (EntranceTeleportB) and the apparatus are props that RoundManager.SpawnSyncedProps
        // instantiates from the active SpawnSyncedObject markers after this event (clients
        // network-spawn them later still). The markers are DunGen tile children generated from
        // the seed, so the host and every client read the same set here. Each child's world
        // position is where vanilla's Instantiate(spawnPrefab, marker.position, marker.rotation,
        // mapPropsContainer.transform) puts it. The serialized entranceId is enough: SetExitIDs
        // later renumbers fire exits only (1 -> 1..n), and placement only tells 0 from non-zero.
        private static void CollectSpawnMarkerInputs(List<DungeonEntrancePad> pads, List<Vector3> apparatusPositions)
        {
            pads.Clear();
            apparatusPositions.Clear();
            // Vanilla assigns mapPropsContainer in GenerateNewLevelClientRpc, before generation.
            RoundManager round = RoundManager.Instance;
            Vector3 parentScale = round != null && round.mapPropsContainer != null
                ? round.mapPropsContainer.transform.lossyScale
                : Vector3.one;
            SpawnSyncedObject[] markers = UnityEngine.Object.FindObjectsByType<SpawnSyncedObject>(
                FindObjectsSortMode.None);
            for (int i = 0; i < markers.Length; i++)
            {
                GameObject prefab = markers[i].spawnPrefab;
                if (prefab == null) continue;
                Transform prefabRoot = prefab.transform;
                Transform marker = markers[i].transform;
                Matrix4x4 spawned = Matrix4x4.TRS(
                    marker.position, marker.rotation, Vector3.Scale(parentScale, prefabRoot.localScale));

                prefab.GetComponentsInChildren(true, s_prefabTeleports);
                for (int t = 0; t < s_prefabTeleports.Count; t++)
                {
                    EntranceTeleport teleport = s_prefabTeleports[t];
                    if (teleport.isEntranceToBuilding || teleport.entrancePoint == null) continue;
                    pads.Add(new DungeonEntrancePad(
                        teleport.entranceId == 0,
                        spawned.MultiplyPoint3x4(prefabRoot.InverseTransformPoint(teleport.entrancePoint.position))));
                }

                prefab.GetComponentsInChildren(true, s_prefabApparatus);
                for (int a = 0; a < s_prefabApparatus.Count; a++)
                {
                    apparatusPositions.Add(spawned.MultiplyPoint3x4(
                        prefabRoot.InverseTransformPoint(s_prefabApparatus[a].transform.position)));
                }
            }
            s_prefabTeleports.Clear();
            s_prefabApparatus.Clear();
        }

        private static Dungeon ResolveDungeonOrNull()
        {
            RoundManager rm = RoundManager.Instance;
            RuntimeDungeon rtd = rm != null ? rm.dungeonGenerator : null;
            DungeonGenerator gen = rtd != null ? rtd.Generator : null;
            return gen != null ? gen.CurrentDungeon : null;
        }

        private void ClearPriorRunIfAny()
        {
            // Interior cameras are usually scene-unload destroyed before the
            // next roll, so this loop is defensive: explicitly destroy any
            // spawned camera object still alive before resetting the list.
            for (int i = 0; i < _spawnedCameras.Count; i++)
            {
                CCTVCamera camera = _spawnedCameras[i];
                if (camera != null)
                {
                    UnityEngine.Object.Destroy(camera.gameObject);
                }
            }
            _spawnedCameras.Clear();
            CameraPlacementSafety.Clear();
        }

        // 0.0.36 — placement constants live as hardcoded values (not config)
        // so they are identical on host and client by construction, satisfying
        // the "any knob that affects camera count/selection must be synced, or
        // hardcoded" rule. Redundancy suppression affects the kept-camera set.
        //
        // A new candidate is redundant with an already-placed camera iff it is
        // physically close, on (roughly) the same floor, and points in a very
        // similar direction — AND they cover the same room (same tile/component)
        // or are close enough that they would plainly duplicate the view. Two
        // close cameras that look into DIFFERENT rooms/components (e.g. through
        // a shared wall) are NOT redundant and both survive.
        private const float RedundancyDistM = 6.0f;
        private const float RedundancyForwardDot = 0.86f;   // ~31° cone
        private const float RedundancySameFloorYM = 4.0f;
        private const float RedundancyCloseAnywayM = 3.0f;
        // Hard spacing floor, facing-independent: two cameras this close on
        // the same floor read as clutter even when they cover different
        // angles. Promoted picks (entrance/mainframe/objective) bypass it.
        private const float MinCameraSeparationM = 5.0f;

    }
}
