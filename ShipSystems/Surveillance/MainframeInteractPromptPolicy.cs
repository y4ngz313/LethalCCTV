namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal readonly struct MainframeInteractPromptState
    {
        internal readonly bool TriggerEnabled;
        internal readonly bool Interactable;
        internal readonly string HoverAction;
        internal readonly string DisabledHoverTip;

        internal MainframeInteractPromptState(
            bool triggerEnabled,
            bool interactable,
            string hoverAction,
            string disabledHoverTip)
        {
            TriggerEnabled = triggerEnabled;
            Interactable = interactable;
            HoverAction = hoverAction ?? string.Empty;
            DisabledHoverTip = disabledHoverTip ?? string.Empty;
        }
    }

    internal static class MainframeInteractPromptPolicy
    {
        internal const string HackAction = "Hack mainframe";
        internal const string UseAction = "Use mainframe";
        internal const string LockoutPrompt = "MAINFRAME LOCKOUT";
        internal const string InUsePrompt = "MAINFRAME IN USE";

        internal static MainframeInteractPromptState Resolve(
            bool sessionActive,
            bool initialized,
            bool canPlayerStartSession,
            bool onInteractionSide,
            bool isLockedOut,
            bool isOccupiedByOther,
            bool isHacked)
        {
            if (sessionActive || !initialized || !canPlayerStartSession || !onInteractionSide)
                return new MainframeInteractPromptState(false, false, string.Empty, string.Empty);

            if (isLockedOut)
                return new MainframeInteractPromptState(true, false, string.Empty, LockoutPrompt);

            if (isOccupiedByOther)
                return new MainframeInteractPromptState(true, false, string.Empty, InUsePrompt);

            return new MainframeInteractPromptState(true, true, isHacked ? UseAction : HackAction, string.Empty);
        }

        internal static string FormatHoverTip(string action, string keyToken)
        {
            if (string.IsNullOrEmpty(action))
                return string.Empty;

            return action + " : " + (keyToken ?? string.Empty);
        }
    }
}
