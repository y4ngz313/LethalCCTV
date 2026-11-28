using System;
using System.Collections;
using System.Collections.Generic;
using DunGen;
using Y4NGZCompany.Facility.Interior.Placement;
using Y4NGZCompany.Facility.Cameras.Placement;
using Y4NGZCompany.ShipSystems.Surveillance;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>
    /// Public surface the contracts HUD uses to force a CCTV camera into
    /// specific dungeon rooms — currently the rooms that own the global
    /// support fixtures (mainframe, alarm box, mini-vaults). The
    /// injector runs after the main <see cref="DungeonCameraSpawner"/> pass,
    /// reuses the same surface-mount placement and QuadCameraAssignment
    /// integration, and returns the freshly-spawned holders so the caller
    /// can log them.
    /// </summary>
    public static class InteriorSupportCameraInjector
    {
        private const float TargetEndpointToleranceM = 0.55f;
        private const float EmergencyMountClearRadiusM = 0.16f;
        private const float EmergencyWallMountHeightM = 2.35f;
        private const float EmergencyWallCastDistanceM = 18f;
        private const float EmergencyCeilingCastDistanceM = 14f;

        public readonly struct SpawnResult
        {
            public Tile Tile { get; }
            public CCTVCamera Camera { get; }
            public string FailureReason { get; }
            public string PoseSource { get; }

            public SpawnResult(Tile tile, CCTVCamera camera, string failureReason)
                : this(tile, camera, failureReason, null)
            {
            }

            public SpawnResult(Tile tile, CCTVCamera camera, string failureReason, string poseSource)
            {
                Tile = tile;
                Camera = camera;
                FailureReason = failureReason;
                PoseSource = poseSource;
            }

            public bool Succeeded => Camera != null;
        }

        public static List<SpawnResult> EnsureCamerasInTiles(System.Collections.IEnumerable tiles)
        {
            // Same gate as the budgeted path, but this entry point is
            // synchronous and has no way to wait; say so at Debug rather than spin.
            WarnIfSynchronousPathCannotWait(nameof(EnsureCamerasInTiles));

            var results = new List<SpawnResult>();
            if (tiles == null) return results;

            var typedTiles = new List<Tile>();
            foreach (object entry in tiles)
            {
                if (entry is Tile tile)
                    typedTiles.Add(tile);
            }
            if (typedTiles.Count == 0) return results;

            SurveillanceBootstrap plugin = SurveillanceBootstrap.Instance;
            if (plugin == null) return results;
            LethalCCTVConfig config = SurveillanceBootstrap.Config;
            if (config == null) return results;
            if (!CCTVTerminalUnlockable.IsPurchased()) return results;

            PlacementParams placementParams = new PlacementParams(
                wallMountHeightM: config.WallMountHeightM);
            PlacementMasks masks = PlacementMask.Resolve(false);
            if (!masks.Valid)
            {
                for (int i = 0; i < typedTiles.Count; i++)
                    results.Add(new SpawnResult(typedTiles[i], null, "placement-mask-invalid"));
                return results;
            }
            PlacementMasks fallbackMasks = PlacementMask.ResolveExpandedMountFallback(masks, false);

            List<CCTVCamera> cameraSnapshot = BuildCameraSnapshot();
            int baseIndex = NextCameraIndex(cameraSnapshot);

            for (int i = 0; i < typedTiles.Count; i++)
            {
                Tile tile = typedTiles[i];
                if (tile == null) continue;

                if (TileAlreadyHasCamera(tile, cameraSnapshot))
                {
                    results.Add(new SpawnResult(tile, null, "already-served"));
                    continue;
                }

                Bounds box = DungeonCameraSpawner.ComputeWorldAabbLocal(tile);
                if (box.size.sqrMagnitude < 1e-6f) box = FallbackBox(tile);
                CameraSemanticContext semantic = CameraSemanticContextBuilder.Build(tile, box);

                SurfaceMount.Candidate chosen = default;
                bool haveChoice = false;
                bool usingExpandedFallback = false;

                List<SurfaceMount.Candidate> candidates = SurfaceMount.Compute(
                    tile, box, sortedIndex: i, in placementParams, in masks, in semantic,
                    relaxed: false, debug: false);
                if (candidates != null && candidates.Count > 0)
                {
                    chosen = candidates[0];
                    haveChoice = true;
                }
                else if (fallbackMasks.Valid)
                {
                    candidates = SurfaceMount.Compute(
                        tile, box, sortedIndex: i, in placementParams, in fallbackMasks, in semantic,
                        relaxed: true, debug: false);
                    if (candidates != null && candidates.Count > 0)
                    {
                        chosen = candidates[0];
                        haveChoice = true;
                        usingExpandedFallback = true;
                    }
                }

                if (!haveChoice)
                {
                    results.Add(new SpawnResult(tile, null, "no-mount-candidate"));
                    continue;
                }

                int cameraIndex = baseIndex++;
                CCTVCamera holder = InstantiateAtPose(
                    tile, cameraIndex, chosen.WorldPos, chosen.WorldRot,
                    chosen.CornerId, chosen.CornerLocal, chosen.MountMode, chosen.RoomHeightM);
                CameraPlacementReviewStore.ApplyCandidateDiagnostics(
                    holder, chosen, usingExpandedFallback ? "support-expanded" : "support-strict",
                    usingExpandedFallback ? "support-expanded-relaxed" : "support-strict");
                QuadCameraAssignment.RegisterSupplementaryCamera(holder);
                Y4NGZCompany.Facility.Security.CctvSecurityCameraRegistry.RegisterSupplementaryCamera(holder);
                cameraSnapshot.Add(holder);
                results.Add(new SpawnResult(tile, holder, null));
            }

            return results;
        }

        /// <summary>#716 A6 / MINOR 5. Marks the enumerator below as being driven synchronously,
        /// so its frame wait is bounded to zero iterations instead of spinning. Set and cleared
        /// around a single synchronous drive on the main thread.</summary>
        private static bool _synchronousDrive;

        public static List<SpawnResult> EnsureCamerasForSupportPoses(System.Collections.IEnumerable supportPoses)
        {
            WarnIfSynchronousPathCannotWait(nameof(EnsureCamerasForSupportPoses));

            var results = new List<SpawnResult>();
            IEnumerator routine = EnsureCamerasForSupportPosesBudgeted(supportPoses, result =>
            {
                if (result is SpawnResult spawnResult)
                    results.Add(spawnResult);
            }, null);
            bool previousDrive = _synchronousDrive;
            _synchronousDrive = true;
            try
            {
                while (routine.MoveNext())
                {
                }
            }
            finally
            {
                _synchronousDrive = previousDrive;
            }

            return results;
        }

        public static IEnumerator EnsureCamerasForSupportPosesBudgeted(System.Collections.IEnumerable supportPoses, Action<object> onResult, Func<bool> shouldYield)
        {
            var results = new List<SpawnResult>();
            void Emit(SpawnResult result)
            {
                results.Add(result);
                onResult?.Invoke(result);
            }

            if (supportPoses == null) yield break;

            var poses = new List<PlacementPose>();
            foreach (object entry in supportPoses)
            {
                if (entry is PlacementPose pose && pose.Tile != null)
                    poses.Add(pose);
            }
            if (poses.Count == 0) yield break;

            SurveillanceBootstrap plugin = SurveillanceBootstrap.Instance;
            if (plugin == null) yield break;
            LethalCCTVConfig config = SurveillanceBootstrap.Config;
            if (config == null) yield break;
            if (!CCTVTerminalUnlockable.IsPurchased()) yield break;

            PlacementParams placementParams = new PlacementParams(
                wallMountHeightM: config.WallMountHeightM);
            PlacementMasks masks = PlacementMask.Resolve(false);
            if (!masks.Valid)
            {
                for (int i = 0; i < poses.Count; i++)
                    Emit(new SpawnResult(poses[i].Tile, null, "placement-mask-invalid", poses[i].Source));
                yield break;
            }
            PlacementMasks fallbackMasks = PlacementMask.ResolveExpandedMountFallback(masks, false);

            // Two hazards, one wait. (1) A camera snapshot taken while
            // the placement pass is running derives a baseIndex the pipeline is still about to
            // hand out. (2) The security registry rebuild begins with Cameras.Clear(), so a
            // supplementary camera registered before it is wiped for the round. The pass hands
            // out every camera index inside OnFinishedGeneratingDungeon, then builds its props a
            // budgeted slice per frame and raises CamerasReady (the rebuild among its follow-ups)
            // after the last one, with SpawnPipelineInProgress set throughout; a support pass
            // that starts at the descent normally finds the gate open, and it stays as the guard.
            // SecurityRegistryReadyForRound is raised only after RegisterCameras returns, so
            // waiting on both conditions puts this pass strictly after the rebuild.
            // Bounded so a pipeline that dies mid-run cannot hang support spawning.
            // Zero-bounded on the synchronous drive, where yielding cannot advance a
            // frame and the loop would only spin to its bound and emit a false warning.
            int waitBound = _synchronousDrive ? 0 : MaxSpawnPipelineWaitFrames;
            int pipelineWaitFrames = 0;
            while (!SupportInjectionGateOpen() && pipelineWaitFrames < waitBound)
            {
                pipelineWaitFrames++;
                yield return null;
            }
            if (waitBound > 0 && pipelineWaitFrames >= waitBound)
            {
                SurveillanceBootstrap.Log.LogWarning(
                    "[LethalCCTV] Support camera injection proceeded before the dungeon camera pipeline " +
                    $"and security registry rebuild finished ({MaxSpawnPipelineWaitFrames} frames); " +
                    "camera indices may collide and supplementary cameras may be dropped from the registry.");
            }

            List<CCTVCamera> cameraSnapshot = BuildCameraSnapshot();
            int baseIndex = NextCameraIndex(cameraSnapshot);
            var servedTiles = new HashSet<Tile>();
            var choice = new SupportCandidateChoice();
            for (int i = 0; i < poses.Count; i++)
            {
                PlacementPose supportPose = poses[i];
                Tile tile = supportPose.Tile;
                if (tile == null) continue;
                if (servedTiles.Contains(tile))
                {
                    Emit(new SpawnResult(tile, null, "tile-already-served-this-call", supportPose.Source));
                    if (shouldYield != null && shouldYield())
                        yield return null;
                    continue;
                }

                CCTVCamera existing = FindCameraForTile(tile, cameraSnapshot);
                if (existing != null)
                {
                    AimCameraAtSupport(existing, supportPose);
                    if (CameraHasSupportLineOfSight(existing, supportPose, out string existingLosReason))
                    {
                        existing.PlacementSource = "support-retarget";
                        servedTiles.Add(tile);
                        Emit(new SpawnResult(tile, existing, "retargeted-existing", supportPose.Source));
                        // One line per support pose is placement tracing, not news.
                        SurveillanceBootstrap.Log.LogDebug(
                            $"[LethalCCTV] SUPPORT_CAMERA_RETARGET existing='{existing.name}' tile='{tile.name}' target=({supportPose.InteractionPoint.x:F2},{supportPose.InteractionPoint.y:F2},{supportPose.InteractionPoint.z:F2}) los=clear rolePoseSource={supportPose.Source}");
                        if (shouldYield != null && shouldYield())
                            yield return null;
                        continue;
                    }

                    // One line per support pose is placement tracing, not news.
                    SurveillanceBootstrap.Log.LogDebug(
                        $"[LethalCCTV] SUPPORT_CAMERA_RETARGET_REJECT existing='{existing.name}' tile='{tile.name}' reason={existingLosReason} target=({supportPose.InteractionPoint.x:F2},{supportPose.InteractionPoint.y:F2},{supportPose.InteractionPoint.z:F2}) rolePoseSource={supportPose.Source}");
                }

                Bounds box = DungeonCameraSpawner.ComputeWorldAabbLocal(tile);
                if (box.size.sqrMagnitude < 1e-6f) box = FallbackBox(tile);
                CameraSemanticContext semantic = CameraSemanticContextBuilder.Build(tile, box);

                // The candidate search runs inside this MoveNext and gives the frame
                // back between budget checks. A tile destroyed while the search is suspended
                // abandons the pose before anything is instantiated or registered.
                IEnumerator search = SearchSupportPoseBudgeted(
                    tile, box, i, placementParams, masks, fallbackMasks, semantic, supportPose, choice, shouldYield);
                bool tileLost = false;
                while (true)
                {
                    // The cache scope covers one MoveNext slice, never a yield: this iterator is
                    // driven by an external coroutine that may be abandoned (round reset), and a
                    // scope left open across frames could not be guaranteed to close.
                    bool more;
                    TileFixtureRendererCache.BeginScope();
                    try { more = search.MoveNext(); }
                    finally { TileFixtureRendererCache.EndScope(); }
                    if (!more) break;
                    yield return search.Current;
                    if (tile == null)
                    {
                        tileLost = true;
                        break;
                    }
                }
                if (tileLost)
                {
                    SurveillanceBootstrap.Log.LogInfo(
                        $"[LethalCCTV] SUPPORT_CAMERA_ABANDON pose={i} reason=tile-destroyed-mid-search rolePoseSource={supportPose.Source}");
                    continue;
                }

                bool haveChoice = choice.Found;
                SurfaceMount.Candidate chosen = choice.Chosen;
                bool usingExpandedFallback = choice.ExpandedFallback;
                bool usingEmergencyFallback = choice.EmergencyFallback;
                string supportTier = choice.Tier;
                string emergencyRejectReason = choice.RejectReason;
                if (!haveChoice)
                {
                    string reason = "no-support-los-mount-candidate";
                    if (!string.IsNullOrEmpty(emergencyRejectReason))
                        reason += "/" + emergencyRejectReason;
                    Emit(new SpawnResult(tile, null, reason, supportPose.Source));
                    if (shouldYield != null && shouldYield())
                        yield return null;
                    continue;
                }

                Quaternion aimedRot = RotationToward(chosen.WorldPos, supportPose.InteractionPoint, chosen.WorldRot);
                int cameraIndex = baseIndex++;
                CCTVCamera holder = InstantiateAtPose(
                    tile, cameraIndex, chosen.WorldPos, aimedRot,
                    chosen.CornerId, chosen.CornerLocal, chosen.MountMode, chosen.RoomHeightM);
                string supportSource = usingEmergencyFallback
                    ? "support-emergency"
                    : (usingExpandedFallback ? "support-expanded" : "support-strict");
                CameraPlacementReviewStore.ApplyCandidateDiagnostics(
                    holder, chosen, supportSource, supportTier);
                QuadCameraAssignment.RegisterSupplementaryCamera(holder);
                Y4NGZCompany.Facility.Security.CctvSecurityCameraRegistry.RegisterSupplementaryCamera(holder);
                cameraSnapshot.Add(holder);
                servedTiles.Add(tile);
                Emit(new SpawnResult(tile, holder, null, supportPose.Source));
                SurveillanceBootstrap.Log.LogInfo(
                    $"[LethalCCTV] SUPPORT_CAMERA_ACCEPT cam={cameraIndex} tile='{tile.name}' target=({supportPose.InteractionPoint.x:F2},{supportPose.InteractionPoint.y:F2},{supportPose.InteractionPoint.z:F2}) candidate={chosen.Kind} source={supportSource} tier={supportTier} los=clear pos=({chosen.WorldPos.x:F2},{chosen.WorldPos.y:F2},{chosen.WorldPos.z:F2})");
                if (shouldYield != null && shouldYield())
                    yield return null;
            }
        }

        private static bool TileAlreadyHasCamera(Tile tile, IReadOnlyList<CCTVCamera> cameraSnapshot)
        {
            return FindCameraForTile(tile, cameraSnapshot) != null;
        }

        private static CCTVCamera FindCameraForTile(Tile tile, IReadOnlyList<CCTVCamera> cameraSnapshot)
        {
            if (tile == null) return null;
            if (cameraSnapshot == null) return null;
            for (int i = 0; i < cameraSnapshot.Count; i++)
            {
                CCTVCamera cam = cameraSnapshot[i];
                if (cam == null) continue;
                if (cam.OwningTile == tile) return cam;
                if (cam.transform != null && tile.transform != null && cam.transform.IsChildOf(tile.transform))
                    return cam;
            }
            return null;
        }

        /// <summary>#716 A6. Upper bound on how long the budgeted support pass will wait for
        /// the camera pipeline and its registry rebuild before taking its snapshot anyway.
        /// #1516: the staged prop pass keeps the gate shut for about one frame per few props
        /// after the dungeon-finished event; 600 frames is roughly ten seconds of headroom.</summary>
        private const int MaxSpawnPipelineWaitFrames = 600;

        /// <summary>#716 A6. The support-injection gate: the placement pass has finished
        /// AND this round's security registry rebuild has run. See
        /// <c>SurveillanceBootstrap.SecurityRegistryReadyForRound</c> for why the second half
        /// is required - the registry rebuild clears the camera list, so anything that
        /// registers a supplementary camera before it is silently discarded. #1525 S7b:
        /// ShipCameraFeeds waits on the same gate.</summary>
        internal static bool SupportInjectionGateOpen()
        {
            return !DungeonCameraSpawner.SpawnPipelineInProgress
                && SurveillanceBootstrap.SecurityRegistryReadyForRound;
        }

        /// <summary>#716 A6 / MINOR 5. Synchronous entry points drive their enumerator with
        /// <c>while (MoveNext())</c>, so a <c>yield return null</c> inside never advances a
        /// frame and a wait loop would spin to its bound and then emit a false warning. They
        /// therefore check the gate once and proceed regardless, logging at Debug: the caller
        /// that chose the synchronous path is the one that gave up the ability to wait.</summary>
        private static void WarnIfSynchronousPathCannotWait(string entryPoint)
        {
            if (SupportInjectionGateOpen())
                return;

            SurveillanceBootstrap.Log?.LogDebug(
                $"[LethalCCTV] {entryPoint} ran synchronously before the dungeon camera pipeline " +
                "and security registry rebuild finished; it cannot wait on a synchronous call, so " +
                "camera indices may collide and supplementary cameras may be dropped from the registry. " +
                "Prefer EnsureCamerasForSupportPosesBudgeted, which waits.");
        }

        private static int NextCameraIndex(IReadOnlyList<CCTVCamera> cameraSnapshot)
        {
            int max = -1;
            if (cameraSnapshot == null)
                return 0;

            for (int i = 0; i < cameraSnapshot.Count; i++)
            {
                if (cameraSnapshot[i] != null && cameraSnapshot[i].CameraIndex > max) max = cameraSnapshot[i].CameraIndex;
            }
            return max + 1;
        }

        private static List<CCTVCamera> BuildCameraSnapshot()
        {
            return new List<CCTVCamera>(UnityEngine.Object.FindObjectsOfType<CCTVCamera>(includeInactive: true));
        }

        // The spawner's InstantiateAtPose is private. We can't replicate every
        // field-stash inlined here, but the supported-camera setup is small
        // enough to reproduce inline at parity with what the spawner does.
        private static CCTVCamera InstantiateAtPose(
            Tile tile, int cameraIndex, Vector3 worldPos, Quaternion worldRot,
            int cornerId, Vector3 cornerLocal, CameraMountMode mountMode,
            float drivingRoomHeightM)
        {
            string ownerName = tile != null ? tile.name : "Support";
            var go = new GameObject($"LethalCCTVCamera_{cameraIndex}_Support_{ownerName}");
            if (tile != null)
                go.transform.SetParent(tile.transform, worldPositionStays: false);
            go.transform.SetPositionAndRotation(worldPos, worldRot);

            Camera cam = go.AddComponent<Camera>();
            CCTVCamera holder = go.AddComponent<CCTVCamera>();
            holder.CameraIndex = cameraIndex;
            holder.DisplayLabel = "CAM_" + cameraIndex.ToString("D2") + "S";
            holder.OwningTile = tile;
            holder.Cam = cam;
            holder.HdrpData = null;
            holder.PlacementCornerLocal = cornerLocal;
            holder.PlacementCornerId = cornerId;
            holder.MountMode = mountMode;
            holder.DrivingRoomHeightM = drivingRoomHeightM;
            holder.ConfigureDisabled();
            holder.CaptureBaseline();
            CCTVCameraVisual.AttachTo(holder);
            CctvDetectionIndicator.AttachTo(holder);
            return holder;
        }

        // Outputs of one support pose's candidate search. One instance per
        // EnsureCamerasForSupportPosesBudgeted call, reset at the start of each pose.
        private sealed class SupportCandidateChoice
        {
            internal readonly SurfaceMount.ComputeResult Surface = new SurfaceMount.ComputeResult();
            internal bool Found;
            internal SurfaceMount.Candidate Chosen;
            internal bool RelaxedPass;
            internal bool ExpandedFallback;
            internal bool EmergencyFallback;
            internal string Tier;
            internal string RejectReason;

            internal void Reset()
            {
                Surface.Candidates = null;
                Found = false;
                Chosen = default;
                RelaxedPass = false;
                ExpandedFallback = false;
                EmergencyFallback = false;
                Tier = null;
                RejectReason = null;
            }
        }

        // One support pose's tiers in order: strict masks, expanded masks, then the
        // emergency wall/ceiling pickers; the first tier with a choice wins. Nested
        // searches are driven inside this MoveNext, never handed to Unity as coroutines.
        private static IEnumerator SearchSupportPoseBudgeted(
            Tile tile,
            Bounds box,
            int sortedIndex,
            PlacementParams placementParams,
            PlacementMasks masks,
            PlacementMasks fallbackMasks,
            CameraSemanticContext semantic,
            PlacementPose supportPose,
            SupportCandidateChoice choice,
            Func<bool> shouldYield)
        {
            choice.Reset();
            IEnumerator search = ChooseSupportCameraCandidateBudgeted(
                tile, box, sortedIndex, placementParams, masks, semantic, supportPose, choice, shouldYield);
            while (search.MoveNext())
                yield return search.Current;
            if (choice.Found)
            {
                choice.Tier = choice.RelaxedPass ? "support-relaxed" : "support-strict";
                yield break;
            }
            // Each attempt below is a full SurfaceMount pass; give the frame back
            // between attempts once the caller's budget is spent. The attempts have no side
            // effects on each other, and the caller already yields between poses.
            if (shouldYield != null && shouldYield())
                yield return null;
            if (fallbackMasks.Valid)
            {
                search = ChooseSupportCameraCandidateBudgeted(
                    tile, box, sortedIndex, placementParams, fallbackMasks, semantic, supportPose, choice, shouldYield);
                while (search.MoveNext())
                    yield return search.Current;
                if (choice.Found)
                {
                    choice.ExpandedFallback = true;
                    choice.Tier = choice.RelaxedPass ? "support-expanded-relaxed" : "support-expanded";
                    yield break;
                }
                if (shouldYield != null && shouldYield())
                    yield return null;
            }

            search = ChooseEmergencySupportCameraCandidateBudgeted(tile, box, masks, supportPose, choice, shouldYield);
            while (search.MoveNext())
                yield return search.Current;
            choice.EmergencyFallback = choice.Found;
        }

        // Strict SurfaceMount pass, then the relaxed pass only when the strict list is
        // empty, then the support-LOS rescoring over every candidate. Sets choice.Found
        // and choice.Chosen on success; choice.RelaxedPass names the pass that was used.
        private static IEnumerator ChooseSupportCameraCandidateBudgeted(
            Tile tile,
            Bounds box,
            int sortedIndex,
            PlacementParams placementParams,
            PlacementMasks masks,
            CameraSemanticContext semantic,
            PlacementPose supportPose,
            SupportCandidateChoice choice,
            Func<bool> shouldYield)
        {
            choice.RelaxedPass = false;
            IEnumerator search = SurfaceMount.ComputeBudgeted(
                tile, box, sortedIndex, placementParams, masks, semantic,
                relaxed: false, debug: false, patchRejects: null, choice.Surface, shouldYield);
            while (search.MoveNext())
                yield return search.Current;
            List<SurfaceMount.Candidate> candidates = choice.Surface.Candidates;
            if (candidates == null || candidates.Count == 0)
            {
                choice.RelaxedPass = true;
                search = SurfaceMount.ComputeBudgeted(
                    tile, box, sortedIndex, placementParams, masks, semantic,
                    relaxed: true, debug: false, patchRejects: null, choice.Surface, shouldYield);
                while (search.MoveNext())
                    yield return search.Current;
                candidates = choice.Surface.Candidates;
            }
            if (candidates == null || candidates.Count == 0)
                yield break;

            int bestIndex = -1;
            float bestScore = float.NegativeInfinity;
            string lastReject = null;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (shouldYield != null && shouldYield()) yield return null;
                SurfaceMount.Candidate candidate = candidates[i];
                Vector3 toTarget = supportPose.InteractionPoint - candidate.WorldPos;
                if (toTarget.sqrMagnitude < 0.5f) continue;
                float distance = toTarget.magnitude;
                Vector3 dir = toTarget / distance;
                Quaternion supportRot = RotationToward(candidate.WorldPos, supportPose.InteractionPoint, candidate.WorldRot);
                Vector3 supportForward = supportRot * Vector3.forward;
                if (!HasSupportLineOfSight(candidate.WorldPos, supportForward, supportPose, out string losReason))
                {
                    lastReject = losReason;
                    continue;
                }
                float aimDot = Vector3.Dot(supportForward, dir);
                float score = candidate.Score + 650f + aimDot * 180f - Mathf.Abs(distance - 8f) * 6f;
                if (candidate.Kind == SurfaceMount.SurfaceKind.Corner) score += 320f;
                if (candidate.MountHeightAboveFloorM >= 2.35f) score += 180f;
                if (candidate.DoorwayVisibilityScore > 0f) score += 120f;
                if (candidate.FrustumVoids > 2) score -= 500f;
                if (score <= bestScore) continue;
                bestScore = score;
                bestIndex = i;
            }

            if (bestIndex < 0)
            {
                SurveillanceBootstrap.Log.LogInfo(
                    $"[LethalCCTV] SUPPORT_CAMERA_CANDIDATE_REJECT tile='{tile?.name}' reason=no-clear-los last={lastReject ?? "none"} target=({supportPose.InteractionPoint.x:F2},{supportPose.InteractionPoint.y:F2},{supportPose.InteractionPoint.z:F2})");
                yield break;
            }
            choice.Chosen = candidates[bestIndex];
            choice.Found = true;
        }

        // Last resort for a support pose: a raycast-backed wall or ceiling mount
        // that still passes SurfaceMount.IsStructuralPatch and the
        // free-standing probe against the tile-local box. There is no
        // unbacked pose; with no structural surface the pose gets no camera.
        // Sets choice.Found, Chosen and Tier on success; RejectReason otherwise.
        private static IEnumerator ChooseEmergencySupportCameraCandidateBudgeted(
            Tile tile,
            Bounds box,
            PlacementMasks masks,
            PlacementPose supportPose,
            SupportCandidateChoice choice,
            Func<bool> shouldYield)
        {
            choice.Found = false;
            choice.Chosen = default;
            choice.RejectReason = null;
            choice.Tier = null;
            if (tile == null || !masks.Valid)
            {
                choice.RejectReason = "emergency-invalid-input";
                yield break;
            }

            Vector3 forward = SafeHorizontal(supportPose.Forward, tile.transform != null ? tile.transform.forward : Vector3.forward);
            Vector3 right = Vector3.Cross(Vector3.up, forward);
            if (right.sqrMagnitude < 1e-6f) right = Vector3.right;
            right.Normalize();
            float floorY = EstimateFloorY(tile, supportPose.Position, in masks);
            Vector3 target = ResolveSupportAimPoint(supportPose);

            IEnumerator search = ChooseEmergencyWallCandidateBudgeted(
                tile, box, masks, supportPose, target, forward, right, floorY, choice, shouldYield);
            while (search.MoveNext())
                yield return search.Current;
            if (choice.Found)
            {
                choice.Tier = "support-emergency-wall";
                yield break;
            }

            search = ChooseEmergencyCeilingCandidateBudgeted(
                tile, box, masks, supportPose, target, forward, right, floorY, choice, shouldYield);
            while (search.MoveNext())
                yield return search.Current;
            if (choice.Found)
            {
                choice.Tier = "support-emergency-ceiling";
                yield break;
            }

            if (string.IsNullOrEmpty(choice.RejectReason))
                choice.RejectReason = "emergency-no-clear-pose";
        }

        // First cast direction with a usable wall wins. choice.RejectReason is reset
        // here and ends as the last direction's reject reason.
        private static IEnumerator ChooseEmergencyWallCandidateBudgeted(
            Tile tile,
            Bounds box,
            PlacementMasks masks,
            PlacementPose supportPose,
            Vector3 target,
            Vector3 forward,
            Vector3 right,
            float floorY,
            SupportCandidateChoice choice,
            Func<bool> shouldYield)
        {
            choice.Chosen = default;
            choice.RejectReason = null;
            Vector3 originBase = supportPose.Position + forward * 0.45f;
            originBase.y = floorY + EmergencyWallMountHeightM;
            Vector3[] castDirs =
            {
                forward,
                (forward + right * 0.45f).normalized,
                (forward - right * 0.45f).normalized,
                right,
                -right,
                -forward,
            };

            for (int i = 0; i < castDirs.Length; i++)
            {
                if (shouldYield != null && shouldYield()) yield return null;
                Vector3 dir = SafeHorizontal(castDirs[i], forward);
                if (!Physics.Raycast(originBase, dir, out RaycastHit hit, EmergencyWallCastDistanceM, masks.MountMask, QueryTriggerInteraction.Ignore))
                {
                    choice.RejectReason = "emergency-wall-no-hit";
                    continue;
                }

                if (hit.distance < 1.0f)
                {
                    choice.RejectReason = "emergency-wall-too-close";
                    continue;
                }

                Vector3 normalH = new Vector3(hit.normal.x, 0f, hit.normal.z);
                if (normalH.sqrMagnitude < 1e-6f || Mathf.Abs(hit.normal.y) >= 0.55f)
                {
                    choice.RejectReason = "emergency-wall-not-vertical";
                    continue;
                }
                normalH.Normalize();

                if (!SurfaceMount.IsStructuralPatch(in hit, SurfaceMount.WallPatchHalfExtents, masks.MountMask, out string patchReason))
                {
                    choice.RejectReason = "emergency-wall-patch:" + patchReason;
                    continue;
                }
                if (SurfaceMount.IsFreeStandingSurface(in hit, box, tile.Placement, masks.MountMask, out _))
                {
                    choice.RejectReason = "emergency-wall-free-standing";
                    continue;
                }

                Vector3 mountPos = hit.point + hit.normal.normalized * SurfaceMount.SurfaceInsetM;
                if (!ContainsTileXZ(tile.Bounds, mountPos, 0.2f))
                {
                    choice.RejectReason = "emergency-wall-outside-tile";
                    continue;
                }
                if (!HasMountClearance(mountPos, in masks))
                {
                    choice.RejectReason = "emergency-wall-embedded";
                    continue;
                }

                Quaternion rotation = RotationToward(mountPos, target, Quaternion.LookRotation(-normalH, Vector3.up));
                if (!HasSupportLineOfSight(mountPos, rotation * Vector3.forward, supportPose, out string losReason))
                {
                    choice.RejectReason = "emergency-wall-" + losReason;
                    continue;
                }

                choice.Chosen = BuildEmergencyCandidate(
                    tile, in masks, mountPos, rotation, CameraMountMode.Wall,
                    SurfaceMount.SurfaceKind.Wall, hit.normal.normalized,
                    hit.collider != null ? hit.collider.name : "emergency-wall",
                    hit.collider != null ? hit.collider.gameObject.layer : -1,
                    cornerId: 970 + i);
                choice.Found = true;
                yield break;
            }
        }

        // First ceiling offset with a usable ceiling wins. choice.RejectReason is
        // reset here, so the wall picker's reason does not carry over.
        private static IEnumerator ChooseEmergencyCeilingCandidateBudgeted(
            Tile tile,
            Bounds box,
            PlacementMasks masks,
            PlacementPose supportPose,
            Vector3 target,
            Vector3 forward,
            Vector3 right,
            float floorY,
            SupportCandidateChoice choice,
            Func<bool> shouldYield)
        {
            choice.Chosen = default;
            choice.RejectReason = null;
            Vector3[] offsets =
            {
                forward * 1.4f,
                forward * 2.2f,
                forward * 1.6f + right * 0.75f,
                forward * 1.6f - right * 0.75f,
                Vector3.zero,
            };

            for (int i = 0; i < offsets.Length; i++)
            {
                if (shouldYield != null && shouldYield()) yield return null;
                Vector3 origin = supportPose.Position + offsets[i];
                origin.y = floorY + 1.25f;
                if (!ContainsTileXZ(tile.Bounds, origin, 0.3f))
                    origin = ClampTileXZ(tile.Bounds, origin, 0.35f);

                if (!Physics.Raycast(origin, Vector3.up, out RaycastHit hit, EmergencyCeilingCastDistanceM, masks.MountMask, QueryTriggerInteraction.Ignore))
                {
                    choice.RejectReason = "emergency-ceiling-no-hit";
                    continue;
                }
                if (hit.distance < 1.0f || hit.normal.y > -0.5f)
                {
                    choice.RejectReason = "emergency-ceiling-not-ceiling";
                    continue;
                }

                if (!SurfaceMount.IsStructuralPatch(in hit, SurfaceMount.CeilingPatchHalfExtents, masks.MountMask, out string patchReason))
                {
                    choice.RejectReason = "emergency-ceiling-patch:" + patchReason;
                    continue;
                }
                if (SurfaceMount.IsFreeStandingSurface(in hit, box, tile.Placement, masks.MountMask, out _))
                {
                    choice.RejectReason = "emergency-ceiling-free-standing";
                    continue;
                }

                Vector3 mountPos = hit.point + hit.normal.normalized * SurfaceMount.SurfaceInsetM;
                if (!HasMountClearance(mountPos, in masks))
                {
                    choice.RejectReason = "emergency-ceiling-embedded";
                    continue;
                }

                Quaternion rotation = RotationToward(mountPos, target, Quaternion.LookRotation(Vector3.down, Vector3.up));
                if (!HasSupportLineOfSight(mountPos, rotation * Vector3.forward, supportPose, out string losReason))
                {
                    choice.RejectReason = "emergency-ceiling-" + losReason;
                    continue;
                }

                choice.Chosen = BuildEmergencyCandidate(
                    tile, in masks, mountPos, rotation, CameraMountMode.Ceiling,
                    SurfaceMount.SurfaceKind.Ceiling, hit.normal.normalized,
                    hit.collider != null ? hit.collider.name : "emergency-ceiling",
                    hit.collider != null ? hit.collider.gameObject.layer : -1,
                    cornerId: 980 + i);
                choice.Found = true;
                yield break;
            }
        }

        private static SurfaceMount.Candidate BuildEmergencyCandidate(
            Tile tile,
            in PlacementMasks masks,
            Vector3 mountPos,
            Quaternion rotation,
            CameraMountMode mountMode,
            SurfaceMount.SurfaceKind kind,
            Vector3 supportNormal,
            string hitName,
            int hitLayer,
            int cornerId)
        {
            Vector3 forward = rotation * Vector3.forward;
            CameraReviewMetrics metrics = CameraPlacementReviewStore.ComputeMetrics(mountPos, rotation, tile, masks);
            return new SurfaceMount.Candidate(
                mountPos, rotation, forward, mountMode, kind, 9000f,
                metrics.HeightAboveFloor, metrics.CenterSightDistance,
                metrics.FrustumHits, metrics.FrustumVoids, metrics.FrustumNearWall,
                supportNormal, hitName, hitLayer, cornerId,
                tile != null ? tile.Bounds.size.y : 0f,
                0f, 0f, "default");
        }

        private static Vector3 ResolveSupportAimPoint(PlacementPose supportPose)
        {
            Vector3 forward = supportPose.Forward.sqrMagnitude > 1e-6f ? supportPose.Forward.normalized : Vector3.forward;
            return supportPose.Position + Vector3.up * 1.05f + forward * 0.18f;
        }

        private static float EstimateFloorY(Tile tile, Vector3 near, in PlacementMasks masks)
        {
            Vector3 origin = near + Vector3.up * 4f;
            if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit, 10f, masks.MountMask, QueryTriggerInteraction.Ignore))
                return hit.point.y;
            return tile != null ? tile.Bounds.min.y : near.y - 1.6f;
        }

        private static bool HasMountClearance(Vector3 mountPos, in PlacementMasks masks)
        {
            return !Physics.CheckSphere(mountPos, EmergencyMountClearRadiusM, masks.SolidMask, QueryTriggerInteraction.Ignore);
        }

        private static Vector3 SafeHorizontal(Vector3 value, Vector3 fallback)
        {
            value.y = 0f;
            if (value.sqrMagnitude < 1e-6f)
            {
                value = fallback;
                value.y = 0f;
            }
            if (value.sqrMagnitude < 1e-6f)
                value = Vector3.forward;
            return value.normalized;
        }

        private static bool ContainsTileXZ(Bounds bounds, Vector3 position, float inset)
        {
            return position.x >= bounds.min.x + inset &&
                   position.x <= bounds.max.x - inset &&
                   position.z >= bounds.min.z + inset &&
                   position.z <= bounds.max.z - inset;
        }

        private static Vector3 ClampTileXZ(Bounds bounds, Vector3 position, float inset)
        {
            if (bounds.size.x > inset * 2f)
                position.x = Mathf.Clamp(position.x, bounds.min.x + inset, bounds.max.x - inset);
            if (bounds.size.z > inset * 2f)
                position.z = Mathf.Clamp(position.z, bounds.min.z + inset, bounds.max.z - inset);
            return position;
        }

        private static void AimCameraAtSupport(CCTVCamera camera, PlacementPose supportPose)
        {
            if (camera == null || camera.transform == null) return;
            Quaternion rotation = RotationToward(camera.transform.position, supportPose.InteractionPoint, camera.transform.rotation);
            camera.transform.rotation = rotation;
            if (camera.Cam != null)
                camera.Cam.transform.rotation = rotation;
            camera.CaptureBaseline();
        }

        private static Quaternion RotationToward(Vector3 cameraPosition, Vector3 target, Quaternion fallback)
        {
            Vector3 direction = target - cameraPosition;
            if (direction.sqrMagnitude < 1e-6f) return fallback;
            return Quaternion.LookRotation(direction.normalized, Vector3.up);
        }

        private static bool CameraHasSupportLineOfSight(CCTVCamera camera, PlacementPose supportPose, out string reason)
        {
            reason = "no-camera";
            if (camera == null || camera.transform == null) return false;
            return HasSupportLineOfSight(camera.transform.position, camera.transform.forward, supportPose, out reason);
        }

        private static bool HasSupportLineOfSight(Vector3 cameraPosition, Vector3 cameraForward, PlacementPose supportPose, out string reason)
        {
            Vector3 forward = supportPose.Forward.sqrMagnitude > 1e-6f ? supportPose.Forward.normalized : Vector3.forward;
            Vector3 lensForward = cameraForward.sqrMagnitude > 1e-6f ? cameraForward.normalized : Vector3.zero;
            Vector3 lensPosition = cameraPosition + lensForward * 0.28f + Vector3.up * 0.05f;
            Vector3[] targets =
            {
                supportPose.InteractionPoint,
                supportPose.Position + Vector3.up * 1.05f + forward * 0.22f,
                supportPose.Position + Vector3.up * 0.55f + forward * 0.18f,
            };

            reason = null;
            for (int i = 0; i < targets.Length; i++)
            {
                if (HasClearSight(lensPosition, targets[i], supportPose, out reason))
                    return true;
            }

            return false;
        }

        private static bool HasClearSight(Vector3 cameraPosition, Vector3 target, PlacementPose supportPose, out string reason)
        {
            reason = null;
            StartOfRound sor = StartOfRound.Instance;
            int mask = sor != null ? sor.collidersAndRoomMaskAndDefault : ~0;
            Vector3 a = cameraPosition + Vector3.up * 0.05f;
            Vector3 b = target;
            Vector3 delta = b - a;
            if (delta.sqrMagnitude < 0.25f)
            {
                reason = "target-too-close";
                return false;
            }

            if (!Physics.Linecast(a, b, out RaycastHit hit, mask, QueryTriggerInteraction.Ignore))
                return true;

            if (IsFixtureEndpointHit(hit, target, supportPose))
                return true;

            reason = hit.collider != null
                ? $"blocked-by={hit.collider.name} layer={hit.collider.gameObject.layer} dist={hit.distance:F2}"
                : "blocked";
            return false;
        }

        private static bool IsFixtureEndpointHit(RaycastHit hit, Vector3 target, PlacementPose supportPose)
        {
            if (hit.collider == null) return false;
            float targetDistance = Vector3.Distance(hit.point, target);
            if (targetDistance <= TargetEndpointToleranceM) return true;
            float fixtureDistance = Vector3.Distance(hit.point, supportPose.Position);
            return fixtureDistance <= Mathf.Max(TargetEndpointToleranceM, supportPose.InteractionPoint.y - supportPose.Position.y + 0.25f);
        }

        // The spawner uses an internal fallback when the rendered-geometry
        // AABB is degenerate. Replicate the same shape here so the surface
        // mount has something to cast against.
        private static Bounds FallbackBox(Tile tile)
        {
            if (tile == null) return new Bounds(Vector3.zero, Vector3.one);
            Bounds local = tile.Placement != null ? tile.Placement.LocalBounds : tile.Bounds;
            if (local.size.sqrMagnitude < 1e-6f) local = tile.Bounds;
            return local;
        }
    }
}
