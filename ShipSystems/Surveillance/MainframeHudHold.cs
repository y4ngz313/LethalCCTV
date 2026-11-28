using UnityEngine;
using Y4NGZCompany.Experience.UITheme;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// #1614: the mainframe session's hold on the shared HUD suppression stack. The close-up hides seven vanilla
    /// element groups (inventory, tooltips, chat, player info, clock, compass, instability counter) and the
    /// hold-interaction meter, under one holder, so a group station focus or Monitor Takeover also hides stays
    /// hidden until the last of them lets go, and comes back as the first one found it.
    ///
    /// <para>Held as station focus holds a vanilla element's group (<see cref="CctvFocusHudHold"/>): group-only and
    /// instantly. The element is never passed to the registry, so its target stays vanilla's, and a write vanilla
    /// makes during the session (a chat ping's delayed 0.2) survives the release. HUDManager lerps each element's
    /// group toward that target every frame, so the session re-asserts the hold every LateTick, after the lerp.</para>
    ///
    /// <para>No logging, scene reads or session state here, so the off-engine HUD harness runs this file as
    /// shipped.</para>
    /// </summary>
    internal static class MainframeHudHold
    {
        internal const string Holder = "LethalCCTV.Mainframe";

        /// <summary>
        /// Takes or re-asserts the hold on <paramref name="hud"/>'s session groups; a missing one is skipped.
        /// Returns how many groups it holds.
        /// </summary>
        internal static int Take(HUDManager hud)
        {
            if (hud == null)
                return 0;

            return TakeElement(hud.Inventory)
                + TakeElement(hud.Tooltips)
                + TakeElement(hud.Chat)
                + TakeElement(hud.PlayerInfo)
                + TakeElement(hud.Clock)
                + TakeElement(hud.Compass)
                + TakeElement(hud.InstabilityCounter)
                + TakeGroup(hud.holdInteractionCanvasGroup);
        }

        /// <summary>
        /// Releases every group the hold took, at once, a group destroyed since included; one another holder
        /// still holds stays hidden. Returns how many groups it handed back. A no-op once nothing is held.
        /// </summary>
        internal static int Release() => HudSuppressionRegistry.ReleaseAll(Holder);

        private static int TakeElement(HUDElement element) =>
            element != null ? TakeGroup(element.canvasGroup) : 0;

        private static int TakeGroup(CanvasGroup group)
        {
            if (group == null)
                return 0;

            HudSuppressionRegistry.Suppress(group, Holder);
            return 1;
        }
    }
}
