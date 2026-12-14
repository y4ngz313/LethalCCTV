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
    /// specific dungeon rooms â€” currently the rooms that own the global
    /// support fixtures (mainframe, alarm box, mini-vaults). The
    /// injector runs after the main <see cref="DungeonCameraSpawner"/> pass,
    /// reuses the same surface-mount placement and QuadCameraAssignment
    /// integration, and returns the freshly-spawned holders so the caller
    /// can log them.
    /// </summary>
    public static class InteriorSupportCameraInjector
    {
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
            var results = new List<SpawnResult>();
            if (tiles == null || !SupportInjectionGateOpen() || !SupportCameraSync.CanPlace) return results;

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

            List<CCTVCamera> cameraSnapshot = SupportCameraSync.CameraSnapshot();

            for (int i = 0; i < typedTiles.Count; i++)
            {
                Tile tile = typedTiles[i];
                if (tile == null || InteriorPlacementService.IsTileExcludedFromPlacement(tile)) continue;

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

                int cameraIndex = cameraSnapshot.Count;
                CCTVCamera holder = PlaceCandidate(tile, cameraIndex, chosen, chosen.WorldRot);
                if (holder == null) continue;
                CameraPlacementReviewStore.ApplyCandidateDiagnostics(
                    holder, chosen, usingExpandedFallback ? "support-expanded" : "support-strict",
                    usingExpandedFallback ? "support-expanded-relaxed" : "support-strict");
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
            void Emit(SpawnResult result) => onResult?.Invoke(result);

            if (supportPoses == null || !Core.CctvNetworkRole.IsServer()) yield break;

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
            if (!SupportInjectionGateOpen() || !SupportCameraSync.CanPlace) yield break;

            List<CCTVCamera> cameraSnapshot = SupportCameraSync.CameraSnapshot();
            var servedTiles = new HashSet<Tile>();
            var choice = new SupportCandidateChoice { Occupied = cameraSnapshot };
            for (int i = 0; i < poses.Count; i++)
            {
                PlacementPose supportPose = poses[i];
                Tile tile = supportPose.Tile;
                if (tile == null || InteriorPlacementService.IsTileExcludedFromPlacement(tile)) continue;
                if (servedTiles.Contains(tile))
                {
                    Emit(new SpawnResult(tile, null, "tile-already-served-this-call", supportPose.Source));
                    if (shouldYield != null && shouldYield())
                        yield return null;
                    continue;
                }

                CCTVCamera existing = FindCameraForTile(tile, cameraSnapshot);
                if (shouldYield != null && shouldYield()) yield return null;
                if (tile == null) continue;
                Bounds box = DungeonCameraSpawner.ComputeWorldAabbLocal(tile);
                if (box.size.sqrMagnitude < 1e-6f) box = FallbackBox(tile);
                CameraSemanticContext semantic = CameraSemanticContextBuilder.Build(tile, box, supportPose.InteractionPoint, requireFocus: true);

                // The candidate search runs inside this MoveNext and gives the frame
                // back between budget checks. A tile destroyed while the search is suspended
                // abandons the pose before anything is instantiated or registered.
                IEnumerator search = SearchSupportPoseBudgeted(
                    tile, box, i, placementParams, masks, fallbackMasks, semantic, supportPose, existing, choice, shouldYield);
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

                if (shouldYield != null && shouldYield()) yield return null;
                if (tile == null || !SupportCameraSync.CanPlace) yield break;
                if (choice.Retarget)
                {
                    var retarget = existing == null ? null : SupportCameraSync.Place(tile, new SupportCameraPose
                    {
                        Index = existing.CameraIndex, Position = choice.Chosen.WorldPos,
                        Rotation = choice.Chosen.WorldRot, Retarget = true
                    });
                    if (retarget != null) servedTiles.Add(tile);
                    Emit(new SpawnResult(tile, retarget, retarget != null ? "retargeted-existing" : "retarget-rejected", supportPose.Source));
                    if (shouldYield != null && shouldYield()) yield return null;
                    continue;
                }
                SurfaceMount.Candidate chosen = choice.Chosen;
                string supportTier = choice.Tier;
                string emergencyRejectReason = choice.RejectReason;
                if (!choice.Found)
                {
                    string reason = "no-support-los-mount-candidate";
                    if (!string.IsNullOrEmpty(emergencyRejectReason))
                        reason += "/" + emergencyRejectReason;
                    Emit(new SpawnResult(tile, null, reason, supportPose.Source));
                    if (shouldYield != null && shouldYield())
                        yield return null;
                    continue;
                }

                int cameraIndex = cameraSnapshot.Count;
                CCTVCamera holder = PlaceCandidate(tile, cameraIndex, chosen, chosen.WorldRot);
                if (holder == null)
                {
                    Emit(new SpawnResult(tile, null, "invalid-support-mount", supportPose.Source));
                    continue;
                }
                string supportSource = supportTier.StartsWith("support-emergency", StringComparison.Ordinal)
                    ? "support-emergency" : supportTier.StartsWith("support-expanded", StringComparison.Ordinal)
                        ? "support-expanded" : "support-strict";
                CameraPlacementReviewStore.ApplyCandidateDiagnostics(
                    holder, chosen, supportSource, supportTier);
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
        /// the camera pipeline and its registry rebuild before abandoning injection.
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

        private static CCTVCamera PlaceCandidate(Tile tile, int index, SurfaceMount.Candidate chosen, Quaternion rotation)
        {
            return SupportCameraSync.Place(tile, new SupportCameraPose
            {
                Index = index, Position = chosen.WorldPos, Rotation = rotation, Corner = chosen.CornerId,
                CornerLocal = chosen.CornerLocal, Mount = (int)chosen.MountMode,
                Height = chosen.RoomHeightM, Normal = chosen.SupportNormal
            });
        }

        internal static CCTVCamera InstantiateAtPose(Tile tile, SupportCameraPose pose)
        {
            var go = new GameObject($"LethalCCTVCamera_{pose.Index}_Support_{tile.name}");
            try
            {
                go.transform.SetParent(tile.transform, worldPositionStays: false);
                Camera cam = go.AddComponent<Camera>();
                CCTVCamera holder = go.AddComponent<CCTVCamera>();
                holder.CameraIndex = pose.Index;
                holder.DisplayLabel = $"CAM_{pose.Index:D2}S";
                holder.OwningTile = tile;
                holder.Cam = cam;
                holder.PlacementCornerLocal = pose.CornerLocal;
                holder.PlacementCornerId = pose.Corner;
                holder.PlacementSurfaceNormal = pose.Normal;
                holder.PlacementSurfaceDistanceM = SurfaceMount.SurfaceInsetM;
                holder.MountMode = (CameraMountMode)pose.Mount;
                holder.DrivingRoomHeightM = pose.Height;
                holder.ConfigureDisabled();
                CCTVCameraVisual.AttachTo(holder);
                CctvDetectionIndicator.AttachTo(holder);
                return holder;
            }
            catch
            {
                UnityEngine.Object.Destroy(go);
                throw;
            }
        }

        // Outputs of one support pose's candidate search. One instance per
        // EnsureCamerasForSupportPosesBudgeted call, reset at the start of each pose.
        private sealed class SupportCandidateChoice
        {
            internal readonly SurfaceMount.ComputeResult Surface = new SurfaceMount.ComputeResult();
            internal readonly SupportSightlines Sightlines = new SupportSightlines();
            internal IReadOnlyList<CCTVCamera> Occupied;
            internal bool Found => Score > float.NegativeInfinity;
            internal bool Useful => Score >= CameraAimDiversityLogic.UsefulSupportScore;
            internal SurfaceMount.Candidate Chosen;
            internal bool Retarget;
            internal float Score;
            internal string Tier;
            internal string RejectReason;
        }

        private static IEnumerator SearchSupportPoseBudgeted(
            Tile tile,
            Bounds box,
            int sortedIndex,
            PlacementParams placementParams,
            PlacementMasks masks,
            PlacementMasks fallbackMasks,
            CameraSemanticContext semantic,
            PlacementPose supportPose,
            CCTVCamera existing,
            SupportCandidateChoice choice,
            Func<bool> shouldYield)
        {
            choice.Score = float.NegativeInfinity;
            choice.RejectReason = null;
            choice.Retarget = false;
            // Tiles outside the base pick set have no prepared landing samples yet.
            var floor = CameraPlacementSafety.PrepareFloorBudgeted(tile, shouldYield);
            while (floor.MoveNext()) yield return floor.Current;
            var panels = choice.Sightlines.Prepare(tile, shouldYield);
            while (panels.MoveNext()) yield return panels.Current;

            if (existing != null)
            {
                if (shouldYield != null && shouldYield()) yield return null;
                if (existing == null) yield break;
                PlacementMasks existingMasks = fallbackMasks.Valid ? fallbackMasks : masks;
                Vector3 normal = existing.PlacementSurfaceNormal;
                float gap = existing.PlacementSurfaceDistanceM;
                Vector3 position = existing.transform.position;
                if (normal.sqrMagnitude < 0.1f && CameraPlacementReviewStore.TryFindReviewedMountSurface(
                        position, Quaternion.Euler(existing.BasePitchDeg, existing.BaseYawDeg, 0f),
                        existingMasks, out RaycastHit support))
                {
                    normal = support.normal.normalized;
                    gap = Vector3.Dot(position - support.point, normal);
                }
                Consider(supportPose, position, normal, existing.MountMode, existing.PlacementCornerId,
                    "support-retarget", existingMasks, choice, true, gap: gap);
                if (choice.Useful) yield break;
            }

            for (int pass = 0; pass < 4; pass++)
            {
                bool expanded = pass >= 2;
                bool relaxed = (pass & 1) != 0;
                if (expanded && !fallbackMasks.Valid) break;
                if (shouldYield != null && shouldYield()) yield return null;
                var search = ChooseSupportCameraCandidateBudgeted(tile, box, sortedIndex,
                    placementParams, expanded ? fallbackMasks : masks, semantic, supportPose, choice,
                    relaxed, expanded, shouldYield);
                while (search.MoveNext()) yield return search.Current;
                if (choice.Useful) yield break;
            }

            Vector3 forward = supportPose.Forward;
            Vector3 right = Vector3.Cross(Vector3.up, forward);
            float floorY = supportPose.Position.y;
            var wall = ChooseEmergencyWallCandidateBudgeted(tile, box, masks, supportPose,
                forward, right, floorY, choice, shouldYield);
            while (wall.MoveNext()) yield return wall.Current;
            if (choice.Useful) yield break;
            var ceiling = ChooseEmergencyCeilingCandidateBudgeted(tile, box, masks, supportPose,
                forward, right, floorY, choice, shouldYield);
            while (ceiling.MoveNext()) yield return ceiling.Current;
            if (choice.Found) yield break;

            // Keep every serviceable ordinary placement, even a low-scoring side view.
            var high = ChooseEmergencyWallCandidateBudgeted(tile, box, masks, supportPose,
                forward, right, floorY, choice, shouldYield, high: true);
            while (high.MoveNext()) yield return high.Current;
        }

        private static IEnumerator ChooseSupportCameraCandidateBudgeted(
            Tile tile, Bounds box, int sortedIndex, PlacementParams placementParams,
            PlacementMasks masks, CameraSemanticContext semantic, PlacementPose supportPose,
            SupportCandidateChoice choice, bool relaxed, bool expanded, Func<bool> shouldYield)
        {
            var search = SurfaceMount.ComputeBudgeted(tile, box, sortedIndex, placementParams, masks,
                semantic, relaxed, false, null, choice.Surface, shouldYield);
            while (search.MoveNext()) yield return search.Current;
            string tier = expanded ? (relaxed ? "support-expanded-relaxed" : "support-expanded")
                : relaxed ? "support-relaxed" : "support-strict";
            foreach (SurfaceMount.Candidate candidate in choice.Surface.Candidates)
            {
                if (shouldYield != null && shouldYield()) yield return null;
                ScoreView(supportPose, candidate, tier, masks, choice, false);
            }
        }

        private static IEnumerator ChooseEmergencyWallCandidateBudgeted(
            Tile tile,
            Bounds box,
            PlacementMasks masks,
            PlacementPose supportPose,
            Vector3 forward,
            Vector3 right,
            float floorY,
            SupportCandidateChoice choice,
            Func<bool> shouldYield,
            bool high = false)
        {
            Vector3 originBase = supportPose.Position + forward * .45f;
            Vector3? supportFloor = null;
            if (high)
            {
                Vector3 stance = StandingPoint(supportPose.InteractionPoint, forward, IsMainframe(supportPose));
                stance.y = floorY;
                var search = CameraPlacementSafety.FindSupportFloorBudgeted(tile, stance, shouldYield,
                    patch => supportFloor = patch);
                while (search.MoveNext()) yield return search.Current;
                originBase = stance + forward * .3f;
            }
            Vector3[] castDirs = high ? new[]
            {
                right, -right,
                (right + forward * .15f).normalized, (-right + forward * .15f).normalized,
                (right + forward * .55f).normalized, (-right + forward * .55f).normalized,
                (right + forward).normalized, (-right + forward).normalized,
                forward,
            } : new[]
            {
                forward,
                (forward + right * 0.45f).normalized,
                (forward - right * 0.45f).normalized,
                right,
                -right,
                -forward,
            };

            for (int i = 0; i < castDirs.Length * (high ? 2 : 1); i++)
            {
                if (shouldYield != null && shouldYield()) yield return null;
                originBase.y = floorY + (high ? (i < castDirs.Length ? 3.6f : 4.2f) : EmergencyWallMountHeightM);
                Vector3 dir = castDirs[i % castDirs.Length];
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

                if (Mathf.Abs(hit.normal.y) >= 0.55f)
                {
                    choice.RejectReason = "emergency-wall-not-vertical";
                    continue;
                }
                if (high && hit.collider.GetComponentInParent<Tile>() != tile)
                {
                    choice.RejectReason = "emergency-wall-foreign-tile";
                    continue;
                }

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
                Consider(supportPose, mountPos, hit.normal.normalized, CameraMountMode.Wall,
                    (high ? 990 : 970) + i, high ? "support-emergency-high" : "support-emergency-wall",
                    masks, choice, false, supportFloor: supportFloor);
            }
        }

        private static IEnumerator ChooseEmergencyCeilingCandidateBudgeted(
            Tile tile,
            Bounds box,
            PlacementMasks masks,
            PlacementPose supportPose,
            Vector3 forward,
            Vector3 right,
            float floorY,
            SupportCandidateChoice choice,
            Func<bool> shouldYield)
        {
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
                Consider(supportPose, mountPos, hit.normal.normalized, CameraMountMode.Ceiling,
                    980 + i, "support-emergency-ceiling", masks, choice, false, SurfaceMount.SurfaceKind.Ceiling);
            }
        }

        // A fixture endpoint hit cannot substitute for seeing the person in front of it.
        private static void Consider(PlacementPose pose, Vector3 position, Vector3 normal,
            CameraMountMode mode, int corner, string tier, PlacementMasks masks,
            SupportCandidateChoice choice, bool retarget, SurfaceMount.SurfaceKind kind = SurfaceMount.SurfaceKind.Wall,
            float gap = SurfaceMount.SurfaceInsetM, Vector3? supportFloor = null)
        {
            Vector3 delta = pose.InteractionPoint - position;
            float distance = delta.magnitude;
            if (distance < 1f || Vector3.Dot(normal, delta) <= 0f) return;
            Quaternion rotation = Quaternion.LookRotation(delta, Vector3.up);
            if (!Physics.Raycast(position, -normal, out RaycastHit hit, gap + 0.08f,
                    masks.MountMask, QueryTriggerInteraction.Ignore) ||
                Mathf.Abs(hit.distance - gap) > 0.08f ||
                !SurfaceMount.TrySupportView(pose.Tile, masks, position, rotation, hit.collider, kind,
                    pose.Position.y, out var gate, supportFloor)) return;
            var candidate = new SurfaceMount.Candidate(position, rotation, gate.Forward, mode, kind, 0f,
                gate.MountHeightAboveFloorM, gate.CenterUsefulDistM, gate.FrustumHits, gate.FrustumVoids,
                gate.FrustumNearWall, normal, hit.collider.name, hit.collider.gameObject.layer, corner, pose.Tile.Bounds.size.y);
            ScoreView(pose, candidate, tier, masks, choice, retarget);
        }

        private static void ScoreView(PlacementPose pose, SurfaceMount.Candidate candidate, string tier,
            PlacementMasks masks, SupportCandidateChoice choice, bool retarget)
        {
            Vector3 position = candidate.WorldPos;
            float score = EvaluateSupportView(position, candidate.WorldRot, pose.InteractionPoint, pose.Position.y,
                pose.Forward, IsMainframe(pose), StartOfRound.Instance.collidersAndRoomMaskAndDefault | masks.SolidMask,
                candidate.FrustumNearWall, choice.Sightlines);
            // A marginal improvement does not warrant an additional security camera.
            if (score <= choice.Score || (choice.Retarget && score < choice.Score + 20f)) return;
            // Camera hitboxes are triggers. Keep their physical bodies separate even
            // when another mask or a neighbouring tile rediscovers the same mount.
            if (!retarget)
            {
                float clearanceSq = 4f * SurfaceMount.CameraBodyOverlapHalfExtentsM.sqrMagnitude;
                foreach (var camera in choice.Occupied)
                    if (camera != null && (camera.transform.position - position).sqrMagnitude < clearanceSq) return;
            }
            choice.Score = score;
            choice.Retarget = retarget;
            choice.Tier = tier;
            choice.Chosen = candidate;
        }

        private static bool IsMainframe(PlacementPose pose) =>
            pose.Source.IndexOf("mainframe", StringComparison.OrdinalIgnoreCase) >= 0;

        private static Vector3 StandingPoint(Vector3 interactionPoint, Vector3 forward, bool mainframe) =>
            mainframe ? interactionPoint : interactionPoint + forward * .65f;

        internal static float EvaluateSupportView(Vector3 position, Quaternion rotation, Vector3 interactionPoint,
            float floorY, Vector3 forward, bool mainframe, int mask, int nearWalls, SupportSightlines sightlines)
        {
            float distance = Vector3.Distance(position, interactionPoint);
            if (distance > QuadCameraAssignment.GetFacilityFarClipPlane(null)) return float.NegativeInfinity;
            Quaternion inverse = Quaternion.Inverse(rotation);
            float tangent = Mathf.Tan(QuadCameraAssignment.GetFacilityFieldOfView() * Mathf.Deg2Rad * 0.5f);
            bool Visible(Vector3 point)
            {
                Vector3 local = inverse * (point - position);
                return local.z > CameraPlacementSafety.FeedNearClipM &&
                    Mathf.Abs(local.x) < local.z * tangent * CameraPlacementSafety.Aspect &&
                    Mathf.Abs(local.y) < local.z * tangent &&
                    !Physics.Linecast(position, point, mask, QueryTriggerInteraction.Ignore) &&
                    !sightlines.Blocked(position, point);
            }

            Vector3 chest = StandingPoint(interactionPoint, forward, mainframe);
            chest.y = floorY + 1.05f;
            Vector3 shoulder = Vector3.Cross(Vector3.up, forward) * 0.22f;
            float facing = Vector3.Dot(forward, (position - interactionPoint).normalized);
            return CameraAimDiversityLogic.SupportScore(distance, Visible(interactionPoint), Visible(chest),
                Visible(chest + Vector3.up * 0.55f), Visible(chest + forward * 1.35f), nearWalls, facing,
                (Visible(chest - shoulder) ? 1 : 0) + (Visible(chest + shoulder) ? 1 : 0));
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

        private static Bounds FallbackBox(Tile tile)
        {
            if (tile == null) return new Bounds(Vector3.zero, Vector3.one);
            Bounds local = tile.Placement != null ? tile.Placement.LocalBounds : tile.Bounds;
            if (local.size.sqrMagnitude < 1e-6f) local = tile.Bounds;
            return local;
        }
    }
}
