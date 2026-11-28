using System;
using System.Collections.Generic;
using System.IO;
using BepInEx;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class CCTVOperatorStation
    {
        /// <summary>
        /// Per-frame station upkeep: event subscriptions, the brake-lever
        /// control rig, joystick motion and the periodic focus-anchor re-aim.
        /// </summary>
        internal static void TickStation()
        {
            EnsureStationEventSubscriptions();
            // An unpublished build owns the rig and the aim; neither runs against it here.
            bool building = _buildStage != StationBuildStage.None;
            if (!building)
                EnsureBrakeLeverControlRig();
            UpdateJoystickMotion();

            // Anchor aiming re-derives the radar pose from the monitor's screen
            // geometry, which measured 8-18ms per call on a loaded moon. Both the
            // anchors and the monitors they aim at are static ship geometry, so a
            // periodic refresh is indistinguishable from per-frame; the callers
            // that need it exact (focus entry) pass force: true.
            if (!building && Time.unscaledTime >= _nextFocusAnchorAimAt)
            {
                _nextFocusAnchorAimAt = Time.unscaledTime + FocusAnchorAimIntervalSeconds;
                EnsureFocusAnchorAimed();
            }
        }

        private static string FormatVector(Vector3 value)
        {
            return $"({value.x:0.00}, {value.y:0.00}, {value.z:0.00})";
        }

        private static string GetPath(Transform transform)
        {
            if (transform == null)
                return "<null>";

            string path = transform.name;
            Transform parent = transform.parent;
            int depth = 0;
            while (parent != null && depth++ < 32)
            {
                path = parent.name + "/" + path;
                parent = parent.parent;
            }

            return path;
        }

        private static string GetPluginDirectory()
        {
            string location = typeof(SurveillanceBootstrap).Assembly.Location;
            return string.IsNullOrWhiteSpace(location) ? null : Path.GetDirectoryName(location);
        }
    }
}
