namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>Arbitrates the terminal's two Enter readers and independent push-to-talk sources.</summary>
    internal struct MainframeTerminalInputState
    {
        private int _enterFrame;
        private bool _hasEnterFrame;
        internal bool PointerTalk { get; set; }

        internal bool TryConsumeEnter(int frame)
        {
            if (_hasEnterFrame && _enterFrame == frame)
                return false;

            _enterFrame = frame;
            _hasEnterFrame = true;
            return true;
        }

        internal bool ShouldPollPointer(bool moved, bool pressed, bool held)
        {
            // Release is state, not pointer movement: clear it even when no hit-test is needed.
            if (!held)
                PointerTalk = false;
            return moved || pressed || (held && PointerTalk);
        }

        internal bool IsSpeaking(bool onIntercomPage, bool keyHeld)
        {
            if (!onIntercomPage)
                PointerTalk = false;
            return onIntercomPage && (keyHeld || PointerTalk);
        }
    }
}
