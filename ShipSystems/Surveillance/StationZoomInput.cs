using System;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>The zoom rows' hold latches, kept across frames while the operator is seated.</summary>
    internal struct StationZoomState
    {
        /// <summary>The Zoom In row was held through a binding change and adds nothing until released.</summary>
        internal bool InLatched;

        /// <summary>The Zoom Out row was held through a binding change and adds nothing until released.</summary>
        internal bool OutLatched;
    }

    /// <summary>
    /// Zoom steps from the operator's Zoom In and Zoom Out rows. One step is one wheel notch: the radar zooms by
    /// one <c>VanillaRadarFeed.AdjustZoom</c> unit and a facility camera by <see cref="CameraStep"/>. A row bound
    /// to a wheel direction adds one step on each frame it reads pressed; a row bound to a key or mouse button adds
    /// <see cref="HeldStepsPerSecond"/> steps per second while held, whatever the frame rate. Both rows at once
    /// cancel. A row held through a binding change adds nothing until it is released once. No Unity types, so the
    /// tests call it directly.
    /// </summary>
    internal static class StationZoomInput
    {
        /// <summary>A facility camera's zoom change for one step, on its 0..1 zoom.</summary>
        internal const float CameraStep = 0.10f;

        /// <summary>Steps per second while a key or mouse button row is held.</summary>
        internal const float HeldStepsPerSecond = 8f;

        private const string WheelPathPrefix = "<Mouse>/scroll/";

        /// <summary>Whether a binding's effective path is a mouse wheel direction.</summary>
        internal static bool IsWheelPath(string effectivePath)
        {
            return effectivePath != null && effectivePath.StartsWith(WheelPathPrefix, StringComparison.OrdinalIgnoreCase);
        }

        /// <summary>
        /// This frame's zoom steps, positive to zoom in. <paramref name="bindingsChanged"/> latches every row held this
        /// frame; a latched row clears once it reads released.
        /// </summary>
        internal static float Steps(
            ref StationZoomState state,
            bool inPressed, bool inWheel,
            bool outPressed, bool outWheel,
            bool bindingsChanged, float deltaTime)
        {
            float zoomIn = RowSteps(ref state.InLatched, inPressed, inWheel, bindingsChanged, deltaTime);
            float zoomOut = RowSteps(ref state.OutLatched, outPressed, outWheel, bindingsChanged, deltaTime);
            return zoomIn > 0f && zoomOut > 0f ? 0f : zoomIn - zoomOut;
        }

        private static float RowSteps(ref bool latched, bool pressed, bool wheel, bool bindingsChanged, float deltaTime)
        {
            if (!pressed)
            {
                latched = false;
                return 0f;
            }

            latched |= bindingsChanged;
            if (latched)
                return 0f;
            return wheel ? 1f : HeldStepsPerSecond * deltaTime;
        }
    }
}
