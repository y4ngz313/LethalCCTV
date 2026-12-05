namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal enum CctvMonitorMode : byte
    {
        Vanilla = 0,
        Cctv = 1,
        Off = 2,
    }

    internal enum BezelButtonAction
    {
        None,
        CycleRadar,
        SwitchToCctv,
        PowerOff,
        PowerOn,
        EnterCctv,
        GiPower,
    }

    internal readonly struct BezelButtonState
    {
        internal readonly bool Purchased;
        internal readonly bool OperatorSeated;
        internal readonly bool ClaimInFlight;
        internal readonly CctvMonitorMode MonitorMode;
        internal readonly bool Landed;
        internal readonly bool AccessButtonLive;
        internal readonly bool GiOwnsForeignScreen;

        internal BezelButtonState(
            bool purchased,
            bool operatorSeated,
            bool claimInFlight,
            CctvMonitorMode monitorMode,
            bool landed,
            bool accessButtonLive,
            bool giOwnsForeignScreen)
        {
            Purchased = purchased;
            OperatorSeated = operatorSeated;
            ClaimInFlight = claimInFlight;
            MonitorMode = monitorMode;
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

            // Grey cycles vanilla radar targets on Vanilla and Off (vanilla wakes the screen
            // back on when switching targets) and stays inert while CCTV owns the wall.
            BezelButtonAction grey = state.MonitorMode == CctvMonitorMode.Cctv
                ? BezelButtonAction.None
                : BezelButtonAction.CycleRadar;

            BezelButtonAction red;
            if (!state.AccessButtonLive && state.Landed)
            {
                red = BezelButtonAction.EnterCctv;
            }
            else if (state.GiOwnsForeignScreen)
            {
                red = BezelButtonAction.GiPower;
            }
            else
            {
                red = ActionForNextMode(NextMonitorMode(state.MonitorMode, state.Landed));
            }

            return new BezelButtonActions(grey, red);
        }

        internal static CctvMonitorMode NextMonitorMode(CctvMonitorMode current, bool landed)
        {
            if (landed)
            {
                switch (current)
                {
                    case CctvMonitorMode.Vanilla: return CctvMonitorMode.Cctv;
                    case CctvMonitorMode.Cctv: return CctvMonitorMode.Off;
                    default: return CctvMonitorMode.Vanilla;
                }
            }

            // In orbit there are no facility cameras to display, so the red button toggles
            // map monitor power directly between Vanilla and Off.
            return current == CctvMonitorMode.Off
                ? CctvMonitorMode.Vanilla
                : CctvMonitorMode.Off;
        }

        internal static CctvMonitorMode DecodeWireMode(byte wireValue)
        {
            switch (wireValue)
            {
                case (byte)CctvMonitorMode.Cctv: return CctvMonitorMode.Cctv;
                case (byte)CctvMonitorMode.Off: return CctvMonitorMode.Off;
                default: return CctvMonitorMode.Vanilla;
            }
        }

        internal static CctvMonitorMode ReconcileExternalPower(
            CctvMonitorMode current,
            bool poweredOn)
        {
            if (poweredOn)
                return current == CctvMonitorMode.Off ? CctvMonitorMode.Vanilla : current;

            return CctvMonitorMode.Off;
        }

        internal static bool ShouldInterceptSwitchScreenButton(
            bool purchased,
            bool ownsMapSlot,
            bool giWallActive,
            bool targetsGiMapScreen)
        {
            if (!purchased && !ownsMapSlot)
                return false;

            if (giWallActive && !targetsGiMapScreen && !ownsMapSlot)
                return false;

            return true;
        }

        private static BezelButtonAction ActionForNextMode(CctvMonitorMode nextMode)
        {
            switch (nextMode)
            {
                case CctvMonitorMode.Cctv: return BezelButtonAction.SwitchToCctv;
                case CctvMonitorMode.Off: return BezelButtonAction.PowerOff;
                default: return BezelButtonAction.PowerOn;
            }
        }
    }
}
