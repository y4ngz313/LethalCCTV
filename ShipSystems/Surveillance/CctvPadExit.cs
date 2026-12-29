using UnityEngine.InputSystem;
using UnityEngine.InputSystem.Controls;
using Y4NGZCore.Bindings;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// The base game's menu and Interact buttons on a gamepad, which leave the CCTV seat and the mainframe terminal. The
    /// seat's own exit actions have keyboard keys only. The keyboard is left to those: a rebound exit key stays the only
    /// one. Follows the player's rebinds.
    /// </summary>
    internal static class CctvPadExit
    {
        private static InputAction _menu;
        private static InputAction _interact;

        internal static bool MenuPressed => PressedOnPad(_menu ??= BindingLabel.Vanilla("OpenMenu"));

        internal static bool InteractPressed => PressedOnPad(_interact ??= BindingLabel.Vanilla("Interact"));

        private static bool PressedOnPad(InputAction action)
        {
            if (action == null || !action.WasPressedThisFrame())
                return false;

            var controls = action.controls;
            for (int i = 0; i < controls.Count; i++)
            {
                if (controls[i] is ButtonControl button && !(button.device is Keyboard) && !(button.device is Mouse)
                    && button.wasPressedThisFrame)
                    return true;
            }
            return false;
        }
    }
}
