using System;
using System.Collections.Generic;
using DunGen;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Facility.Cameras.Placement;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Facility.Security;
using Y4NGZCompany.ShipSystems.Surveillance;

namespace Y4NGZCompany.Facility.Cameras
{
    internal static class SupportCameraSync
    {
        private static readonly SupportCameraReplay Replay = new SupportCameraReplay();
        private static readonly List<SupportCameraPose> Decisions = new List<SupportCameraPose>();
        private static readonly List<CCTVCamera> Added = new List<CCTVCamera>();
        private static readonly List<Action> Restore = new List<Action>();
        private static readonly Dictionary<ulong, ulong> Requests = new Dictionary<ulong, ulong>();
        private static CctvMessageChannel<ulong> _request;
        private static CctvMessageChannel<SupportCameraSnapshot> _response;
        private static IReadOnlyList<CCTVCamera> _base;
        private static Vector3[] _basePositions;
        private static Dungeon _dungeon;
        private static float _nextPull;
        private static int _attempts;
        private static bool _settled, _orderDirty;
        // Added cameras still waiting for the view limit every other camera has.
        private static readonly Queue<CCTVCamera> Unlimited = new Queue<CCTVCamera>();
        private const double LimitBudgetMs = 1.0;
        private static System.Collections.IEnumerator _limiting;

        internal static void Initialize()
        {
            _request = new CctvMessageChannel<ulong>("y4ngz_cctv_support_pull_v1",
                (writer, ticket) => writer.WriteValueSafe(ticket), ReadTicket, OnRequest, null);
            _response = new CctvMessageChannel<SupportCameraSnapshot>("y4ngz_cctv_support_v2",
                SupportCameraSnapshot.Write, SupportCameraSnapshot.Read, null, OnSnapshot);
        }

        internal static void Shutdown()
        {
            Reset();
            _request?.Shutdown();
            _response?.Shutdown();
        }

        private static ulong ReadTicket(FastBufferReader reader)
        {
            reader.ReadValueSafe(out ulong ticket);
            return reader.Position == reader.Length ? ticket : 0;
        }

        internal static void BaseReady(IReadOnlyList<CCTVCamera> cameras)
        {
            _base = cameras;
            _basePositions = MountPositions(cameras);
            Dungeon dungeon = RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
            if (!ReferenceEquals(_dungeon, null) && !ReferenceEquals(_dungeon, dungeon)) ResetDecisions();
            _dungeon = dungeon;
            if (_dungeon == null) return;
            if (!CctvNetworkRole.IsServer())
                Replay.Begin(StartOfRound.Instance.randomMapSeed);
            else if (Decisions.Count != 0)
            {
                // The same dungeon may raise its finished event again. The host fixture pass
                // only runs once, so restore its accepted mounts against the rebuilt holders.
                int next = cameras.Count;
                foreach (SupportCameraPose pose in Decisions)
                {
                    if ((pose.Retarget ? pose.Index >= cameras.Count : pose.Index != next++) || !Matches(pose))
                    {
                        Decisions.Clear();
                        CompleteHostPass();
                        return;
                    }
                }
                foreach (SupportCameraPose pose in Decisions) Apply(pose);
            }
            if (_settled) CompleteHostPass();
        }

        internal static void BeforeRebuild()
        {
            Replay.Reset();
            _base = null;
            _orderDirty = false;
            _nextPull = 0;
            _attempts = 0;
            ClearMaterialized();
        }

        internal static void Reset()
        {
            ResetDecisions();
            BeforeRebuild();
        }

        private static void ResetDecisions()
        {
            _dungeon = null;
            _settled = false;
            Requests.Clear();
            Decisions.Clear();
        }

        private static void ClearMaterialized()
        {
            Unlimited.Clear();
            _limiting = null;
            foreach (Action restore in Restore) restore();
            Restore.Clear();
            foreach (CCTVCamera camera in Added)
            {
                CctvSecurityCameraRegistry.UnregisterCamera(camera);
                QuadCameraAssignment.RemoveCamera(camera);
                if (camera != null)
                    UnityEngine.Object.Destroy(camera.gameObject);
            }
            Added.Clear();
        }

        internal static void CompleteHostPass()
        {
            _settled = true;
            if (_base == null) return;
            foreach (var pair in Requests)
                Reply(pair.Key, pair.Value);
            Requests.Clear();
        }

        private static void OnRequest(ulong ticket, ulong sender)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (ticket == 0 || network == null || !network.IsServer || StartOfRound.Instance == null ||
                (int)ticket != StartOfRound.Instance.randomMapSeed ||
                !network.ConnectedClients.ContainsKey(sender) || sender == network.LocalClientId)
                return;
            if (_settled && _base != null) Reply(sender, ticket);
            else Requests[sender] = ticket;
        }

        private static void Reply(ulong client, ulong ticket)
        {
            if (_base == null || StartOfRound.Instance == null ||
                (int)ticket != StartOfRound.Instance.randomMapSeed ||
                !NetworkManager.Singleton.ConnectedClients.ContainsKey(client))
                return;

            _response.SendClient(client, new SupportCameraSnapshot
            {
                Ticket = ticket, BaseCount = _base.Count, BasePositions = _basePositions, Poses = Decisions.ToArray()
            });
        }

        private static void OnSnapshot(SupportCameraSnapshot snapshot)
        {
            if (_base == null || _dungeon == null || !Replay.Waiting || snapshot == null || snapshot.Ticket != Replay.Ticket)
                return;
            int differs = SupportCameraSnapshot.FirstDifference(snapshot.BasePositions, _basePositions);
            if (differs >= 0)
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] CAMERA_PEER_MISMATCH host={snapshot.BaseCount} client={_base.Count} " +
                    $"first={differs}: this client placed its cameras differently from the host, " +
                    "so feeds and alarms may not line up. Usual causes: different mod versions, a local camera " +
                    "placement file, or contract objectives that reached this client late.");
            else
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] CAMERA_PEER_MATCH cameras={_base.Count}");
            if (!Replay.Accept(snapshot, _base.Count, Matches))
            {
                Replay.Reset();
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Support camera replay rejected a mismatched dungeon or base assignment.");
            }
        }

        private static Vector3[] MountPositions(IReadOnlyList<CCTVCamera> cameras)
        {
            var positions = new Vector3[cameras.Count];
            for (int i = 0; i < positions.Length; i++)
                if (cameras[i] != null) positions[i] = cameras[i].transform.position;
            return positions;
        }

        private static bool Matches(SupportCameraPose pose)
        {
            var tiles = _dungeon.AllTiles;
            if (pose.Tile >= tiles.Count || tiles[pose.Tile] == null) return false;
            if (!pose.Retarget) return true;
            CCTVCamera camera = _base[pose.Index];
            return camera != null && camera.Cam != null && camera.CameraIndex == pose.Index &&
                   camera.OwningTile == tiles[pose.Tile];
        }

        internal static void Tick()
        {
            if (_base == null || _dungeon == null) return;
            LimitAddedViews();
            if (_orderDirty && !_settled && CctvNetworkRole.IsServer()) return;
            if (Replay.Waiting && Time.unscaledTime >= _nextPull)
            {
                // An early pull is held by the server until placement settles. Back off for
                // slow registration, then stop talking to a host without this channel.
                _nextPull = Time.unscaledTime + 5f;
                if (++_attempts >= 4) _nextPull = float.PositiveInfinity;
                _request.SendServer(Replay.Ticket);
            }

            if (!_orderDirty && Replay.Pending == null && QuadCameraAssignment.AllAssignedCameras != null) return;
            if (StartOfRound.Instance == null || StartOfRound.Instance.inShipPhase || StartOfRound.Instance.shipIsLeaving ||
                SurveillanceBootstrap.CamerasReadyFollowUpsRunning || !InteriorSupportCameraInjector.SupportInjectionGateOpen() ||
                QuadMonitor.QuadRTs == null || !CCTVTerminalUnlockable.IsPurchased()) return;

            // A purchase can arrive after the cameras-ready coroutine gave up its base assignment.
            bool assign = QuadCameraAssignment.AllAssignedCameras == null;
            if (assign)
                QuadCameraAssignment.Assign(_base);

            SupportCameraSnapshot pending = Replay.TakeReady(QuadCameraAssignment.AllAssignedCameras != null, Matches);
            if (pending != null)
            {
                try
                {
                    foreach (SupportCameraPose pose in pending.Poses)
                        Apply(pose);
                }
                catch
                {
                    ClearMaterialized();
                    _orderDirty = false;
                    throw;
                }
                SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] SUPPORT_CAMERA_REPLAY base={_base.Count} poses={pending.Poses.Length} added={Added.Count}");
            }
            if (_orderDirty || (assign && Added.Count != 0))
            {
                QuadCameraAssignment.ApplySupportOrder(Added);
                _orderDirty = false;
                assign = true;
            }
            if (assign)
                CCTVMonitorFeedSync.ApplyFeedToDisplay();
        }

        // A client has no floor for the rooms of the added cameras, so it is built in slices of a
        // millisecond a frame; on the host the support search already built it.
        private static void LimitAddedViews()
        {
            if (_limiting == null)
            {
                if (Unlimited.Count == 0) return;
                _limiting = LimitView(Unlimited.Dequeue());
            }
            if (!_limiting.MoveNext()) _limiting = null;
        }

        private static System.Collections.IEnumerator LimitView(CCTVCamera camera)
        {
            if (camera == null) yield break;
            long slice = System.Diagnostics.Stopwatch.GetTimestamp();
            long budget = (long)(LimitBudgetMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            System.Collections.IEnumerator floor = CameraPlacementSafety.PrepareFloorBudgeted(camera.OwningTile,
                () => System.Diagnostics.Stopwatch.GetTimestamp() - slice >= budget);
            while (floor.MoveNext())
            {
                yield return null;
                slice = System.Diagnostics.Stopwatch.GetTimestamp();
            }
            if (camera == null) yield break;
            // A resting view that fails the shared gate (an emergency mount) keeps the plain angle
            // clamp: a limit around it would hold the camera still for the whole round.
            if (CameraPlacementSafety.TryEnvelope(camera.OwningTile, camera.transform.position,
                Quaternion.Euler(camera.BasePitchDeg, camera.BaseYawDeg, 0f), out CameraPanEnvelope envelope, out string reason))
                camera.SafetyEnvelope = envelope;
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] SUPPORT_VIEW_LIMIT cam={camera.CameraIndex} limited={envelope != null} reason={reason ?? "none"}");
        }

        internal static List<CCTVCamera> CameraSnapshot()
        {
            var snapshot = new List<CCTVCamera>(_base);
            snapshot.AddRange(Added);
            return snapshot;
        }

        internal static bool CanPlace => CctvNetworkRole.IsServer() && _base != null && _dungeon != null &&
                                         !_settled && Decisions.Count < SupportCameraSnapshot.Limit;

        internal static CCTVCamera Place(Tile tile, SupportCameraPose pose)
        {
            if (!CanPlace || (pose.Retarget ? pose.Index >= _base.Count : pose.Index != _base.Count + Added.Count))
                return null;
            foreach (var decision in Decisions)
                if (decision.Index == pose.Index) return null;
            var tiles = _dungeon.AllTiles;
            for (int i = 0; i < tiles.Count; i++)
            {
                if (tiles[i] != tile) continue;
                pose.Tile = i;
                pose.Fov = QuadCameraAssignment.GetFacilityFieldOfView();
                if (!pose.Valid || !Matches(pose)) return null;
                CCTVCamera holder = Apply(pose);
                Decisions.Add(pose);
                return holder;
            }
            return null;
        }

        private static CCTVCamera Apply(SupportCameraPose pose)
        {
            CCTVCamera holder = pose.Retarget ? _base[pose.Index] :
                InteriorSupportCameraInjector.InstantiateAtPose(_dungeon.AllTiles[pose.Tile], pose);
            if (pose.Retarget)
            {
                Vector3 position = holder.transform.position;
                Quaternion baseline = Quaternion.Euler(holder.BasePitchDeg, holder.BaseYawDeg, 0);
                var envelope = holder.SafetyEnvelope;
                float yaw = holder.YawOffsetDeg, pitch = holder.PitchOffsetDeg;
                string source = holder.PlacementSource;
                float fov = holder.Cam.fieldOfView;
                Restore.Add(() =>
                {
                    if (holder == null || holder.Cam == null) return;
                    holder.transform.SetPositionAndRotation(position, baseline);
                    holder.CaptureBaseline();
                    holder.SafetyEnvelope = envelope;
                    holder.YawOffsetDeg = yaw;
                    holder.PitchOffsetDeg = pitch;
                    holder.ApplyOffsets();
                    holder.PlacementSource = source;
                    holder.SupportFov = null;
                    holder.Cam.fieldOfView = fov;
                });
            }
            else Added.Add(holder);
            holder.transform.SetPositionAndRotation(pose.Position, pose.Rotation);
            holder.CaptureBaseline();
            holder.SupportFov = pose.Fov;
            holder.Cam.fieldOfView = MonitorFocus.ResolveFeedFov(holder);
            holder.PlacementSource = pose.Retarget ? "support-retarget" : "support";
            if (!pose.Retarget)
            {
                CctvSecurityCameraRegistry.RegisterSupplementaryCamera(holder);
                Unlimited.Enqueue(holder);
            }
            else
            {
                // Offsets and cached safe sectors are relative to the previous baseline.
                holder.YawOffsetDeg = holder.PitchOffsetDeg = 0f;
                holder.SafetyEnvelope = new CameraPanEnvelope(holder.OwningTile, pose.Position, pose.Rotation,
                    QuadCameraAssignment.GetFacilityFarClipPlane(holder));
            }
            _orderDirty = true;
            return holder;
        }
    }
}
