namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal enum BezelButtonAction
    {
        None,
        CycleRadar,
        ToggleFeed,
        EnterCctv,
        GiPower,
    }

    internal readonly struct BezelButtonState
    {
        internal readonly bool Purchased;
        internal readonly bool OperatorSeated;
        internal readonly bool ClaimInFlight;
        internal readonly bool FeedIsCctv;
        internal readonly bool Landed;
        internal readonly bool AccessButtonLive;
        internal readonly bool GiOwnsForeignScreen;

        internal BezelButtonState(
            bool purchased,
            bool operatorSeated,
            bool claimInFlight,
            bool feedIsCctv,
            bool landed,
            bool accessButtonLive,
            bool giOwnsForeignScreen)
        {
            Purchased = purchased;
            OperatorSeated = operatorSeated;
            ClaimInFlight = claimInFlight;
            FeedIsCctv = feedIsCctv;
            Landed = landed;
            AccessButtonLive = accessButtonLive;
            GiOwnsForeignScreen = giOwnsForeignScreen;
        }
    }

    internal readonly struct BezelButtonActions
    {
        internal readonly BezelButtonAction Grey;
        internal readonly BezelButtonAction Red;

        internal BezelButtonActions(BezelButtonAction grey, BezelButtonAction red)
        {
            Grey = grey;
            Red = red;
        }
    }

    internal static class CctvBezelButtonPolicy
    {
        internal static BezelButtonActions Resolve(in BezelButtonState state)
        {
            // Unpurchased buttons stay vanilla-owned; GiPower also represents vanilla power.
            if (!state.Purchased)
                return new BezelButtonActions(BezelButtonAction.CycleRadar, BezelButtonAction.GiPower);

            if (state.OperatorSeated || state.ClaimInFlight)
                return new BezelButtonActions(BezelButtonAction.None, BezelButtonAction.None);

            BezelButtonAction grey = state.FeedIsCctv ? BezelButtonAction.None : BezelButtonAction.CycleRadar;
            BezelButtonAction red;
            if (!state.AccessButtonLive)
                red = state.Landed ? BezelButtonAction.EnterCctv : BezelButtonAction.None;
            else if (state.GiOwnsForeignScreen)
                red = BezelButtonAction.GiPower;
            else
                red = state.Landed ? BezelButtonAction.ToggleFeed : BezelButtonAction.None;

            return new BezelButtonActions(grey, red);
        }
    }
}
