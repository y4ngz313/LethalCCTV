using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal sealed partial class OperatorAnimSession
    {
        private bool IsRightHandActionPressWindowActive()
        {
            return _buttonPressLayerUntil > 0f && Time.unscaledTime < _buttonPressLayerUntil &&
                (Y4NGZPlayerAnimationBridge.IsBlueRightHandAction(_buttonPressActionId) ||
                 Y4NGZPlayerAnimationBridge.IsGreenRightHandAction(_buttonPressActionId));
        }

        private static float Smooth01(float value)
        {
            value = Mathf.Clamp01(value);
            return value * value * (3f - 2f * value);
        }

        private bool TryResolveCurrentHandRestPoses(
            out Vector3 leftPosition,
            out Quaternion leftRotation,
            out Vector3 rightPosition,
            out Quaternion rightRotation)
        {
            leftPosition = Vector3.zero;
            leftRotation = Quaternion.identity;
            rightPosition = Vector3.zero;
            rightRotation = Quaternion.identity;
            Camera camera = Player != null ? Player.gameplayCamera : null;
            if (camera == null)
                return false;

            // Flatten the gameplay-camera forward vector to world up, fall back
            // to camera up, player forward, then world forward, and respect
            // ShoulderAnchorIgnoresCameraPitch.
            Transform cameraTransform = camera.transform;
            Vector3 flattenedForward = Vector3.ProjectOnPlane(
                cameraTransform.forward,
                Vector3.up);
            if (flattenedForward.sqrMagnitude < 0.0001f)
            {
                flattenedForward = Vector3.ProjectOnPlane(
                    cameraTransform.up,
                    Vector3.up);
            }
            if (flattenedForward.sqrMagnitude < 0.0001f && Player != null)
                flattenedForward = Player.transform.forward;
            if (flattenedForward.sqrMagnitude < 0.0001f)
                flattenedForward = Vector3.forward;

            Quaternion yawFlattenedCameraRotation = Quaternion.LookRotation(
                flattenedForward.normalized,
                Vector3.up);
            Quaternion restFrameRotation =
                Y4NGZPlayerAnimationBridge.ShoulderAnchorIgnoresCameraPitch
                    ? yawFlattenedCameraRotation
                    : cameraTransform.rotation;
            leftPosition = cameraTransform.position + restFrameRotation *
                Y4NGZPlayerAnimationBridge.FirstPersonLeftHandRestOffset;
            leftRotation = restFrameRotation * Quaternion.Euler(
                Y4NGZPlayerAnimationBridge.FirstPersonLeftHandRestEuler);
            rightPosition = cameraTransform.position + restFrameRotation *
                Y4NGZPlayerAnimationBridge.FirstPersonRightHandRestOffset;
            rightRotation = restFrameRotation * Quaternion.Euler(
                Y4NGZPlayerAnimationBridge.FirstPersonRightHandRestEuler);
            return true;
        }

        private static string FormatVector(Vector3 value)
        {
            return $"({value.x:F2}, {value.y:F2}, {value.z:F2})";
        }

    }
}
