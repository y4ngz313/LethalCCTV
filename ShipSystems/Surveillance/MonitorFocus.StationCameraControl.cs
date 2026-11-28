using UnityEngine;
using UnityEngine.InputSystem;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class MonitorFocus
    {
        private static bool IsStationRadarLookHeld()
        {
            if (CctvDeviceCommandLine.ConsumesInput) return false;
            if (SurveillanceBootstrap.Config != null && !SurveillanceBootstrap.Config.AllowRadarView.Value)
                return false;

            Keyboard keyboard = Keyboard.current;
            if (keyboard != null && keyboard.spaceKey.isPressed)
                return true;

            return false;
        }

        private static void ResetStationRadarLookView()
        {
            HoldStationFocusAnchorForAction(0.45f);
        }

        private static void HoldStationFocusAnchorForAction(float seconds)
        {
            float hold = Mathf.Max(0.05f, seconds);
            _stationRadarLookBlend = 0f;
            _stationRadarLookSuppressedUntil = Time.unscaledTime + Mathf.Max(0.35f, hold);
            _stationFocusAnchorForcedUntil = Time.unscaledTime + hold;
            if (_radarLookEventState)
            {
                _radarLookEventState = false;
                CCTVStationEvents.RaiseRadarViewChanged(false);
            }

            // Do not force-write the gameplay camera from input callbacks. The
            // regular focus tick will hold the monitor anchor unless SPACE is held.
        }

        private static void ScheduleStationCameraControlActivation()
        {
            _stationCameraControlActive = false;
            _stationCameraControlEnablePending = true;
            _stationCameraControlEnableAt = Time.unscaledTime + STATION_CAMERA_CONTROL_ENABLE_DELAY;
        }

        private static void DisableStationCameraControl()
        {
            _stationCameraControlEnablePending = false;
            _stationCameraControlEnableAt = 0f;
            if (!_stationCameraControlActive)
                return;

            _stationCameraControlActive = false;
            CCTVStationEvents.RaiseCameraControlChanged(false);
        }

        private static void TickStationCameraControlActivation()
        {
            if (!_stationCameraControlEnablePending)
                return;

            if (!IsFocused || _focusViewExitPending)
            {
                _stationCameraControlEnablePending = false;
                return;
            }

            if (Time.unscaledTime < _stationCameraControlEnableAt)
                return;

            _stationCameraControlEnablePending = false;
            if (_stationCameraControlActive)
                return;

            _stationCameraControlActive = true;
            CCTVStationEvents.RaiseCameraControlChanged(true);
        }

    }
}
