using System;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Facility.Cameras.Placement;
using Object = UnityEngine.Object;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>#1741: the host's pose for the EXT camera, synced to every peer through the anchor.
    /// <see cref="ProbeSummary"/> and <see cref="PostLateralM"/> are host-only log fields: the anchor
    /// never replicates them.</summary>
    internal readonly struct ExteriorEntranceCameraPose
    {
        internal readonly bool PostMount;
        internal readonly Vector3 MountPosition;
        internal readonly Quaternion AimRotation;
        // Out of the wall (or the post's door-facing side) toward the camera; the visual snaps back along it.
        // A wall-arm mount keeps the WALL normal here: every peer derives the arm from it and the spawn rotation.
        internal readonly Vector3 SurfaceNormal;
        // Ground point under the post; unused for a wall mount.
        internal readonly Vector3 PostBase;
        internal readonly Vector3 DoorPoint;
        internal readonly string WallHitName;
        // Host only, never replicated: "rejects=<wall gate counters>", plus " post=<site counters>" for a post.
        internal readonly string ProbeSummary;
        // Host only, never replicated: the post site's signed offset along the door's lateral axis; 0 for a wall.
        internal readonly float PostLateralM;

        internal ExteriorEntranceCameraPose(
            bool postMount, Vector3 mountPosition, Quaternion aimRotation, Vector3 surfaceNormal,
            Vector3 postBase, Vector3 doorPoint, string wallHitName, string probeSummary, float postLateralM)
        {
            PostMount = postMount;
            MountPosition = mountPosition;
            AimRotation = aimRotation;
            SurfaceNormal = surfaceNormal;
            PostBase = postBase;
            DoorPoint = doorPoint;
            WallHitName = wallHitName;
            ProbeSummary = probeSummary;
            PostLateralM = postLateralM;
        }
    }

    /// <summary>
    /// #1741: one feed-only camera outside the facility's main entrance. The host probes for a wall
    /// mount that sees the door (on an arm when the aim runs along the wall), falls back to a
    /// free-standing post clear of the door, and spawns one <see cref="ExteriorEntranceCameraAnchor"/>
    /// at the mount pose; every peer builds the camera from that anchor. The probe runs on the host
    /// only, so its physics answers never have to agree across peers; the wall-arm decision is the
    /// one rule both sides evaluate (<see cref="UsesWallArm"/>), on the replicated normal and rotation.
    /// </summary>
    internal static class ExteriorEntranceCamera
    {
        internal const string Label = "EXT";
        // Between the dungeon cameras (>= 0) and the ship hull feeds' reserved range (<= -1000000), so no
        // "next index = max + 1" scan moves and every peer agrees on it.
        internal const int CameraIndex = -900000;
        internal const string HolderName = "LethalCCTVCamera_Exterior_EXT";

        // Wall probe, at these heights above the door base: a horizontal fan from 1 m in front of the
        // door, then jamb origins beside it casting back at the facade, so a wall flush with the door
        // (whose hits sit square to the door direction) is still found. Fixed order, no randomness.
        private static readonly float[] ProbeHeightsM = { 2.3f, 2.8f, 3.4f, 4.0f };
        private const float ProbeAngleStepDeg = 10f;
        private const float ProbeOriginOutwardM = 1.0f;
        private static readonly float[] JambSides = { 1f, -1f };
        private static readonly float[] JambOffsetsM = { 1.0f, 1.8f, 2.6f };
        // Turns of a jamb's back-cast (-outward) about up, after the straight one; then +lateral, -lateral.
        private static readonly float[] JambTurnsDeg = { 30f, -30f, 60f, -60f };
        private const float MaxHitDistanceFromDoorM = 6f;
        private const float ProbeCastDistanceM = MaxHitDistanceFromDoorM + ProbeOriginOutwardM;
        // Main thread only.
        private static readonly RaycastHit[] s_probeHits = new RaycastHit[32];
        // A nearest hit this thin along the ray (trim, a facade panel) lets the hit behind it compete too.
        private const float ThinColliderM = 0.15f;
        // A collider under the EntranceTeleport within these bounds is a door part (leaf, frame), never a
        // mount; a bigger one is building.
        private const float DoorPartMaxHorizontalM = 4f;
        private const float DoorPartMaxHeightM = 5f;
        private const float WallNormalMaxAbsY = 0.3f;
        private const float AimTargetHeightM = 1.2f;
        private const float MinAimLengthM = 0.01f;
        // no-view gate. The lens may sit at most this far behind the door plane.
        private const float MaxLensBehindDoorPlaneM = 0.5f;
        // Aim pitch below horizontal: the EXT feed's ApplyOffsets clamps anything steeper up than -5 deg
        // (CCTVCamera.cs:239-254), rotating the feed off the validated pose; 70 deg down is the interior
        // wall pitch gate (SurfaceMount.cs:262-265 MaxPitchDownDeg, private there).
        private const float MinAimPitchDownDeg = -5f;
        private const float MaxAimPitchDownDeg = 70f;
        // The approach point: ground 2 m out from the door, 0.5 m up. A lens-to-approach linecast that
        // stops this close to it still sees it.
        private const float ApproachOutwardM = 2.0f;
        private const float ApproachProbeUpM = 2f;
        private const float ApproachProbeDistanceM = 4f;
        private const float ApproachHeightM = 0.5f;
        private const float ApproachClearRadiusM = 0.5f;
        // Cost (lower wins): distance from the preferred lens height, lateral offset outside the
        // preferred band, and distance from the door.
        private const float PreferredMountHeightM = 2.8f;
        private const float MinPreferredLateralM = 1.0f;
        private const float MaxPreferredLateralM = 2.0f;
        private const float DistancePenaltyPerM = 0.1f;
        // A door-sight linecast that stops this close to the aim target still sees the door.
        private const float DoorAreaRadiusM = 1.0f;
        private const float DoorBaseProbeUpM = 1.5f;
        private const float DoorBaseProbeDistanceM = 4f;

        // Wall arm: the bundled camera head turns at most 30 deg from its mount normal
        // (CCTVCameraVisual.Core.cs:48-49 MaxBundledAimDeltaDeg, private there), so a wall camera whose
        // horizontal aim is further off the wall normal sits on an arm whose end block faces the door.
        private const float WallArmMinAimOffNormalDeg = 30f;
        // An aim this close to the threshold is rejected: peers decide on the spawned transform's
        // forward, which can differ from the host's float path in the last bits.
        private const float WallArmDecisionMarginDeg = 0.1f;
        internal const float WallArmOutM = 0.35f;
        // The arm path linecast starts this far off the wall it leaves.
        private const float WallArmPathStartM = 0.02f;

        // Post fallback: sites 1 m out and 1.6 m, then 2.2 m, to either side, outside the door zone
        // (the door footprint grown by DoorZoneMarginM, and the approach strip straight out of the door).
        private const float PostOutwardM = 1.0f;
        private static readonly float[] PostLateralsM = { 1.6f, -1.6f, 2.2f, -2.2f };
        private const float DoorZoneMarginM = 0.75f;
        private const float ApproachStripHalfWidthM = 0.6f;
        // Footprint around the door point when no door-sized collider sits under the EntranceTeleport: a main
        // entrance opening can be about 3 m wide (LockdownGates.GateMainOpeningFallbackWidth 2.98).
        private const float NominalDoorHalfWidthM = 1.5f;
        private const float NominalDoorHalfDepthM = 0.15f;
        // no-view gate: a wall hit, wall-arm end or lens strictly inside the footprint's lateral interval and
        // nearer the door plane than this is on the door opening (a door leaf or frame the EntranceTeleport does
        // not parent, or the swing of one it does).
        private const float DoorOpeningMaxOffPlaneM = 0.5f;
        internal const float PostHeightM = 2.6f;
        private const float PostPoleWidthM = 0.12f;
        private const float PostCameraHeightM = 2.45f;
        // Pole face to camera; the camera visual's validated snap distance for a post mount.
        internal const float PostCameraStandoffM = 0.2f;
        // Pole (or wall-arm end block) axis to lens.
        internal const float PoleLensOffsetM = PostPoleWidthM * 0.5f + PostCameraStandoffM;
        private const float PostGroundProbeUpM = 2.5f;
        private const float PostGroundProbeDistanceM = 6f;
        private const float PostGroundMaxRiseM = 1.5f;
        private const float PostGroundMinNormalY = 0.6f;
        private const float PostClearRadiusM = 0.2f;
        private const float PostClearBottomM = 0.45f;
        private static readonly Color PostColor = new Color(0x6E / 255f, 0x73 / 255f, 0x78 / 255f, 1f);

        // #1741: the probe's door frame. Lateral = Cross(up, Outward); Approach is the no-view gate's point;
        // DoorMinL..DoorMaxO is the door footprint in this frame (ResolveDoorFootprint), resolved once per probe.
        private readonly struct ProbeFrame
        {
            internal readonly Transform Entrance;
            internal readonly Vector3 Door;
            internal readonly Vector3 Outward;
            internal readonly Vector3 Lateral;
            internal readonly float BaseY;
            internal readonly Vector3 Target;
            internal readonly Vector3 Approach;
            internal readonly float DoorMinL;
            internal readonly float DoorMaxL;
            internal readonly float DoorMinO;
            internal readonly float DoorMaxO;

            internal ProbeFrame(Transform entrance, Vector3 door, Vector3 outward, float baseY, Vector3 target, Vector3 approach)
            {
                Entrance = entrance;
                Door = door;
                Outward = outward;
                Lateral = Vector3.Cross(Vector3.up, outward).normalized;
                BaseY = baseY;
                Target = target;
                Approach = approach;
                ResolveDoorFootprint(entrance, door, outward, Lateral, out DoorMinL, out DoorMaxL, out DoorMinO, out DoorMaxO);
            }
        }

        // #1741: each wall candidate's first failing gate, plus probe rays with no candidate hit.
        private struct WallRejectCounters
        {
            internal int TooFar, NotVertical, NoView, NotStructural, BodyBlocked, DoorBlocked, NoneHit;

            internal string Format() =>
                $"too-far:{TooFar},not-vertical:{NotVertical},no-view:{NoView},not-structural:{NotStructural}," +
                $"body-blocked:{BodyBlocked},door-blocked:{DoorBlocked},none-hit:{NoneHit}";
        }

        // #1741: each post site's first failing check.
        private struct PostRejectCounters
        {
            internal int NoGround, Steep, DoorZone, Blocked;

            internal string Format() => $"no-ground:{NoGround},steep:{Steep},door-zone:{DoorZone},blocked:{Blocked}";
        }

        // The lowest-cost accepted wall candidate so far.
        private struct WallChoice
        {
            internal bool Found;
            internal float Cost;
            internal Vector3 Lens;
            internal Quaternion Rotation;
            internal Vector3 Normal;
            internal Collider Collider;
        }

        private static GameObject _spawnedAnchor;
        private static Material s_postMaterial;

        /// <summary>Host: one attempt per landing. Despawns a leftover anchor first, then spawns
        /// <paramref name="prefab"/> at the resolved pose or logs why there is none.</summary>
        internal static void SpawnForRound(GameObject prefab)
        {
            if (!CctvNetworkRole.IsServer())
                return;

            Cleanup("pre-spawn");
            if (!(SurveillanceBootstrap.Config?.ExteriorEntranceCamera?.Value ?? true))
            {
                LogSkip("config-off");
                return;
            }

            ExteriorEntranceCameraPose pose;
            try
            {
                if (!TryFindOutsideMainEntrance(out EntranceTeleport entrance))
                {
                    LogSkip("no-outside-entrance");
                    return;
                }

                if (!TryResolvePose(entrance, out pose, out string reason))
                {
                    LogSkip(reason);
                    return;
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Exterior entrance camera probe failed: {ex.Message}");
                LogSkip("probe-failed");
                return;
            }

            if (prefab == null)
            {
                LogSkip("prefab-missing");
                return;
            }

            GameObject go = null;
            try
            {
                go = Object.Instantiate(prefab, pose.MountPosition, pose.AimRotation);
                go.SetActive(true);
                go.GetComponent<ExteriorEntranceCameraAnchor>().ConfigureForSpawn(in pose);
                NetworkObject netObject = go.GetComponent<NetworkObject>();
                netObject.Spawn();
                if (!netObject.IsSpawned)
                    throw new InvalidOperationException("NetworkObject did not enter the spawned state.");
            }
            catch (Exception ex)
            {
                if (go != null)
                    Object.Destroy(go);
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Exterior entrance camera spawn failed: {ex.Message}");
                LogSkip("spawn-failed");
                return;
            }

            _spawnedAnchor = go;
            Vector3 aimForward = pose.AimRotation * Vector3.forward;
            string mount = pose.PostMount ? "post" : UsesWallArm(pose.SurfaceNormal, aimForward) ? "wall-arm" : "wall";
            string site = pose.PostMount ? $"postLateral={pose.PostLateralM:F2}" : $"wallHit={pose.WallHitName}";
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] EXTERIOR_CAMERA mount={mount} pos={Format(pose.MountPosition)} " +
                $"aim={Format(aimForward)} door={Format(pose.DoorPoint)} {site} " +
                $"distToDoor={Vector3.Distance(pose.MountPosition, pose.DoorPoint):F2} {pose.ProbeSummary}");
        }

        /// <summary>Host: despawns this round's anchor (every peer then drops its EXT feed in
        /// OnNetworkDespawn). Anywhere else, destroys a tracked instance. Idempotent.</summary>
        internal static void Cleanup(string reason)
        {
            GameObject go = _spawnedAnchor;
            _spawnedAnchor = null;
            if (go == null)
                return;

            try
            {
                NetworkObject netObject = go.GetComponent<NetworkObject>();
                if (netObject != null && netObject.IsSpawned && CctvNetworkRole.IsServer())
                {
                    netObject.Despawn(true);
                    return;
                }

                Object.Destroy(go);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Exterior entrance camera cleanup failed during {reason}: {ex.Message}");
            }
        }

        private static bool TryFindOutsideMainEntrance(out EntranceTeleport entrance)
        {
            entrance = null;
            EntranceTeleport[] entrances = Object.FindObjectsByType<EntranceTeleport>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            for (int i = 0; i < entrances.Length; i++)
            {
                EntranceTeleport candidate = entrances[i];
                if (candidate == null || !candidate.isEntranceToBuilding || candidate.entranceId != 0)
                    continue;
                // An active one wins over an inactive duplicate.
                if (entrance == null || (!entrance.gameObject.activeInHierarchy && candidate.gameObject.activeInHierarchy))
                    entrance = candidate;
            }

            return entrance != null;
        }

        private static bool TryResolvePose(EntranceTeleport entrance, out ExteriorEntranceCameraPose pose, out string reason)
        {
            pose = default;
            Vector3 door = entrance.transform.position;
            Vector3 standing = entrance.entrancePoint != null ? entrance.entrancePoint.position : door;
            Vector3 outward = standing - door;
            outward.y = 0f;
            if (outward.sqrMagnitude < 0.04f)
            {
                outward = entrance.transform.forward;
                outward.y = 0f;
            }
            if (outward.sqrMagnitude < 1e-6f)
            {
                reason = "no-door-facing";
                return false;
            }
            outward.Normalize();
            if (entrance.entrancePoint == null)
                standing = door + outward * ProbeOriginOutwardM;

            PlacementMasks masks = PlacementMask.ResolveExpandedMountFallback(PlacementMask.Resolve(false), false);
            if (masks.MountMask == 0 || masks.SolidMask == 0)
            {
                reason = "no-placement-mask";
                return false;
            }

            float baseY = Physics.Raycast(standing + Vector3.up * DoorBaseProbeUpM, Vector3.down, out RaycastHit baseHit,
                    DoorBaseProbeDistanceM, masks.SolidMask, QueryTriggerInteraction.Ignore)
                ? baseHit.point.y
                : standing.y;
            Vector3 target = new Vector3(door.x, baseY + AimTargetHeightM, door.z);
            var frame = new ProbeFrame(
                entrance.transform, door, outward, baseY, target, ResolveApproachPoint(door, outward, baseY, masks.SolidMask));

            if (TryFindWallMount(in frame, in masks, out pose, out string wallRejects))
            {
                reason = null;
                return true;
            }

            if (TryFindPostMount(in frame, in masks, wallRejects, out pose, out string postRejects))
            {
                reason = null;
                return true;
            }

            reason = $"no-wall-or-post-site rejects={wallRejects} post={postRejects}";
            return false;
        }

        /// <summary>#1741, host and every peer: true when a wall camera aimed along
        /// <paramref name="aimForward"/> needs the wall arm, i.e. its horizontal aim is more than
        /// WallArmMinAimOffNormalDeg off the horizontal <paramref name="wallNormal"/>. False when
        /// either is vertical.</summary>
        internal static bool UsesWallArm(Vector3 wallNormal, Vector3 aimForward) =>
            TryHorizontalAngleDeg(wallNormal, aimForward, out float angleDeg) && angleDeg > WallArmMinAimOffNormalDeg;

        private static bool TryHorizontalAngleDeg(Vector3 a, Vector3 b, out float angleDeg)
        {
            a.y = 0f;
            b.y = 0f;
            if (a.sqrMagnitude < 1e-6f || b.sqrMagnitude < 1e-6f)
            {
                angleDeg = 0f;
                return false;
            }

            angleDeg = Vector3.Angle(a, b);
            return true;
        }

        // Ground under the point ApproachOutwardM out from the door (the door base when there is none),
        // ApproachHeightM up: where a player walks up to the door.
        private static Vector3 ResolveApproachPoint(Vector3 door, Vector3 outward, float baseY, int solidMask)
        {
            Vector3 point = door + outward * ApproachOutwardM;
            point.y = baseY + ApproachProbeUpM;
            float groundY = Physics.Raycast(point, Vector3.down, out RaycastHit ground, ApproachProbeDistanceM,
                    solidMask, QueryTriggerInteraction.Ignore)
                ? ground.point.y
                : baseY;
            return new Vector3(point.x, groundY + ApproachHeightM, point.z);
        }

        // #1741: at each probe height, the front fan, then for each side the jamb origins with their
        // back-casts and lateral casts. The lowest-cost accepted candidate wins; strict < keeps the first
        // of equal costs, so the fixed probe order breaks ties. Every candidate runs the gates up to its
        // first failure, so the reject counters are complete.
        private static bool TryFindWallMount(
            in ProbeFrame frame, in PlacementMasks masks, out ExteriorEntranceCameraPose pose, out string rejects)
        {
            var counters = new WallRejectCounters();
            var best = new WallChoice();
            Vector3 front = frame.Door + frame.Outward * ProbeOriginOutwardM;
            Vector3 back = -frame.Outward;
            int steps = Mathf.RoundToInt(360f / ProbeAngleStepDeg);
            for (int h = 0; h < ProbeHeightsM.Length; h++)
            {
                Vector3 origin = new Vector3(front.x, frame.BaseY + ProbeHeightsM[h], front.z);
                for (int s = 0; s < steps; s++)
                    ProbeRay(origin, Quaternion.AngleAxis(s * ProbeAngleStepDeg, Vector3.up) * frame.Outward,
                        in frame, in masks, ref counters, ref best);

                for (int side = 0; side < JambSides.Length; side++)
                {
                    for (int k = 0; k < JambOffsetsM.Length; k++)
                    {
                        Vector3 jamb = origin + frame.Lateral * (JambSides[side] * JambOffsetsM[k]);
                        ProbeRay(jamb, back, in frame, in masks, ref counters, ref best);
                        for (int t = 0; t < JambTurnsDeg.Length; t++)
                            ProbeRay(jamb, Quaternion.AngleAxis(JambTurnsDeg[t], Vector3.up) * back,
                                in frame, in masks, ref counters, ref best);
                        ProbeRay(jamb, frame.Lateral, in frame, in masks, ref counters, ref best);
                        ProbeRay(jamb, -frame.Lateral, in frame, in masks, ref counters, ref best);
                    }
                }
            }

            rejects = counters.Format();
            if (!best.Found)
            {
                pose = default;
                return false;
            }

            pose = new ExteriorEntranceCameraPose(
                false, best.Lens, best.Rotation, best.Normal, Vector3.zero, frame.Door, best.Collider.name,
                "rejects=" + rejects, 0f);
            return true;
        }

        // One probe ray. The nearest hit is the candidate; a door part never is, so the ray looks one hit
        // past it. A thin nearest hit (trim, a facade panel) is a candidate and lets the next hit compete
        // too. A ray that yields no candidate counts none-hit.
        private static void ProbeRay(
            Vector3 origin, Vector3 direction, in ProbeFrame frame, in PlacementMasks masks,
            ref WallRejectCounters counters, ref WallChoice best)
        {
            int count = Physics.RaycastNonAlloc(origin, direction, s_probeHits, ProbeCastDistanceM,
                masks.MountMask, QueryTriggerInteraction.Ignore);
            SortProbeHitsByDistance(count);
            int index = 0;
            if (index < count && IsDoorPart(s_probeHits[index].collider, frame.Entrance))
                index++;
            if (index >= count || IsDoorPart(s_probeHits[index].collider, frame.Entrance))
            {
                counters.NoneHit++;
                return;
            }

            EvaluateWallCandidate(in s_probeHits[index], in frame, in masks, ref counters, ref best);
            int next = index + 1;
            if (next < count && IsThin(in s_probeHits[index], direction) &&
                !IsDoorPart(s_probeHits[next].collider, frame.Entrance))
                EvaluateWallCandidate(in s_probeHits[next], in frame, in masks, ref counters, ref best);
        }

        // Stable insertion sort of the first count probe hits by distance (count <= 32).
        private static void SortProbeHitsByDistance(int count)
        {
            for (int i = 1; i < count; i++)
            {
                RaycastHit hit = s_probeHits[i];
                int j = i - 1;
                while (j >= 0 && s_probeHits[j].distance > hit.distance)
                {
                    s_probeHits[j + 1] = s_probeHits[j];
                    j--;
                }
                s_probeHits[j + 1] = hit;
            }
        }

        private static bool IsDoorPart(Collider collider, Transform entrance) =>
            collider != null && collider.transform.IsChildOf(entrance) && IsDoorSized(collider.bounds);

        private static bool IsDoorSized(Bounds bounds) =>
            bounds.size.x <= DoorPartMaxHorizontalM && bounds.size.z <= DoorPartMaxHorizontalM &&
            bounds.size.y <= DoorPartMaxHeightM;

        // Thin along the ray: small bounds extent along it, or a panel inside larger bounds whose far face
        // a ray from ThinColliderM past the hit, cast back, meets within ThinColliderM.
        private static bool IsThin(in RaycastHit hit, Vector3 direction)
        {
            Collider collider = hit.collider;
            Vector3 size = collider.bounds.size;
            float extent = Mathf.Abs(direction.x) * size.x + Mathf.Abs(direction.y) * size.y + Mathf.Abs(direction.z) * size.z;
            if (extent < ThinColliderM)
                return true;
            return collider.Raycast(new Ray(hit.point + direction * ThinColliderM, -direction), out _, ThinColliderM);
        }

        // #1741 gates in counter order; a rejected candidate counts only its first failing gate.
        private static void EvaluateWallCandidate(
            in RaycastHit hit, in ProbeFrame frame, in PlacementMasks masks,
            ref WallRejectCounters counters, ref WallChoice best)
        {
            if (Vector3.Distance(hit.point, frame.Door) > MaxHitDistanceFromDoorM)
            {
                counters.TooFar++;
                return;
            }

            Vector3 normal = hit.normal.normalized;
            if (Mathf.Abs(normal.y) >= WallNormalMaxAbsY)
            {
                counters.NotVertical++;
                return;
            }

            if (OnDoorOpening(hit.point, in frame))
            {
                counters.NoView++;
                return;
            }

            if (!TryComputeWallLens(in hit, normal, frame.Target, out Vector3 lens, out Quaternion rotation,
                    out bool wallArm, out Vector3 armEnd) ||
                OnDoorOpening(lens, in frame) || (wallArm && OnDoorOpening(armEnd, in frame)) ||
                !HasEntranceView(lens, rotation, in frame, masks.SolidMask))
            {
                counters.NoView++;
                return;
            }

            if (!SurfaceMount.IsStructuralPatch(in hit, SurfaceMount.WallPatchHalfExtents, masks.MountMask, out _))
            {
                counters.NotStructural++;
                return;
            }

            if (SurfaceMount.BodyOverlapsBlockedCollider(lens, rotation, masks.BodyOverlapMask, hit.collider, out _) ||
                (wallArm && WallArmPathBlocked(in hit, normal, armEnd, lens, masks.SolidMask)))
            {
                counters.BodyBlocked++;
                return;
            }

            if (!SeesDoorArea(lens, frame.Target, masks.SolidMask))
            {
                counters.DoorBlocked++;
                return;
            }

            float height = lens.y - frame.BaseY;
            float lateral = Mathf.Abs(Vector3.Dot(lens - frame.Door, frame.Lateral));
            float cost = Mathf.Abs(height - PreferredMountHeightM) +
                         Mathf.Max(0f, MinPreferredLateralM - lateral) +
                         Mathf.Max(0f, lateral - MaxPreferredLateralM) +
                         DistancePenaltyPerM * Vector3.Distance(lens, frame.Door);
            if (best.Found && !(cost < best.Cost))
                return;

            best.Found = true;
            best.Cost = cost;
            best.Lens = lens;
            best.Rotation = rotation;
            best.Normal = normal;
            best.Collider = hit.collider;
        }

        // #1741 no-view gate on a wall hit, and on the lens and wall-arm end it carries: strictly inside the door
        // footprint's [DoorMinL, DoorMaxL] and within DoorOpeningMaxOffPlaneM of the door plane. IsDoorPart skips
        // only door colliders under the EntranceTeleport; a door mesh elsewhere (the lockdown gate finds the main
        // door by a nearby renderer, LockdownGates.AccumulateEntranceDoorRendererMatches) would otherwise carry the
        // camera. A plain lens sits SurfaceInsetM off a jamb and the arm swings its lens toward the door, so either
        // can hang in front of the door, where a leaf swinging out would hit it.
        private static bool OnDoorOpening(Vector3 point, in ProbeFrame frame)
        {
            Vector3 offset = point - frame.Door;
            float l = Vector3.Dot(offset, frame.Lateral);
            return l > frame.DoorMinL && l < frame.DoorMaxL &&
                   Mathf.Abs(Vector3.Dot(offset, frame.Outward)) < DoorOpeningMaxOffPlaneM;
        }

        // #1741: the one place a wall candidate's lens and aim are made. A plain mount sits SurfaceInsetM
        // off the wall. When UsesWallArm, the arm runs WallArmOutM straight out of the wall and the lens
        // sits PoleLensOffsetM past its end, horizontally toward the target. False (no-view) when the aim
        // degenerates, the lens would pass the target horizontally, or the final aim lands on the other
        // side of (or within WallArmDecisionMarginDeg of) the arm threshold that peers evaluate.
        private static bool TryComputeWallLens(
            in RaycastHit hit, Vector3 normal, Vector3 target,
            out Vector3 lens, out Quaternion rotation, out bool wallArm, out Vector3 armEnd)
        {
            rotation = Quaternion.identity;
            lens = hit.point + normal * SurfaceMount.SurfaceInsetM;
            armEnd = lens;
            wallArm = UsesWallArm(normal, target - lens);
            if (wallArm)
            {
                armEnd = hit.point + normal * WallArmOutM;
                Vector3 facing = target - armEnd;
                facing.y = 0f;
                // Peers rebuild the arm end from the lens and its horizontal aim, which flips when the lens
                // overshoots the target.
                if (facing.magnitude <= PoleLensOffsetM + MinAimLengthM)
                    return false;
                lens = armEnd + facing.normalized * PoleLensOffsetM;
            }

            Vector3 aim = target - lens;
            if (aim.magnitude < MinAimLengthM)
                return false;
            rotation = Quaternion.LookRotation(aim.normalized, Vector3.up);
            Vector3 forward = rotation * Vector3.forward;
            if (TryHorizontalAngleDeg(normal, forward, out float offNormalDeg) &&
                Mathf.Abs(offNormalDeg - WallArmMinAimOffNormalDeg) < WallArmDecisionMarginDeg)
                return false;
            return UsesWallArm(normal, forward) == wallArm;
        }

        // #1741 no-view gate on a lens: not behind the door plane, aim pitch inside the EXT feed's range,
        // and a clear line to the approach point.
        private static bool HasEntranceView(Vector3 lens, Quaternion rotation, in ProbeFrame frame, int solidMask)
        {
            if (Vector3.Dot(lens - frame.Door, frame.Outward) < -MaxLensBehindDoorPlaneM)
                return false;
            Vector3 forward = rotation * Vector3.forward;
            float pitchDownDeg = -Mathf.Asin(Mathf.Clamp(forward.y, -1f, 1f)) * Mathf.Rad2Deg;
            if (pitchDownDeg < MinAimPitchDownDeg || pitchDownDeg > MaxAimPitchDownDeg)
                return false;
            return !Physics.Linecast(lens, frame.Approach, out RaycastHit hit, solidMask, QueryTriggerInteraction.Ignore) ||
                   Vector3.Distance(hit.point, frame.Approach) <= ApproachClearRadiusM;
        }

        // The arm's legs, wall to arm end and arm end to lens, must not cross solid world. The first leg
        // starts just off the wall it leaves and ignores that wall.
        private static bool WallArmPathBlocked(in RaycastHit hit, Vector3 normal, Vector3 armEnd, Vector3 lens, int solidMask)
        {
            if (Physics.Linecast(hit.point + normal * WallArmPathStartM, armEnd, out RaycastHit block, solidMask,
                    QueryTriggerInteraction.Ignore) && !ReferenceEquals(block.collider, hit.collider))
                return true;
            return Physics.Linecast(armEnd, lens, solidMask, QueryTriggerInteraction.Ignore);
        }

        private static bool SeesDoorArea(Vector3 mount, Vector3 target, int solidMask)
        {
            if (!Physics.Linecast(mount, target, out RaycastHit hit, solidMask, QueryTriggerInteraction.Ignore))
                return true;
            return Vector3.Distance(hit.point, target) <= DoorAreaRadiusM;
        }

        // #1741: sites PostOutwardM out at PostLateralsM. Each site counts its first failure (no ground,
        // steep or too high/low, inside the door zone, no room for the pole); the first legal site wins.
        private static bool TryFindPostMount(
            in ProbeFrame frame, in PlacementMasks masks, string wallRejects,
            out ExteriorEntranceCameraPose pose, out string postRejects)
        {
            pose = default;
            var counters = new PostRejectCounters();
            for (int s = 0; s < PostLateralsM.Length; s++)
            {
                float lateral = PostLateralsM[s];
                Vector3 site = frame.Door + frame.Outward * PostOutwardM + frame.Lateral * lateral;
                Vector3 probe = new Vector3(site.x, frame.BaseY + PostGroundProbeUpM, site.z);
                if (!Physics.Raycast(probe, Vector3.down, out RaycastHit ground, PostGroundProbeDistanceM,
                        masks.SolidMask, QueryTriggerInteraction.Ignore))
                {
                    counters.NoGround++;
                    continue;
                }
                if (ground.normal.y < PostGroundMinNormalY || Mathf.Abs(ground.point.y - frame.BaseY) > PostGroundMaxRiseM)
                {
                    counters.Steep++;
                    continue;
                }
                if (InDoorZone(ground.point, in frame))
                {
                    counters.DoorZone++;
                    continue;
                }
                if (Physics.CheckCapsule(
                        ground.point + Vector3.up * PostClearBottomM,
                        ground.point + Vector3.up * (PostHeightM - PostClearRadiusM),
                        PostClearRadiusM,
                        masks.BodyOverlapMask,
                        QueryTriggerInteraction.Ignore))
                {
                    counters.Blocked++;
                    continue;
                }

                // A site is at least 1.6 m from the door horizontally, so neither facing nor aim degenerates.
                Vector3 axis = ground.point + Vector3.up * PostCameraHeightM;
                Vector3 facing = frame.Target - axis;
                facing.y = 0f;
                facing = facing.sqrMagnitude > 1e-4f ? facing.normalized : -frame.Outward;
                Vector3 mount = axis + facing * PoleLensOffsetM;
                postRejects = counters.Format();
                pose = new ExteriorEntranceCameraPose(
                    true, mount, Quaternion.LookRotation((frame.Target - mount).normalized, Vector3.up), facing,
                    ground.point, frame.Door, "none", $"rejects={wallRejects} post={postRejects}", lateral);
                return true;
            }

            postRejects = counters.Format();
            return false;
        }

        // Door footprint in the door frame (lateral l, outward o): the union of the door-sized solid
        // colliders under the EntranceTeleport (itself included), each projected by its eight bounds
        // corners; NominalDoorHalfWidthM by NominalDoorHalfDepthM around the door point when there are none.
        private static void ResolveDoorFootprint(
            Transform entrance, Vector3 door, Vector3 outward, Vector3 lateral,
            out float minL, out float maxL, out float minO, out float maxO)
        {
            minL = minO = float.PositiveInfinity;
            maxL = maxO = float.NegativeInfinity;
            Collider[] colliders = entrance.GetComponentsInChildren<Collider>();
            for (int i = 0; i < colliders.Length; i++)
            {
                Collider collider = colliders[i];
                if (collider == null || collider.isTrigger || !collider.enabled)
                    continue;
                Bounds bounds = collider.bounds;
                if (!IsDoorSized(bounds))
                    continue;
                Vector3 min = bounds.min;
                Vector3 max = bounds.max;
                for (int c = 0; c < 8; c++)
                {
                    Vector3 corner = new Vector3(
                        (c & 1) == 0 ? min.x : max.x, (c & 2) == 0 ? min.y : max.y, (c & 4) == 0 ? min.z : max.z);
                    Vector3 offset = corner - door;
                    float l = Vector3.Dot(offset, lateral);
                    float o = Vector3.Dot(offset, outward);
                    minL = Mathf.Min(minL, l);
                    maxL = Mathf.Max(maxL, l);
                    minO = Mathf.Min(minO, o);
                    maxO = Mathf.Max(maxO, o);
                }
            }

            if (minL > maxL)
            {
                minL = -NominalDoorHalfWidthM;
                maxL = NominalDoorHalfWidthM;
                minO = -NominalDoorHalfDepthM;
                maxO = NominalDoorHalfDepthM;
            }
        }

        // Inside the door footprint grown by DoorZoneMarginM, or in the strip straight out of the door.
        private static bool InDoorZone(Vector3 point, in ProbeFrame frame)
        {
            Vector3 offset = point - frame.Door;
            float l = Vector3.Dot(offset, frame.Lateral);
            float o = Vector3.Dot(offset, frame.Outward);
            if (Mathf.Abs(l) <= ApproachStripHalfWidthM && o >= 0f)
                return true;
            return l >= frame.DoorMinL - DoorZoneMarginM && l <= frame.DoorMaxL + DoorZoneMarginM &&
                   o >= frame.DoorMinO - DoorZoneMarginM && o <= frame.DoorMaxO + DoorZoneMarginM;
        }

        /// <summary>Every peer: the grey pole the post-mounted camera sits on, under
        /// <paramref name="parent"/>. Only the pole keeps a collider, so players cannot walk through it.</summary>
        internal static GameObject BuildPost(Transform parent, Vector3 groundPoint, Vector3 facing)
        {
            facing.y = 0f;
            Quaternion yaw = facing.sqrMagnitude > 1e-6f
                ? Quaternion.LookRotation(facing.normalized, Vector3.up)
                : Quaternion.identity;
            var root = new GameObject("LethalCCTV_ExteriorCameraPost");
            root.transform.SetPositionAndRotation(groundPoint, yaw);
            root.transform.SetParent(parent, worldPositionStays: true);

            Material material = EnsurePostMaterial();
            CreatePostPart(root.transform, "PostPole", new Vector3(0f, PostHeightM * 0.5f, 0f), Quaternion.identity,
                new Vector3(PostPoleWidthM, PostHeightM, PostPoleWidthM), material, keepCollider: true);
            CreatePostPart(root.transform, "PostBasePlate", new Vector3(0f, 0.02f, 0f), Quaternion.identity,
                new Vector3(0.4f, 0.04f, 0.4f), material, keepCollider: false);
            CreatePostPart(root.transform, "PostCap", new Vector3(0f, PostHeightM + 0.02f, 0f), Quaternion.identity,
                new Vector3(0.18f, 0.04f, 0.18f), material, keepCollider: false);
            return root;
        }

        /// <summary>Every peer (#1741): the grey arm a wall-arm camera sits on, under
        /// <paramref name="parent"/>: a plate flush on the wall at <paramref name="wallPoint"/>, a bar out
        /// to <paramref name="armEnd"/> and an end block there turned to <paramref name="facing"/>, its
        /// door-facing face PostCameraStandoffM behind the lens (the post's pole-to-lens layout). No part
        /// keeps a collider, so the arm never blocks players, the door-area linecast or a body overlap.</summary>
        internal static GameObject BuildWallArm(
            Transform parent, Vector3 wallPoint, Vector3 armEnd, Vector3 wallNormal, Vector3 facing)
        {
            Quaternion wallRotation = wallNormal.sqrMagnitude > 1e-6f
                ? Quaternion.LookRotation(wallNormal.normalized, Vector3.up)
                : Quaternion.identity;
            facing.y = 0f;
            Quaternion endRotation = facing.sqrMagnitude > 1e-6f
                ? Quaternion.LookRotation(facing.normalized, Vector3.up)
                : wallRotation;
            var root = new GameObject("LethalCCTV_ExteriorCameraWallArm");
            root.transform.SetPositionAndRotation(wallPoint, wallRotation);
            root.transform.SetParent(parent, worldPositionStays: true);

            Material material = EnsurePostMaterial();
            Vector3 armLocal = root.transform.InverseTransformPoint(armEnd);
            Quaternion barRotation = armLocal.sqrMagnitude > 1e-6f
                ? Quaternion.LookRotation(armLocal, Vector3.up)
                : Quaternion.identity;
            CreatePostPart(root.transform, "WallArmPlate", new Vector3(0f, 0f, 0.015f), Quaternion.identity,
                new Vector3(0.22f, 0.30f, 0.03f), material, keepCollider: false);
            CreatePostPart(root.transform, "WallArmBar", armLocal * 0.5f, barRotation,
                new Vector3(0.08f, 0.08f, armLocal.magnitude), material, keepCollider: false);
            CreatePostPart(root.transform, "WallArmEnd", armLocal, Quaternion.Inverse(root.transform.rotation) * endRotation,
                new Vector3(PostPoleWidthM, 0.30f, PostPoleWidthM), material, keepCollider: false);
            return root;
        }

        private static void CreatePostPart(
            Transform parent, string name, Vector3 localPosition, Quaternion localRotation, Vector3 localScale,
            Material material, bool keepCollider)
        {
            GameObject part = GameObject.CreatePrimitive(PrimitiveType.Cube);
            part.name = name;
            part.transform.SetParent(parent, worldPositionStays: false);
            part.transform.localPosition = localPosition;
            part.transform.localRotation = localRotation;
            part.transform.localScale = localScale;
            Renderer renderer = part.GetComponent<Renderer>();
            if (renderer != null && material != null)
                renderer.sharedMaterial = material;
            if (!keepCollider)
            {
                // Immediately: a deferred Destroy would leave the collider in this frame's physics queries.
                Collider collider = part.GetComponent<Collider>();
                if (collider != null)
                    Object.DestroyImmediate(collider);
            }
        }

        // Lit grey metal. Metallic stays well below 1: a runtime HDRP/Lit material with no mask map
        // and _Metallic = 1 renders as a black mirror where no reflection probe reaches (#733).
        private static Material EnsurePostMaterial()
        {
            if (s_postMaterial != null)
                return s_postMaterial;

            Shader shader = FindFirstSupportedShader("HDRP/Lit", "Standard", "Unlit/Color");
            if (shader == null)
                return null;

            var material = new Material(shader) { name = "LethalCCTV_ExteriorCameraPost", color = PostColor };
            SetColorIfPresent(material, "_BaseColor", PostColor);
            SetColorIfPresent(material, "_Color", PostColor);
            SetColorIfPresent(material, "_UnlitColor", PostColor);
            SetFloatIfPresent(material, "_Metallic", 0.5f);
            SetFloatIfPresent(material, "_Smoothness", 0.35f);
            if (shader.name == "HDRP/Lit")
            {
                try
                {
                    UnityEngine.Rendering.HighDefinition.HDMaterial.ValidateMaterial(material);
                }
                catch (Exception ex)
                {
                    SurveillanceBootstrap.Log?.LogWarning(
                        $"[LethalCCTV] HDMaterial.ValidateMaterial failed for '{material.name}': {ex.Message}");
                }
            }

            s_postMaterial = material;
            return material;
        }

        private static Shader FindFirstSupportedShader(params string[] names)
        {
            for (int i = 0; i < names.Length; i++)
            {
                Shader shader = Shader.Find(names[i]);
                if (shader != null)
                    return shader;
            }

            return Shader.Find("Standard");
        }

        private static void SetColorIfPresent(Material material, string property, Color color)
        {
            if (material.HasProperty(property))
                material.SetColor(property, color);
        }

        private static void SetFloatIfPresent(Material material, string property, float value)
        {
            if (material.HasProperty(property))
                material.SetFloat(property, value);
        }

        private static void LogSkip(string reason)
        {
            SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] EXTERIOR_CAMERA_SKIP reason={reason}");
        }

        internal static string Format(Vector3 value)
        {
            return $"({value.x:F2},{value.y:F2},{value.z:F2})";
        }
    }
}
