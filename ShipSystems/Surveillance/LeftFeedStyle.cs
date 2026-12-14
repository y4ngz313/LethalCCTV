namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>The look the left monitor draws over the selected feed.</summary>
    internal enum LeftFeedStyle
    {
        Facility,
        Bodycam,
        Type05,
    }

    /// <summary>
    /// One switchable piece of left-monitor chrome. Each belongs to one style; a style's parts
    /// sit together in this list, facility first.
    /// </summary>
    internal enum LeftOverlayPart
    {
        // Facility: the fixed-camera frame.
        FacilityStrips,
        FacilityCaption,
        FacilityLiveTag,
        FacilityClock,
        FacilityStatus,
        FacilityZoom,
        FacilityReticle,
        FacilitySignalLost,
        // Bodycam: the helmet-cam look.
        BodycamLensEdge,
        BodycamRec,
        BodycamOffline,
        BodycamClock,
        BodycamCrew,
        BodycamHealth,
        BodycamSignalLost,
        // Type05: the TYPE-05 machine-vision look.
        Type05Rulers,
        Type05Label,
        Type05Clock,
        Type05State,
        Type05Aim,
        Type05SignalLost,
    }

    /// <summary>
    /// Unity-free rules for which left-monitor parts draw. A new style adds its parts after the
    /// last one and its range to <see cref="StyleOf"/>; the existing styles' parts stay as they are.
    /// </summary>
    internal static class LeftFeedStyles
    {
        internal const int PartCount = (int)LeftOverlayPart.Type05SignalLost + 1;

        /// <summary>The bodycam style for a bodycam feed; otherwise the shown camera's own style.</summary>
        internal static LeftFeedStyle For(bool bodycamFeed, LeftFeedStyle cameraStyle) =>
            bodycamFeed ? LeftFeedStyle.Bodycam : cameraStyle;

        internal static LeftFeedStyle StyleOf(LeftOverlayPart part)
        {
            if (part <= LeftOverlayPart.FacilitySignalLost)
                return LeftFeedStyle.Facility;
            if (part <= LeftOverlayPart.BodycamSignalLost)
                return LeftFeedStyle.Bodycam;
            return LeftFeedStyle.Type05;
        }

        /// <summary>
        /// Only the style's own parts draw; the lost-signal parts only while its signal is lost, and the
        /// live-only parts (REC, the TYPE-05 aim) only while it is live.
        /// </summary>
        internal static bool Shows(LeftFeedStyle style, LeftOverlayPart part, bool signalLost)
        {
            if (StyleOf(part) != style)
                return false;

            switch (part)
            {
                case LeftOverlayPart.FacilitySignalLost:
                case LeftOverlayPart.BodycamOffline:
                case LeftOverlayPart.BodycamSignalLost:
                case LeftOverlayPart.Type05SignalLost:
                    return signalLost;
                case LeftOverlayPart.BodycamRec:
                case LeftOverlayPart.Type05Aim:
                    return !signalLost;
                default:
                    return true;
            }
        }
    }
}
