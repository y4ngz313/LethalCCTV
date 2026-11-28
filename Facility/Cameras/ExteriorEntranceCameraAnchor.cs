using LethalCCTV.Api;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Cameras.Placement;
using Y4NGZCompany.Facility.Security;
using Y4NGZCompany.ShipSystems.Surveillance;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>
    /// #1741: the host-spawned anchor of the EXT camera outside the main entrance. Its transform is
    /// the camera's mount pose (synced at spawn); the variables say whether the camera stands on a
    /// post and which way its mount surface faces. Every peer, late joiners included, builds the
    /// post, or the wall arm when <see cref="ExteriorEntranceCamera.UsesWallArm"/> holds for the synced
    /// wall normal and spawn rotation, and a local <see cref="CCTVCamera"/> holder in
    /// <see cref="OnNetworkSpawn"/>, and keeps the holder in the station's page order; the holder never
    /// joins the security registry.
    /// </summary>
    public sealed class ExteriorEntranceCameraAnchor : NetworkBehaviour
    {
        private readonly NetworkVariable<bool> _postMount = new NetworkVariable<bool>(false,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<Vector3> _surfaceNormal = new NetworkVariable<Vector3>(Vector3.zero,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<Vector3> _postBase = new NetworkVariable<Vector3>(Vector3.zero,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        // Host only: the probe's pose, written into the variables in OnNetworkSpawn so the spawn
        // message carries them.
        private bool _hasPendingPose;
        private bool _pendingPostMount;
        private Vector3 _pendingSurfaceNormal;
        private Vector3 _pendingPostBase;

        // The post or wall arm this peer built; null for a plain wall mount.
        private GameObject _mountProp;
        private CCTVCamera _holder;
        private bool _feedLogPending;

        internal void ConfigureForSpawn(in ExteriorEntranceCameraPose pose)
        {
            _hasPendingPose = true;
            _pendingPostMount = pose.PostMount;
            _pendingSurfaceNormal = pose.SurfaceNormal;
            _pendingPostBase = pose.PostBase;
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();
            if (IsServer && _hasPendingPose)
            {
                _postMount.Value = _pendingPostMount;
                _surfaceNormal.Value = _pendingSurfaceNormal;
                _postBase.Value = _pendingPostBase;
            }

            BuildLocal();
        }

        public override void OnNetworkDespawn()
        {
            TearDownLocal();
            base.OnNetworkDespawn();
        }

        public override void OnDestroy()
        {
            TearDownLocal();
            base.OnDestroy();
        }

        // Per-frame ensure, as ShipCameraFeeds.Tick does for hull feeds: the ship-phase Unassign, the
        // cameras-ready base Assign and a discarded prepared order all drop supplementary cameras, and
        // the terminal can be bought mid-round. Allocation-free; the membership scan runs only once
        // the station can take the feed.
        private void Update()
        {
            if (_holder == null)
                return;

            bool stationRound = QuadCameraAssignment.HasRoundAssignment || SurveillanceBootstrap.CamerasReadyFollowUpsRunning;
            if (!ShipCameraFeedPolicy.CanAttach(
                    CCTVTerminalUnlockable.IsPurchased(),
                    stationRound,
                    InteriorSupportCameraInjector.SupportInjectionGateOpen()))
                return;

            if (!QuadCameraAssignment.HoldsCamera(_holder))
            {
                // Feed only: never CctvSecurityCameraRegistry, so detection and the alarm rotation skip it.
                QuadCameraAssignment.RegisterSupplementaryCamera(_holder);
                _feedLogPending = true;
            }

            if (!_feedLogPending)
                return;

            // A registration made while a base assignment is pending is queued; report once it pages.
            int feedIndex = QuadCameraAssignment.IndexOfCamera(_holder);
            if (feedIndex < 0)
                return;

            _feedLogPending = false;
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] EXTERIOR_CAMERA_FEED registered label={_holder.ResolvedLabel} feedIndex={feedIndex} " +
                $"security={(CctvSecurityCameraRegistry.Contains(_holder) ? "registered" : "excluded")}");
        }

        private void BuildLocal()
        {
            if (_holder != null)
                return;

            bool postMount = _postMount.Value;
            Vector3 normal = _surfaceNormal.Value;
            if (normal.sqrMagnitude < 1e-6f)
                normal = -transform.forward;
            normal.Normalize();
            // The same rule the host's probe applied to this pose; no extra state to replicate.
            bool wallArm = !postMount && ExteriorEntranceCamera.UsesWallArm(normal, transform.forward);
            Vector3 holderNormal = normal;
            if (postMount)
            {
                _mountProp = ExteriorEntranceCamera.BuildPost(transform, _postBase.Value, normal);
            }
            else if (wallArm)
            {
                // UsesWallArm guarantees a horizontal aim component.
                Vector3 facing = transform.forward;
                facing.y = 0f;
                facing.Normalize();
                Vector3 armEnd = transform.position - facing * ExteriorEntranceCamera.PoleLensOffsetM;
                Vector3 wallPoint = armEnd - normal * ExteriorEntranceCamera.WallArmOutM;
                _mountProp = ExteriorEntranceCamera.BuildWallArm(transform, wallPoint, armEnd, normal, facing);
                holderNormal = facing;
            }

            var go = new GameObject(ExteriorEntranceCamera.HolderName);
            go.transform.SetParent(transform, worldPositionStays: false);
            go.transform.localPosition = Vector3.zero;
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            Camera cam = go.AddComponent<Camera>();
            CCTVCamera holder = go.AddComponent<CCTVCamera>();
            holder.CameraIndex = ExteriorEntranceCamera.CameraIndex;
            holder.DisplayLabel = ExteriorEntranceCamera.Label;
            holder.IsExteriorEntranceFeed = true;
            holder.Cam = cam;
            holder.HdrpData = null;
            holder.MountMode = CameraMountMode.Wall;
            holder.PlacementSource = postMount ? "exterior-post" : wallArm ? "exterior-wall-arm" : "exterior-wall";
            holder.PlacementSurfaceKind = postMount ? "post" : wallArm ? "wall-arm" : "wall";
            holder.PlacementTier = "exterior";
            // The visual snaps back along the synced normal to the validated surface point (the arm's end
            // block faces the door, like the post's pole), the same on every peer, instead of trusting an
            // interior-mask raycast outdoors.
            holder.PlacementSurfaceNormal = holderNormal;
            holder.PlacementSurfaceDistanceM = postMount || wallArm
                ? ExteriorEntranceCamera.PostCameraStandoffM
                : SurfaceMount.SurfaceInsetM;
            // No SafetyEnvelope: the interior pan envelope validates against interior collision only,
            // and ApplyOffsets without one is the pitch clamp alone. No CctvDetectionIndicator: the
            // feed never joins the hostile rotation.
            holder.ConfigureDisabled();
            holder.CaptureBaseline();
            CCTVCameraVisual.AttachTo(holder);
            _holder = holder;
            _feedLogPending = true;
        }

        private void TearDownLocal()
        {
            CCTVCamera holder = _holder;
            _holder = null;
            _feedLogPending = false;
            if (!ReferenceEquals(holder, null))
            {
                // By reference: a holder already destroyed with this object still leaves the order.
                QuadCameraAssignment.RemoveCamera(holder);
                if (holder != null)
                    Destroy(holder.gameObject);
            }

            if (_mountProp != null)
                Destroy(_mountProp);
            _mountProp = null;
        }
    }
}
