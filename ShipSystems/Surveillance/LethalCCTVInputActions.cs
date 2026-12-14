using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using DunGen;
using GameNetcodeStuff;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Core.Compat;
using LethalCompanyInputUtils.Api;
using LethalCompanyInputUtils.BindingPathEnums;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Networking;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    // [InputAction] does not stack on a single property: two separate properties wire
    // the two exit keys independently and both subscribe to the same handler. The property
    // names are the saved identity of a player's rebinds; the Name is only the menu text.
    internal class LethalCCTVInputActions : LcInputActions
    {
        [InputAction(KeyboardControl.E, Name = "Exit CCTV Focus")]
        public InputAction ExitFocusKeyE { get; set; }

        [InputAction(KeyboardControl.Escape, Name = "Exit CCTV Focus (Alternate)")]
        public InputAction ExitFocusKeyEscape { get; set; }

        // Left/Right cycle the active pane (the pane that mouselook drives); Up/Down
        // change page.
        [InputAction(KeyboardControl.LeftArrow, Name = "CCTV Navigate Left")]
        public InputAction CycleActivePrev { get; set; }

        [InputAction(KeyboardControl.RightArrow, Name = "CCTV Navigate Right")]
        public InputAction CycleActiveNext { get; set; }

        [InputAction(KeyboardControl.UpArrow, Name = "CCTV Navigate Up")]
        public InputAction PagePrev { get; set; }

        [InputAction(KeyboardControl.DownArrow, Name = "CCTV Navigate Down")]
        public InputAction PageNext { get; set; }

        // Page keys step the feed list only while looking at the video.
        [InputAction("<Keyboard>/pageUp", Name = "CCTV Page Up")]
        public InputAction PageUpKey { get; set; }

        [InputAction("<Keyboard>/pageDown", Name = "CCTV Page Down")]
        public InputAction PageDownKey { get; set; }

        [InputAction("<Mouse>/leftButton", Name = "CCTV Ping")]
        public InputAction PingMarker { get; set; }

        [InputAction(KeyboardControl.V, Name = "CCTV Walkie Push To Talk")]
        public InputAction WalkiePushToTalk { get; set; }

        [InputAction("<Keyboard>/space", Name = "CCTV Radar View (Hold)")]
        public InputAction RadarHold { get; set; }

        // InputUtils turns scroll/up and scroll/down into buttons, so a wheel notch is a press.
        [InputAction("<Mouse>/scroll/up", Name = "CCTV Zoom In")]
        public InputAction ZoomIn { get; set; }

        [InputAction("<Mouse>/scroll/down", Name = "CCTV Zoom Out")]
        public InputAction ZoomOut { get; set; }

        // Cycles the radar zoom presets NEAR and NORMAL while seated.
        [InputAction(KeyboardControl.Z, Name = "CCTV Radar Zoom Preset")]
        public InputAction RadarZoomPreset { get; set; }
    }
}
