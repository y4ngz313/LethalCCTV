using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Holds the local player's camera container at the captured standing or crouched baseline
    /// while the Interactions API finishes restoring the operator rig after CCTV exit. Moving
    /// cameraContainerTransform instead of gameplayCamera keeps gameplayCamera.localPosition
    /// untouched, and the stabilizer stops as soon as the session ends so it never fights
    /// First Person View or vanilla camera motion resuming.
    /// </summary>
    [DefaultExecutionOrder(32000)]
    internal sealed class CCTVLocalCameraPositionStabilizer : MonoBehaviour
    {
        private PlayerControllerB _player;
        private Transform _playerRoot;
        private Transform _cameraContainerTransform;
        private Vector3 _containerPlayerLocalPosition;
        private bool _holdingWhileSessionActive;
        private bool _stopped;

        internal bool IsStopped => _stopped;

        internal void Initialize(
            PlayerControllerB player,
            Transform playerRoot,
            Transform cameraContainerTransform,
            Vector3 containerPlayerLocalPosition)
        {
            if (_stopped)
                return;

            _player = player;
            _playerRoot = playerRoot;
            _cameraContainerTransform = cameraContainerTransform;
            _containerPlayerLocalPosition = containerPlayerLocalPosition;
            _holdingWhileSessionActive = false;
            enabled = true;
        }

        internal void HoldWhileSessionActive()
        {
            if (_stopped)
                return;

            _holdingWhileSessionActive = true;
            enabled = true;
        }

        internal void ApplyNow()
        {
            if (_stopped || _playerRoot == null || _cameraContainerTransform == null)
                return;

            Vector3 targetWorld = _playerRoot.TransformPoint(_containerPlayerLocalPosition);
            Vector3 delta = CctvCameraStabilizerMath.ComputeContainerWorldDelta(
                _cameraContainerTransform.position,
                targetWorld);
            _cameraContainerTransform.position += delta;
        }

        internal void StopNow()
        {
            if (_stopped)
                return;

            _stopped = true;
            _holdingWhileSessionActive = false;
            enabled = false;
            UnityEngine.Object.Destroy(this);
        }

        private void LateUpdate()
        {
            if (_stopped || !_holdingWhileSessionActive)
                return;

            if (_player == null || !Y4NGZPlayerAnimationBridge.IsLocalSessionActive(_player))
            {
                StopNow();
                return;
            }

            ApplyNow();
        }
    }
}
