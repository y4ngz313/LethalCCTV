using System;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Animation/flair hook points for the CCTV operator station. Subscribers (future
    /// first-person/third-person animation drivers, SFX layers, network sync) attach
    /// here; the core station code only raises the events and never depends on any
    /// listener being present. All events fire on the local client only.
    /// </summary>
    public static class CCTVStationEvents
    {
        /// <summary>Local player began the sit-down transition into the CCTV chair.</summary>
        public static event Action<PlayerControllerB> ChairEntered;

        /// <summary>Local player stood up / left the CCTV chair.</summary>
        public static event Action<PlayerControllerB> ChairExited;

        /// <summary>Active feed slot changed while seated (arrow keys / paging). Slot is 0..3.</summary>
        public static event Action<int> CameraSelected;

        /// <summary>
        /// Seated control mode changed: true = mouse now drives the selected CCTV
        /// camera (joystick grabbed), false = back to seated free-look.
        /// </summary>
        public static event Action<bool> CameraControlChanged;

        /// <summary>
        /// Cardinal joystick direction while the player is steering a CCTV camera.
        /// Values are quantized to one of left/right/up/down before subscribers see them.
        /// </summary>
        public static event Action<Vector2> JoystickMoved;

        /// <summary>
        /// A station action button was pressed. Known ids: "monitor-mode-toggle",
        /// "camera-page", "station-action", "stand-up".
        /// </summary>
        public static event Action<string> ActionButtonPressed;

        /// <summary>
        /// Radar glance state changed: true while the operator holds SPACE and the
        /// station camera eases toward the radar monitor, false when it returns to
        /// the CCTV monitor.
        /// </summary>
        public static event Action<bool> RadarViewChanged;

        internal static void RaiseChairEntered(PlayerControllerB player) => SafeRaise(() => ChairEntered?.Invoke(player), "ChairEntered");
        internal static void RaiseChairExited(PlayerControllerB player) => SafeRaise(() => ChairExited?.Invoke(player), "ChairExited");
        internal static void RaiseCameraSelected(int slot) => SafeRaise(() => CameraSelected?.Invoke(slot), "CameraSelected");
        internal static void RaiseCameraControlChanged(bool controllingCamera) => SafeRaise(() => CameraControlChanged?.Invoke(controllingCamera), "CameraControlChanged");
        internal static void RaiseJoystickMoved(Vector2 appliedDeltaDeg)
        {
            Vector2 direction = CCTVJoystickPhaseDriver.QuantizeCardinal(appliedDeltaDeg);
            SafeRaise(() => JoystickMoved?.Invoke(direction), "JoystickMoved");
        }
        internal static void RaiseActionButtonPressed(string actionId) => SafeRaise(() => ActionButtonPressed?.Invoke(actionId), "ActionButtonPressed");
        internal static void RaiseRadarViewChanged(bool lookingAtRadar) => SafeRaise(() => RadarViewChanged?.Invoke(lookingAtRadar), "RadarViewChanged");

        private static void SafeRaise(Action raise, string eventName)
        {
            try
            {
                raise();
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] CCTVStationEvents.{eventName} subscriber threw: {ex.Message}");
            }
        }
    }
}
