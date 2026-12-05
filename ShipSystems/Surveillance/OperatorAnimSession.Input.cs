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
        internal void SelectCamera(int slot)
        {
            SetActiveSlotQuiet(slot);
        }

        /// <summary>Slot sync without the button-press flourish (remote enter snapshot).</summary>
        internal void SetActiveSlotQuiet(int slot)
        {
            if (_interactionsApiMode)
            {
                CCTVOperatorInteractionsBridge.TrySetInt(
                    _interactionsApiHandle,
                    Y4NGZPlayerAnimationBridge.ActiveSlotInt,
                    Mathf.Clamp(slot, 0, 3));
            }
        }

        internal void SetCameraControl(bool controllingCamera)
        {
            _cameraControlActive = controllingCamera;
            if (_stationOverlayMode)
            {
                if (!controllingCamera)
                    _joystickPhase.SetRequested(Vector2.zero);
                return;
            }
            if (_interactionsApiMode)
            {
                CCTVOperatorInteractionsBridge.TrySetBool(
                    _interactionsApiHandle,
                    Y4NGZPlayerAnimationBridge.CameraControlBool,
                    controllingCamera);
                CCTVOperatorInteractionsBridge.TryFireTrigger(
                    _interactionsApiHandle,
                    controllingCamera
                        ? Y4NGZPlayerAnimationBridge.JoystickGrabTrigger
                        : Y4NGZPlayerAnimationBridge.JoystickReleaseTrigger);
                if (!controllingCamera)
                    _joystickPhase.SetRequested(Vector2.zero);
            }
        }

        internal void SetRadarLook(bool lookingAtRadar)
        {
            _radarLookRequested = lookingAtRadar;
            if (_stationOverlayMode)
                return;
            if (_interactionsApiMode)
            {
                CCTVOperatorInteractionsBridge.TrySetBool(
                    _interactionsApiHandle,
                    Y4NGZPlayerAnimationBridge.RadarLookBool,
                    lookingAtRadar);
            }
        }

        internal void OnJoystickMoved(Vector2 appliedDeltaDeg)
        {
            _lastJoystickMoveAt = Time.unscaledTime;
            _joystickPhase.SetRequested(appliedDeltaDeg);
        }

        /// <summary>Remote feed: absolute -1..1 deflection from the network, no delta scaling.</summary>
        internal void SetJoystickTargetAbsolute(Vector2 deflection, bool immediate = false)
        {
            _lastJoystickMoveAt = Time.unscaledTime;
            Vector2 direction = CCTVJoystickPhaseDriver.QuantizeCardinal(new Vector2(
                Mathf.Clamp(deflection.x, -1f, 1f),
                Mathf.Clamp(deflection.y, -1f, 1f)));
            if (immediate)
                _joystickPhase.SetImmediate(direction);
            else
                _joystickPhase.SetRequested(direction);
        }

        internal void PressButton(int buttonId, bool isStandUp)
        {
            if (_stationOverlayMode)
            {
                if (isStandUp)
                {
                    BeginGracefulEnd("stand-up");
                    return;
                }
                _buttonPressActionId = buttonId;
                _stationButtonTapUntil = Time.unscaledTime + StationOverlayBridge.CctvButtonTapDurationSeconds;
                StationOverlayBridge.TryRestartLayer(_interactionsApiHandle, StationOverlayBridge.CctvLayerButtonTap);
                StationOverlayBridge.TrySetLayerWeight(_interactionsApiHandle, StationOverlayBridge.CctvLayerButtonTap, 1f);
                return;
            }
            if (!isStandUp)
            {
                _buttonPressActionId = buttonId;
                _buttonPressLayerUntil = Time.unscaledTime + ButtonPressLayerSeconds;
            }
            if (_interactionsApiMode)
            {
                if (isStandUp)
                {
                    BeginGracefulEnd("stand-up");
                    return;
                }

                SetLayerWeight(_buttonPressLayer, 1f);
                CCTVOperatorInteractionsBridge.TrySetInt(
                    _interactionsApiHandle,
                    Y4NGZPlayerAnimationBridge.ActionButtonInt,
                    buttonId);
                CCTVOperatorInteractionsBridge.TryFireTrigger(
                    _interactionsApiHandle,
                    Y4NGZPlayerAnimationBridge.ButtonPressTrigger);
            }
        }

    }
}
