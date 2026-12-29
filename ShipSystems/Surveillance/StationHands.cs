using System;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    // Interactions calls this after the clip, rig constraints and player LateUpdate.
    // The overlay owns the callback and restores CameraContainer on teardown.
    internal sealed class StationHands
    {
        private readonly PlayerControllerB _player;
        private readonly Transform _anchor, _eye, _screenCenter;
        private readonly Func<StationPose> _sample;
        private readonly Arm[] _arms;
        private readonly bool _keyboard;
        private readonly float _entryCameraPitch;
        private float _exitStartWorldPitch;
        private bool _hasExitStartWorldPitch;

        internal StationHands(PlayerControllerB player, Transform anchor, bool local, bool keyboard,
            Func<StationPose> sample, float entryCameraPitch = 0f, Transform screenCenter = null)
        {
            _player = player;
            _anchor = anchor;
            _sample = sample;
            _keyboard = keyboard;
            _entryCameraPitch = entryCameraPitch;
            _screenCenter = screenCenter;
            _exitStartWorldPitch = entryCameraPitch;
            Transform rig = player.playerBodyAnimator.transform;
            if (local) _eye = rig.Find("CameraContainer");
            _arms = new Arm[(local ? 2 : 1) * (keyboard ? 2 : 1)];
            int index = 0;
            for (int i = 0; i < (local ? 2 : 1); i++)
            {
                Transform chest = rig.Find(i == 0 ? "spine/spine.001/spine.002/spine.003"
                    : "ScavengerModelArmsOnly/metarig/spine.003");
                if (chest == null) continue;
                _arms[index++] = new Arm(chest, anchor, i == 1, keyboard, true);
                if (keyboard) _arms[index++] = new Arm(chest, anchor, i == 1, true, false);
            }
        }

        public void Apply<TFrame>(TFrame frame)
        {
            if (_player == null || !_player.isPlayerControlled || _player.isPlayerDead || _anchor == null) return;
            StationPose pose = _sample();
            if (_eye != null && !_keyboard)
                MonitorFocus.ApplyOverlayEntryPitch(_player, _eye);
            bool visorNeedsSnap = false;
            if (_eye != null && pose.Framing > 0f)
            {
                // Cap forward travel at the settled eye. Leave the animated height,
                // pitch, glance, camera parent and field of view alone.
                Vector3 forward = _anchor.forward;
                float depth = Vector3.Dot(_eye.position - _anchor.position, forward);
                float pullback = pose.Pullback(_keyboard, depth);
                if (pullback > 0f)
                {
                    _eye.position -= forward * pullback;
                    visorNeedsSnap = true;
                }
            }
            if (_eye != null && _keyboard && ApplyMainframeCameraPitch(pose))
                visorNeedsSnap = true;
            if (visorNeedsSnap)
                MonitorFocus.SnapLocalVisorToCameraTarget(_player, _keyboard ? "mainframe-overlay" : "station-overlay");
            if (pose.Contact <= 0f) return;
            Vector3? grip = _keyboard ? null : Y4NGZPlayerAnimationBridge.ResolveLeverGripPoint();
            if (!_keyboard && !grip.HasValue) return;
            foreach (Arm arm in _arms)
                arm?.Apply(_anchor, grip, pose.Contact);
        }

        // Cancels the Mainframe_Station_Enter CameraContainer keyboard glance (+24 deg)
        // against child cameraUp so entering while looking down never overshoots downward,
        // and levels the view smoothly onto MainframeScreenCenter so OPERATOR CONSOLE stays
        // framed below the helmet visor brow.
        private bool ApplyMainframeCameraPitch(in StationPose pose)
        {
            Camera gameplayCamera = _player.gameplayCamera;
            Transform camera = gameplayCamera != null ? gameplayCamera.transform : null;
            if (camera == null || camera.parent != _eye)
                return false;

            float desiredWorldPitch;
            if (pose.Release > 0f)
            {
                float exitStart = _hasExitStartWorldPitch ? _exitStartWorldPitch : _entryCameraPitch;
                desiredWorldPitch = StationPose.MainframeExitWorldPitch(exitStart, pose.Release);
            }
            else
            {
                float screenPitch = ResolveMainframeScreenPitch();
                desiredWorldPitch = StationPose.MainframeWorldPitch(_entryCameraPitch, screenPitch, pose.Approach);
                _exitStartWorldPitch = desiredWorldPitch;
                _hasExitStartWorldPitch = true;
            }

            float containerPitch = MonitorFocus.GetSignedCameraPitchDegrees(_eye.rotation);
            float localPitch = StationPose.CompensatedLocalPitch(desiredWorldPitch, containerPitch);
            _player.cameraUp = localPitch;
            Vector3 local = camera.localEulerAngles;
            camera.localEulerAngles = new Vector3(localPitch, local.y, local.z);
            return true;
        }

        private float ResolveMainframeScreenPitch()
        {
            if (_screenCenter == null || _eye == null)
                return 0f;
            Vector3 toScreen = _screenCenter.position - _eye.position;
            float planar = Mathf.Sqrt(toScreen.x * toScreen.x + toScreen.z * toScreen.z);
            return StationPose.TargetPitchDegrees(toScreen.y, planar);
        }

        private sealed class Arm
        {
            private readonly Transform _upper, _lower, _hand, _home, _target, _index, _middle;
            private readonly bool _firstPerson, _left;
            private readonly Vector3 _palm;

            internal Arm(Transform chest, Transform anchor, bool firstPerson, bool keyboard, bool left)
            {
                _firstPerson = firstPerson;
                _left = left;
                string side = left ? "L" : "R";
                _hand = chest.Find($"shoulder.{side}/arm.{side}_upper/arm.{side}_lower/hand.{side}");
                if (_hand == null) return;
                _lower = _hand.parent;
                _upper = _lower.parent;
                if (!keyboard)
                {
                    _palm = OperatorAnimSession.MeasureLeftPalm(_hand, out _);
                    return;
                }

                string arm = left ? "Left" : "Right";
                if (anchor.parent != null) _home = anchor.parent.Find($"Mainframe{arm}HandHome");
                _target = chest.Find(firstPerson ? $"RigArms/{arm}Arm/Arms{arm}Arm_target" : $"{arm}Arm_target");
                _index = _hand.Find($"finger2.{side}/finger2.{side}.001/finger2.{side}.001_end");
                _middle = _hand.Find($"finger3.{side}/finger3.{side}.001/finger3.{side}.001_end");
            }

            internal void Apply(Transform anchor, Vector3? grip, float weight)
            {
                if (_hand == null || _lower == null || _upper == null) return;
                bool keyboard = !grip.HasValue;
                Vector3 outward = _left ? -anchor.right : anchor.right;
                Vector3 up = anchor.up;
                Vector3 forward = anchor.forward;
                float pitch = keyboard ? (_firstPerson ? 3f : 6f) : (_firstPerson ? 4f : 10f);
                Vector3 heading = (forward - outward * (keyboard ? 0.24f : 0.65f)).normalized;
                Vector3 contact;
                if (keyboard)
                {
                    if (_home == null || _index == null || _middle == null || _target == null) return;
                    // Retain the clip's lateral travel and key dip relative to its idle target.
                    Vector3 key = _target.localPosition;
                    float travel = key.x - (_firstPerson ? (_left ? 1.081f : 1.331f) : (_left ? -0.190f : 0.188f));
                    float lift = key.y - (_firstPerson ? 1.704f : (_left ? -0.048f : -0.052f));
                    contact = _home.position + anchor.right * Mathf.Clamp(travel, -0.04f, 0.04f)
                        + up * StationPose.PadOffset(lift);
                }
                else
                {
                    contact = grip.Value + CCTVOperatorStation.LeverGripUp * OperatorAnimSession.ApiLeverGripPalmOffsetMeters;
                }

                Vector3 shoulder = _upper.position;
                float upper = Vector3.Distance(shoulder, _lower.position);
                float lower = Vector3.Distance(_lower.position, _hand.position);
                if (upper < 0.01f || lower < 0.01f) return;
                Vector3 elbow = default, wrist = default;
                Quaternion rotation = default;
                // Refine the palm offset as the fingers turn in line with the forearm.
                for (int pass = 0; pass < 3; pass++)
                {
                    Quaternion flat = CctvControlGeometry.PalmDown(up, heading);
                    rotation = Quaternion.AngleAxis(pitch, Vector3.Cross(up, heading)) * flat;
                    if (keyboard)
                    {
                        Quaternion turn = rotation * Quaternion.Inverse(_hand.rotation);
                        Vector3 index = turn * (_index.position - _hand.position);
                        Vector3 middle = turn * (_middle.position - _hand.position);
                        Vector3 pad = Vector3.Dot(index - middle, up) < 0f ? index : middle;
                        wrist = contact - forward * Vector3.Dot(pad, forward) - up * Vector3.Dot(pad, up)
                            // The full-body shoulders sit farther forward. Its more
                            // inward forearms need wider wrists to separate the index fingers.
                            + outward * (_firstPerson ? 0.03f : 0.105f);
                    }
                    else wrist = contact - rotation * _palm;

                    Vector3 aim = (wrist - shoulder).normalized;
                    Vector3 pole = Vector3.ProjectOnPlane(outward - up * 0.65f, aim).normalized;
                    if (pole.sqrMagnitude < 0.5f) return;
                    float reach = Mathf.Clamp(Vector3.Distance(shoulder, wrist),
                        Mathf.Abs(upper - lower) + 0.0001f, upper + lower - 0.0001f);
                    StationPose.ElbowCircle(upper, lower, reach, out float along, out float radius);
                    elbow = shoulder + aim * along + pole * radius;
                    wrist = shoulder + aim * reach;
                    Vector3 forearm = (wrist - elbow).normalized;
                    heading = Vector3.ProjectOnPlane(forearm + forward * (keyboard ? 0.40f : 0.3f), up).normalized;
                    float slope = Mathf.Asin(Mathf.Clamp(Vector3.Dot(forearm, -up), -1f, 1f)) * Mathf.Rad2Deg;
                    pitch = Mathf.Clamp(pitch, slope - 18f, slope + 18f);
                }

                // Blend local rotations only. The clip keeps every finger curve and
                // the next Animator evaluation owns the unmodified chains again.
                Quaternion a = _upper.localRotation, b = _lower.localRotation, c = _hand.localRotation;
                _upper.rotation = Quaternion.FromToRotation(_lower.position - shoulder, elbow - shoulder) * _upper.rotation;
                _lower.rotation = Quaternion.FromToRotation(_hand.position - _lower.position, wrist - _lower.position) * _lower.rotation;
                _hand.rotation = rotation;
                _upper.localRotation = Quaternion.Slerp(a, _upper.localRotation, weight);
                _lower.localRotation = Quaternion.Slerp(b, _lower.localRotation, weight);
                _hand.localRotation = Quaternion.Slerp(c, _hand.localRotation, weight);
            }
        }
    }
}
