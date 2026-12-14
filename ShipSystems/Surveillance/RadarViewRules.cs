using System;
using System.Globalization;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>The radar's two zoom presets on one key; Custom is a Space+wheel zoom off them.</summary>
    internal enum RadarZoomPreset
    {
        Near,
        Normal,
        Custom,
    }

    /// <summary>The radar zoom: a preset, or off a preset a multiplier of the map camera's base orthographic size.</summary>
    internal readonly struct RadarZoomState
    {
        internal RadarZoomState(RadarZoomPreset preset, float customMultiplier)
        {
            Preset = preset;
            CustomMultiplier = customMultiplier;
        }

        internal RadarZoomPreset Preset { get; }
        internal float CustomMultiplier { get; }

        internal static RadarZoomState Normal => new RadarZoomState(RadarZoomPreset.Normal, RadarViewRules.NormalMultiplier);
    }

    /// <summary>
    /// The CCTV radar view's rules: picture size and placement on the right monitor, the centre, the zoom
    /// presets, the suggested camera's cone, the height slice and the header words. No Unity types, so the
    /// net8 tests call them directly.
    /// </summary>
    internal static class RadarViewRules
    {
        // The live picture: twice the vanilla map texture.
        internal const int PictureWidth = 910;
        internal const int PictureHeight = 630;

        // The picture's rectangle on the 768x576 right-monitor canvas, at the picture's aspect so its
        // pixels stay square, from MapDisplayTop below the canvas top and centred across it.
        internal const float MonitorCanvasWidth = 768f;
        internal const float MapDisplayWidth = 634f;
        internal const float MapDisplayHeight = 439f;
        internal const float MapDisplayTop = 45f;
        // The header above the map: its backing's height and the rule under it.
        internal const float HeaderHeight = 44f;

        // The north mark (an arrow over an N) in the dark margin right of the map, level with its top.
        internal const float NorthMarkWidth = 40f;
        internal const float NorthMarkHeight = 50f;
        internal const float NorthMarkLeft = (MonitorCanvasWidth + MapDisplayWidth) * 0.5f + 12f;
        internal const float NorthMarkTop = MapDisplayTop + 4f;

        // HDRP draws transparent materials only from its Transparent queue (HDRenderQueue.Priority.Transparent)
        // plus or minus its sort-priority range; Unity's Overlay queue (4000) is never drawn.
        internal const int HdrpTransparentQueue = 3000;
        internal const int HdrpTransparentPriorityRange = 100;
        // CCTV markers sort this far into that range, above the vanilla map's own transparents; each material's
        // offset orders it among the markers, and label text sorts above every marker.
        internal const int MarkerSortPriority = 50;
        internal const int LabelSortOffset = 10;
        // RadarOverlay.WorldToPixel puts world +Z at the bottom of the schematic, so its north points down.
        internal const float SchematicNorthMarkAngleDegrees = 180f;

        internal const float NearMultiplier = 0.55f;
        internal const float NormalMultiplier = 1f;
        // Zoom stays local even in large interiors.
        internal const float WheelStep = 0.88f;
        internal const float WheelMinMultiplier = 0.55f;
        internal const float WheelMaxMultiplier = 1.75f;
        // A wheel zoom this close to a preset's multiplier lands on that preset.
        private const float PresetSnapTolerance = 0.005f;

        // The suggested camera's cone on the map, in world metres.
        internal const float CameraConeLengthMetres = 12f;
        // Vanilla widens its map camera's height slice by this much each way for a target outdoors.
        internal const float OutdoorClipWideningMetres = 18f;
        // Vanilla's map planes for a target inside the ship room.
        internal const float ShipRoomNearPlane = -0.96f;
        internal const float ShipRoomFarPlane = 7.52f;
        // A bodycam header name keeps at most this many characters.
        internal const int HeaderNameMaxChars = 16;

        /// <summary>A marker material's sort priority within HDRP's Transparent range.</summary>
        internal static int MarkerSortPriorityFor(int offset) { return MarkerSortPriority + offset; }

        /// <summary>A marker material's render queue: inside HDRP's Transparent range.</summary>
        internal static int MarkerRenderQueue(int offset) { return HdrpTransparentQueue + MarkerSortPriorityFor(offset); }

        private static readonly string[] FactorWords = new string[100];
        private static string _cameraLabel, _cameraName, _playerLabel, _playerName;

        internal static RadarZoomState CyclePreset(RadarZoomState state)
        {
            return state.Preset == RadarZoomPreset.Normal
                ? new RadarZoomState(RadarZoomPreset.Near, NearMultiplier) : RadarZoomState.Normal;
        }

        internal static float ResolveMultiplier(RadarZoomState state)
        {
            if (state.Preset == RadarZoomPreset.Custom) return state.CustomMultiplier;
            return state.Preset == RadarZoomPreset.Near ? NearMultiplier : NormalMultiplier;
        }

        internal static RadarZoomState ApplyWheel(RadarZoomState state, float steps)
        {
            if (Math.Abs(steps) < 0.001f) return state;
            float next = ResolveMultiplier(state) * (float)Math.Pow(WheelStep, steps);
            next = Math.Max(WheelMinMultiplier, Math.Min(WheelMaxMultiplier, next));
            if (IsOn(next, NearMultiplier)) return new RadarZoomState(RadarZoomPreset.Near, NearMultiplier);
            if (IsOn(next, NormalMultiplier)) return RadarZoomState.Normal;
            return new RadarZoomState(RadarZoomPreset.Custom, next);
        }

        private static bool IsOn(float multiplier, float preset)
        { return Math.Abs(multiplier - preset) <= preset * PresetSnapTolerance; }

        /// <summary>The lit zoom pip, left to right NEAR NORMAL; -1 off a preset.</summary>
        internal static int ActivePip(RadarZoomPreset preset)
        { return preset == RadarZoomPreset.Custom ? -1 : (int)preset; }

        /// <summary>The header's zoom word: the preset's name, or off a preset the magnification against NORMAL ("x1.3").</summary>
        internal static string FormatZoomWord(RadarZoomState state)
        {
            switch (state.Preset)
            {
                case RadarZoomPreset.Near: return "NEAR";
                case RadarZoomPreset.Normal: return "NORMAL";
            }
            int tenths = state.CustomMultiplier > 0f
                ? (int)Math.Round(NormalMultiplier / state.CustomMultiplier * 10f) : 0;
            tenths = Math.Max(1, Math.Min(FactorWords.Length - 1, tenths));
            return FactorWords[tenths] ?? (FactorWords[tenths] =
                "x" + (tenths / 10f).ToString("0.0", CultureInfo.InvariantCulture));
        }

        /// <summary>The MapRadar layer: the map picture, vanilla's radar dots and the CCTV markers.</summary>
        internal const int MapRadarLayer = 14;

        /// <summary>A renderer that draws as a vanilla radar dot right now: on the MapRadar layer, enabled and active.</summary>
        internal static bool IsLiveRadarDot(int layer, bool rendererEnabled, bool activeInHierarchy)
        { return layer == MapRadarLayer && rendererEnabled && activeInHierarchy; }

        /// <summary>
        /// An enemy is on the CCTV radar while vanilla's radar shows it: it carries a live radar dot. An enemy
        /// built without a dot (the Boiled One, TYPE-05) or hiding its dot right now gets no marker; so does one
        /// whose mod left the dot out by mistake, since the two cannot be told apart. The station's own security
        /// drone has no vanilla dot and is always shown.
        /// </summary>
        internal static bool ShowsEnemyMarker(bool hasLiveRadarDot, bool isStationDrone)
        { return hasLiveRadarDot || isStationDrone; }

        /// <summary>A camera's horizontal half view angle from its vertical field of view and aspect.</summary>
        internal static float HorizontalHalfAngleDegrees(float verticalFovDegrees, float aspect)
        {
            if (!(verticalFovDegrees > 0f) || !(aspect > 0f)) return 0f;
            double half = Math.Atan(Math.Tan(verticalFovDegrees * 0.5 * Math.PI / 180.0) * aspect);
            return (float)Math.Min(89.0, half * 180.0 / Math.PI);
        }

        /// <summary>The compass heading of a horizontal direction: 0 along world +Z, 90 along +X; 0 for no direction.</summary>
        internal static float HeadingDegrees(float x, float z)
        {
            if (x * x + z * z < 1e-12f) return 0f;
            double degrees = Math.Atan2(x, z) * 180.0 / Math.PI;
            return (float)(degrees < 0.0 ? degrees + 360.0 : degrees);
        }

        /// <summary>
        /// Where the north mark's arrow points: degrees clockwise from the picture's up to world +Z, given the
        /// horizontal world direction of the picture's up (the map camera's up). 0 when the picture is north-up.
        /// </summary>
        internal static float NorthMarkAngleDegrees(float upX, float upZ)
        {
            // World +Z on the picture: across is its share along the picture's right (Y x up), up its share along up.
            return HeadingDegrees(-upX, upZ);
        }

        /// <summary>
        /// The map camera's height slice, as vanilla picks it: its narrow ship-room planes inside the ship, its
        /// indoor planes widened each way outdoors, and the indoor planes inside the facility.
        /// </summary>
        internal static void ResolveClipPlanes(bool outdoors, bool inShipRoom, float baseNear, float baseFar,
            out float near, out float far)
        {
            if (inShipRoom)
            {
                near = ShipRoomNearPlane;
                far = ShipRoomFarPlane;
                return;
            }
            float widening = outdoors ? OutdoorClipWideningMetres : 0f;
            near = baseNear - widening;
            far = baseFar + widening;
        }

        /// <summary>A fixed camera's header name, as the left monitor shows it: "CAM_07" reads "CAM 07".</summary>
        internal static string FormatCameraName(string label)
        {
            if (string.IsNullOrEmpty(label)) return string.Empty;
            if (!string.Equals(label, _cameraLabel, StringComparison.Ordinal))
            {
                _cameraLabel = label;
                _cameraName = label.Replace("CAM_", "CAM ");
            }
            return _cameraName;
        }

        /// <summary>The tracked player's header name: the followed player's name in capitals, cut to the header limit.</summary>
        internal static string FormatPlayerName(string username)
        {
            if (string.IsNullOrWhiteSpace(username)) return "PLAYER";
            if (!ReferenceEquals(username, _playerLabel))
            {
                _playerLabel = username;
                string trimmed = username.Trim().ToUpperInvariant();
                _playerName = trimmed.Length > HeaderNameMaxChars ? trimmed.Substring(0, HeaderNameMaxChars) : trimmed;
            }
            return _playerName;
        }

    }
}
