using GameNetcodeStuff;
using UnityEngine;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Facility.Cameras.Placement;
using Y4NGZCore.Bindings;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static class RadarCameraSuggestion
    {
        private static float _nextCheck;
        private static string _binding;
        private static bool _watching;
        private static string _holdBinding;
        private static RadarCue<PlayerControllerB, CCTVCamera> _cue;
        internal static CCTVCamera Suggested { get; private set; }
        internal static string Label { get; private set; } = string.Empty;

        internal static void Reset()
        {
            CctvFeedFraming.ClearTake();
            Suggested = null;
            _cue = default;
            _nextCheck = 0f;
            Label = string.Empty;
        }

        internal static void Tick()
        {
            if (Time.unscaledTime < _nextCheck) return;
            _nextCheck = Time.unscaledTime + 0.16f;
            var player = VanillaRadarFeed.FollowedPlayer;
            var active = MonitorFocus.GetActiveCamera();
            var cameras = QuadCameraAssignment.AllAssignedCameras;
            CCTVCamera best = null;
            float high = -1f;
            bool activeVisible = false;
            if (TryBody(player, out var body))
            {
                for (int i = 0; i < cameras.Count; i++)
                {
                    var camera = cameras[i];
                    float score = Score(camera, player, active, body);
                    if (score < 0f) continue;
                    if (camera == active)
                    {
                        activeVisible = true;
                        score *= 1.25f;
                    }
                    if (camera == Suggested) score *= 1.1f;
                    if (score <= high) continue;
                    high = score;
                    best = camera;
                }
            }
            bool watching = best != null && best == active;
            if (!activeVisible) CctvFeedFraming.ClearTake();
            string binding = BindingLabel.Of(MonitorFocus.GetFocusAction(MonitorFocus.FocusAction.Ping));
            string hold = BindingLabel.Of(MonitorFocus.GetFocusAction(MonitorFocus.FocusAction.RadarHold));
            if (ReferenceEquals(best, Suggested) && watching == _watching
                && binding == _binding && hold == _holdBinding && Label.Length != 0)
                return;
            Suggested = best;
            _watching = watching;
            _binding = binding;
            _holdBinding = hold;
            Label = best == null ? "NO VIEW" : RadarViewRules.FormatCameraName(best.ResolvedLabel)
                + (watching ? "  IN VIEW" : "  [" + hold + "+" + binding + "] VIEW");
        }

        internal static bool StageCue(PlayerControllerB player) => _cue.Stage(player, Suggested);
        internal static void Presented() => _cue.Presented();

        internal static int Confirm(out PlayerControllerB player)
        {
            player = VanillaRadarFeed.FollowedPlayer;
            var active = MonitorFocus.GetActiveCamera();
            if (Suggested == null || !_cue.CanConfirm(player, Suggested)
                || !VanillaRadarFeed.IsValidFollowPlayer(player)
                || !TryBody(player, out var body) || Score(Suggested, player, active, body) < 0f) return -1;
            return QuadCameraAssignment.IndexOfCamera(Suggested);
        }

        internal static void Frame(CCTVCamera camera, PlayerControllerB player)
        {
            if (!TryBody(player, out var body)) return;
            float fov = TakeFov(camera, body, camera.Cam.aspect, out _, out _);
            if (fov < CctvFeedFraming.ManualFov(camera)) CctvFeedFraming.Show(camera, fov, player);
        }

        private static float TakeFov(CCTVCamera camera, CctvCrewBody body, float aspect,
            out Vector3 feet, out Vector3 helmet)
        {
            Transform pose = camera.Cam.transform;
            Quaternion inverse = Quaternion.Inverse(pose.rotation);
            feet = inverse * (body.Feet - pose.position);
            helmet = inverse * (body.Helmet - pose.position);
            return CctvFeedFraming.InitialFov(feet, helmet, aspect, CctvFeedFraming.ManualFov(camera),
                CctvFeedFraming.Minimum(CctvFeedFraming.WideFov(camera)));
        }

        internal static bool TryBody(PlayerControllerB player, out CctvCrewBody body)
        {
            body = default;
            if (player == null || player.isPlayerDead || (!player.isPlayerControlled && !player.isHostPlayerObject)
                || !player.gameObject.activeInHierarchy) return false;
            if (!VisibleModel(player.thisPlayerModel) && !VisibleModel(player.thisPlayerModelLOD1)
                && !VisibleModel(player.thisPlayerModelLOD2)) return false;

            Vector3 feet = player.transform.position;
            Transform upper = player.upperSpine;
            Transform chest = upper != null ? upper.Find("spine.003") ?? upper : null;
            Transform head = chest != null ? chest.Find("spine.004") : null;
            float height = player.isCrouching ? 1.1f : 1.65f;
            Vector3 torso = chest != null ? chest.position : feet + Vector3.up * (height * 0.76f);
            Vector3 waist = player.lowerSpine != null ? player.lowerSpine.position : Vector3.Lerp(feet, torso, 0.7f);
            Vector3 helmet = head != null ? head.position : torso + Vector3.up * 0.25f;
            Vector3 right = chest != null ? chest.right : player.transform.right;
            body = new CctvCrewBody(feet, waist, torso, helmet, right * 0.18f);
            return true;

            bool VisibleModel(Renderer model) => model != null && model.enabled && !model.forceRenderingOff &&
                model.gameObject.activeInHierarchy && model.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.ShadowsOnly &&
                (QuadCameraAssignment.GetFacilityCullingMask() & (1 << model.gameObject.layer)) != 0;
        }

        internal static float ConeHalfAngle(CCTVCamera holder)
        {
            bool bound = holder == MonitorFocus.GetActiveCamera();
            return RadarViewRules.HorizontalHalfAngleDegrees(
                bound ? holder.Cam.fieldOfView : MonitorFocus.ResolveFeedFov(holder),
                bound ? holder.Cam.aspect : CameraPlacementSafety.Aspect);
        }

        private static float Score(CCTVCamera holder, PlayerControllerB player, CCTVCamera active, CctvCrewBody body)
        {
            if (holder == null || holder.Cam == null || holder.IsDynamicFeed
                || holder.IsInteriorFeed != player.isInsideFactory || holder.SecurityRemotelyDisabled
                || QuadCameraAssignment.IsFeedSignalLost(holder)) return -1f;

            bool bound = holder == active;
            float score = BodyScore(holder, player, bound, body);
            if (score < 0f) return score;
            float fov = TakeFov(holder, body, bound ? holder.Cam.aspect : CameraPlacementSafety.Aspect,
                out var feet, out var helmet);
            return score * CctvFeedFraming.Readability(feet, helmet, fov);
        }

        internal static float BodyScore(CCTVCamera holder, PlayerControllerB player, bool bound, CctvCrewBody body)
        {
            // Unbound lenses are disabled. Predict the projection used when the slot is bound.
            Camera lens = holder.Cam;
            float fov = bound ? lens.fieldOfView : MonitorFocus.ResolveFeedFov(holder);
            float tangent = Mathf.Tan(fov * Mathf.Deg2Rad * 0.5f);
            float near = bound ? lens.nearClipPlane : CameraPlacementSafety.FeedNearClipM;
            float far = bound ? lens.farClipPlane : QuadCameraAssignment.GetFacilityFarClipPlane(holder);
            float aspect = bound ? lens.aspect : CameraPlacementSafety.Aspect;
            Transform pose = lens.transform;
            Quaternion inverse = Quaternion.Inverse(pose.rotation);
            Vector3 origin = pose.position;
            int mask = StartOfRound.Instance.collidersAndRoomMaskAndDefault | QuadCameraAssignment.GetFacilityCullingMask();
            return CctvCrewBody.Score(Sample(body.Chest), Sample(body.Waist), Sample(body.Helmet),
                Sample(body.Left), Sample(body.Right));

            float Sample(Vector3 point)
            {
                Vector3 local = inverse * (point - origin);
                float score = OperatorRadarNavigation.ViewScore(local.x, local.y, local.z,
                    near, far, local.z * tangent, aspect);
                if (score < 0f) return -1f;
                if (Physics.Linecast(origin, point, out RaycastHit hit, mask, QueryTriggerInteraction.Ignore)
                    && !hit.transform.IsChildOf(player.transform)) return -1f;
                return score;
            }
        }
    }
}
