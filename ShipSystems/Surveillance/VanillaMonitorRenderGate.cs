using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx.Configuration;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Diagnostics;
using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Stops the vanilla ship-monitor cameras (MapCamera, HeadMountedCamera,
    /// SecurityCamera, ShipCamera) from rendering on this client while nothing consumes them.
    ///
    /// <c>ManualCameraRenderer.Update</c> asks <c>MeetsCameraEnabledConditions</c> every frame
    /// and, on false, disables <c>cam</c> and <c>headMountedCam</c> itself; it never calls
    /// <c>Camera.Render()</c>. Its own screen test is <c>Renderer.isVisible</c>, which any
    /// camera culling the screen (ship cams, CCTV) satisfies, and GeneralImprovements and
    /// OpenBodyCams flip the map result back on while the terminal canvas is active. This
    /// postfix runs after both and only ever turns a true result into false: when the local
    /// player has no direct consumer and no screen showing that camera is inside
    /// the local view camera's frustum within 20 m
    /// (<see cref="VanillaMonitorRenderGatePolicy"/>).
    ///
    /// Only <c>StartOfRound.mapScreen</c> (MapCamera and its HeadMountedCamera),
    /// <c>securityCameraScreen</c> and <c>insideCameraScreen</c> are gated, never the
    /// LethalCCTV radar clone's own renderer or any other mod's. Client-local: no network
    /// state. Config off (or not yet bound) leaves vanilla unchanged.
    /// </summary>
    internal static class VanillaMonitorRenderGate
    {
        private const int MapSlot = 0;
        private const int SecuritySlot = 1;
        private const int InsideSlot = 2;
        private const int SlotCount = 3;

        // Candidate rediscovery (Find, GI enumeration, terminal lookup) may allocate, so it
        // runs at most this often and whenever StartOfRound.Instance changes.
        private const float CandidateRediscoverySeconds = 5f;
        private const string EnableHeadMountedCamFieldName = "enableHeadMountedCam";
        private const string PlayerIsInCavesFieldName = "playerIsInCaves";

        // The terminal screen shows the map feed while its canvas is on (GI/OBC always-on
        // terminal, vanilla "view monitor"); it is tested as a ~1 m box around the canvas.
        private static readonly Vector3 TerminalScreenBoxSize = new Vector3(1f, 1f, 1f);

        private static bool _installAttempted;
        private static Harmony _harmony;
        private static AccessTools.FieldRef<ManualCameraRenderer, bool> _enableHeadMountedCam;
        private static AccessTools.FieldRef<ManualCameraRenderer, bool> _playerIsInCaves;
        private static bool _refreshFailureLogged;

        private static StartOfRound _startOfRound;
        private static readonly ManualCameraRenderer[] _renderers = new ManualCameraRenderer[SlotCount];
        private static readonly Texture[] _targetTextures = new Texture[SlotCount];
        private static readonly bool[] _viewKnown = new bool[SlotCount];
        private static readonly bool[] _surfaceViewed = new bool[SlotCount];
        private static readonly bool[] _slotWarmed = new bool[SlotCount];
        private static Vector3 _lastViewForward;
        private static bool _hasLastViewForward;
        // Mirror of each renderer's own render cadence while the gate holds it off, so the
        // skipped counts are in the same units as the profiler's render counts.
        private static readonly float[] _shadowElapsed = new float[SlotCount];
        private static readonly Plane[] _planes = new Plane[6];
        private static readonly List<Renderer> _candidates = new List<Renderer>(24);
        private static readonly List<Material> _materials = new List<Material>(4);
        // Material.mainTexture logs an error (it does not throw) on a shader with neither a
        // [MainTexture] property nor _MainTex, so the RT-identity test asks first. The answer is
        // per shader and cached; only a shader seen for the first time allocates an entry.
        private static readonly int MainTexPropertyId = Shader.PropertyToID("_MainTex");
        private static readonly Dictionary<int, bool> _shaderHasMainTexture = new Dictionary<int, bool>();
        private static Terminal _terminal;
        private static float _nextRediscoveryAt;
        private static float _nextRefreshAt;

        private static long _skippedMapRenders;
        private static long _skippedHeadMountedRenders;
        private static long _skippedSecurityRenders;
        private static long _skippedShipRenders;

        /// <summary>Patches once per process, with or without GeneralImprovements or
        /// OpenBodyCams installed. A missing target logs one warning and leaves vanilla
        /// unchanged.</summary>
        internal static void Install()
        {
            if (_installAttempted)
                return;
            _installAttempted = true;

            try
            {
                MethodInfo target = typeof(ManualCameraRenderer).GetMethod(
                    "MeetsCameraEnabledConditions",
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    binder: null,
                    types: new[] { typeof(PlayerControllerB) },
                    modifiers: null);
                MethodInfo postfix = typeof(VanillaMonitorRenderGate).GetMethod(
                    nameof(GateVanillaMonitorPostfix),
                    BindingFlags.NonPublic | BindingFlags.Static);

                if (target == null || postfix == null)
                {
                    LogUnavailable(
                        target == null
                            ? "ManualCameraRenderer.MeetsCameraEnabledConditions target was not found"
                            : "render-gate postfix was not found");
                    return;
                }

                _enableHeadMountedCam = ResolveBoolField(EnableHeadMountedCamFieldName);
                _playerIsInCaves = ResolveBoolField(PlayerIsInCavesFieldName);
                _harmony = new Harmony(SurveillancePluginInfo.PLUGIN_GUID + ".VanillaMonitorRenderGate");
                // GI and OBC both postfix this method and can turn a false result back to
                // true, so the gate must see their final answer.
                var postfixPatch = new HarmonyMethod(postfix)
                {
                    priority = Priority.Last,
                    after = new[] { GeneralImprovementsMonitorCompat.PLUGIN_GUID, OpenBodyCamsCompat.PLUGIN_GUID },
                };
                _harmony.Patch(target, postfix: postfixPatch);
                SurveillanceBootstrap.Log?.LogInfo("[LethalCCTV] Vanilla monitor render gate patched (#1433).");
            }
            catch (Exception ex)
            {
                LogUnavailable($"patch failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>Returns the renders skipped since the last call, per camera, and zeroes
        /// them. Read by the 60 s vanilla-camera guard report.</summary>
        internal static void TakeSkippedRenderCounts(out long map, out long headMounted, out long security, out long ship)
        {
            map = _skippedMapRenders;
            headMounted = _skippedHeadMountedRenders;
            security = _skippedSecurityRenders;
            ship = _skippedShipRenders;
            _skippedMapRenders = 0L;
            _skippedHeadMountedRenders = 0L;
            _skippedSecurityRenders = 0L;
            _skippedShipRenders = 0L;
        }

        private static void GateVanillaMonitorPostfix(
            ManualCameraRenderer __instance,
            PlayerControllerB player,
            ref bool __result)
        {
            if (!__result)
                return;

            LethalCCTVConfig config = SurveillanceBootstrap.Config;
            ConfigEntry<bool> gateSetting = config != null ? config.VanillaMonitorRenderGateEnabled : null;
            bool gateEnabled = gateSetting != null && gateSetting.Value;
            if (!gateEnabled)
                return;

            StartOfRound startOfRound = StartOfRound.Instance;
            if (startOfRound == null)
                return;

            int slot = SlotOf(__instance, startOfRound);
            if (slot < 0)
                return;

            // Lobby reload: nothing cached against the old ship may be matched again.
            if (!ReferenceEquals(startOfRound, _startOfRound))
                ResetForStartOfRound(startOfRound);

            // Once vanilla has enabled the camera at least once for this lobby, one frame has
            // rendered into its RenderTexture and normal visibility gating can take over.
            if (!_slotWarmed[slot] && __instance.cam != null && __instance.cam.enabled)
                _slotWarmed[slot] = true;

            float now = Time.unscaledTime;
            if (now >= _nextRefreshAt || HasViewTurned(startOfRound))
                RefreshVisibility(startOfRound, now);

            bool inTerminalMenu = player != null && player.inTerminalMenu;
            bool displacedMap = slot == MapSlot && CCTVVanillaMonitorDisplay.ReplacesMapSurface(__instance);
            // Preserve explicit camera overrides and non-map views used by other mods.
            bool externalView = displacedMap && (__instance.overrideRadarCameraOnAlways ||
                __instance.cam != __instance.mapCamera || MonitorFocus.IsBodycamFeedActive);
            if (VanillaMonitorRenderGatePolicy.AllowsRender(
                    gateEnabled, _viewKnown[slot], inTerminalMenu, MonitorFocus.IsFocused, _surfaceViewed[slot],
                    displacedMap, externalView, _slotWarmed[slot]))
            {
                // The skipped count restarts cleanly the next time the gate holds this slot.
                _shadowElapsed[slot] = 0f;
                return;
            }

            __result = false;
            if (!VanillaMonitorRenderGatePolicy.AdvanceVanillaCadence(
                    ref _shadowElapsed[slot], Time.deltaTime, __instance.renderAtLowerFramerate, __instance.fps))
                return;

            switch (slot)
            {
                case MapSlot:
                    _skippedMapRenders++;
                    // Vanilla enables the head-mounted camera on the map's render frames, except
                    // while the radar target is in caves: LateUpdate turns it back off then.
                    if (_enableHeadMountedCam != null && _enableHeadMountedCam(__instance)
                        && (_playerIsInCaves == null || !_playerIsInCaves(__instance)))
                        _skippedHeadMountedRenders++;
                    break;
                case SecuritySlot:
                    _skippedSecurityRenders++;
                    break;
                case InsideSlot:
                    _skippedShipRenders++;
                    break;
            }
        }

        private static int SlotOf(ManualCameraRenderer renderer, StartOfRound startOfRound)
        {
            if (ReferenceEquals(renderer, startOfRound.mapScreen))
                return MapSlot;
            if (ReferenceEquals(renderer, startOfRound.securityCameraScreen))
                return SecuritySlot;
            if (ReferenceEquals(renderer, startOfRound.insideCameraScreen))
                return InsideSlot;
            return -1;
        }

        private static void ResetForStartOfRound(StartOfRound startOfRound)
        {
            _startOfRound = startOfRound;
            _candidates.Clear();
            _terminal = null;
            _shaderHasMainTexture.Clear();
            for (int slot = 0; slot < SlotCount; slot++)
            {
                _renderers[slot] = null;
                _targetTextures[slot] = null;
                _viewKnown[slot] = false;
                _surfaceViewed[slot] = false;
                _slotWarmed[slot] = false;
                _shadowElapsed[slot] = 0f;
            }
            _lastViewForward = Vector3.zero;
            _hasLastViewForward = false;
            _nextRediscoveryAt = 0f;
            _nextRefreshAt = 0f;
        }

        private static bool HasViewTurned(StartOfRound startOfRound)
        {
            Camera view = ResolveViewCamera(startOfRound);
            if (view == null)
                return false;
            float dot = _hasLastViewForward ? Vector3.Dot(_lastViewForward, view.transform.forward) : 0f;
            return VanillaMonitorRenderGatePolicy.ShouldForceVisibilityRefresh(_hasLastViewForward, dot);
        }

        /// <summary>Re-evaluates which slots have a display surface in view. Runs at most
        /// every <see cref="VanillaMonitorRenderGatePolicy.VisibilityRefreshSeconds"/>; only
        /// the candidate rediscovery inside it allocates.</summary>
        private static void RefreshVisibility(StartOfRound startOfRound, float now)
        {
            _nextRefreshAt = now + VanillaMonitorRenderGatePolicy.VisibilityRefreshSeconds;
            ClearVisibility();

            try
            {
                if (now >= _nextRediscoveryAt)
                {
                    _nextRediscoveryAt = now + CandidateRediscoverySeconds;
                    RediscoverCandidates(startOfRound);
                }

                // No view camera: every slot stays unknown, which fails open.
                Camera view = ResolveViewCamera(startOfRound);
                if (view == null)
                {
                    _hasLastViewForward = false;
                    return;
                }

                _lastViewForward = view.transform.forward;
                _hasLastViewForward = true;
                GeometryUtility.CalculateFrustumPlanes(view, _planes);
                Vector3 viewPosition = view.transform.position;

                _renderers[MapSlot] = startOfRound.mapScreen;
                _renderers[SecuritySlot] = startOfRound.securityCameraScreen;
                _renderers[InsideSlot] = startOfRound.insideCameraScreen;
                for (int slot = 0; slot < SlotCount; slot++)
                {
                    ManualCameraRenderer renderer = _renderers[slot];
                    if (renderer == null)
                        continue;

                    // The covered wall slot no longer consumes the map. Still
                    // test mesh2, actual texture users (including GI duplicates)
                    // and the terminal just as for an uncovered map.
                    if (slot == MapSlot && CCTVVanillaMonitorDisplay.ReplacesMapSurface(renderer))
                        _viewKnown[slot] = true;
                    else
                        TestSurface(renderer.mesh, slot, viewPosition);
                    TestSurface(renderer.mesh2, slot, viewPosition);
                    // Read live: GI resizes the targets, OBC swaps them, SwitchCameraView
                    // can change cam.
                    Camera cam = renderer.cam;
                    _targetTextures[slot] = cam != null ? cam.targetTexture : null;
                }

                TestRenderTextureCandidates(viewPosition);
                TestTerminalScreen(viewPosition);
            }
            catch (Exception ex)
            {
                ClearVisibility();
                if (!_refreshFailureLogged)
                {
                    _refreshFailureLogged = true;
                    SurveillanceBootstrap.Log?.LogWarning(
                        $"[LethalCCTV] Vanilla monitor render gate could not test its screens; leaving vanilla rendering on: {ex.GetType().Name}: {ex.Message} (#1433).");
                }
            }
            finally
            {
                _materials.Clear();
                for (int slot = 0; slot < SlotCount; slot++)
                    _targetTextures[slot] = null;
            }
        }

        private static void ClearVisibility()
        {
            for (int slot = 0; slot < SlotCount; slot++)
            {
                _viewKnown[slot] = false;
                _surfaceViewed[slot] = false;
            }
        }

        private static void RediscoverCandidates(StartOfRound startOfRound)
        {
            _candidates.Clear();

            AddCandidate(MonitorWallLookup.FindScreenRendererUnderShip(MonitorWallScreen.SingleScreen));

            // GI's replacement wall: duplicates and the ExternalCam/InternalCam screens, plus
            // the map surface (its MScreen under BigMiddle; the vanilla mesh without GI).
            List<MeshRenderer> giScreens = GeneralImprovementsMonitors.EnumerateScreens();
            for (int i = 0; i < giScreens.Count; i++)
                AddCandidate(giScreens[i]);
            AddCandidate(GeneralImprovementsMonitors.ResolveMapScreenSurface(startOfRound.mapScreen));

            if (_terminal == null)
                _terminal = UnityEngine.Object.FindObjectOfType<Terminal>();
        }

        private static void AddCandidate(Renderer renderer)
        {
            if (renderer == null)
                return;
            for (int i = 0; i < _candidates.Count; i++)
            {
                if (ReferenceEquals(_candidates[i], renderer))
                    return;
            }
            _candidates.Add(renderer);
        }

        /// <summary>The camera the local player looks through: their own, or the spectate camera.</summary>
        internal static Camera ResolveViewCamera(StartOfRound startOfRound)
        {
            Camera active = startOfRound.activeCamera;
            if (active != null && active.isActiveAndEnabled)
                return active;

            GameNetworkManager network = GameNetworkManager.Instance;
            PlayerControllerB localPlayer = network != null ? network.localPlayerController : null;
            return localPlayer != null ? localPlayer.gameplayCamera : null;
        }

        /// <summary>A renderer that shows a slot's camera: any non-null reference makes the
        /// slot's view known; only an enabled, active one in view counts as viewed.</summary>
        private static void TestSurface(Renderer renderer, int slot, Vector3 viewPosition)
        {
            if (renderer == null)
                return;
            _viewKnown[slot] = true;
            if (!_surfaceViewed[slot])
                _surfaceViewed[slot] = IsRendererViewed(renderer, viewPosition);
        }

        /// <summary>A candidate is a surface of every slot whose camera target texture is the
        /// main texture of one of its shared materials.</summary>
        private static void TestRenderTextureCandidates(Vector3 viewPosition)
        {
            for (int i = 0; i < _candidates.Count; i++)
            {
                Renderer candidate = _candidates[i];
                if (candidate == null)
                    continue;

                int shownSlots = 0;
                candidate.GetSharedMaterials(_materials);
                for (int m = 0; m < _materials.Count; m++)
                {
                    Material material = _materials[m];
                    if (material == null || !HasMainTexture(material))
                        continue;
                    Texture mainTexture = material.mainTexture;
                    if (mainTexture == null)
                        continue;
                    for (int slot = 0; slot < SlotCount; slot++)
                    {
                        Texture target = _targetTextures[slot];
                        if (target != null && mainTexture == target)
                            shownSlots |= 1 << slot;
                    }
                }

                if (shownSlots == 0)
                    continue;

                bool viewed = IsRendererViewed(candidate, viewPosition);
                for (int slot = 0; slot < SlotCount; slot++)
                {
                    if ((shownSlots & (1 << slot)) == 0)
                        continue;
                    _viewKnown[slot] = true;
                    _surfaceViewed[slot] |= viewed;
                }
            }
        }

        private static bool HasMainTexture(Material material)
        {
            Shader shader = material.shader;
            if (shader == null)
                return false;
            int shaderId = shader.GetInstanceID();
            if (_shaderHasMainTexture.TryGetValue(shaderId, out bool hasMainTexture))
                return hasMainTexture;

            int count = shader.GetPropertyCount();
            for (int i = 0; i < count && !hasMainTexture; i++)
                hasMainTexture = (shader.GetPropertyFlags(i) & UnityEngine.Rendering.ShaderPropertyFlags.MainTexture) != 0;
            if (!hasMainTexture)
                hasMainTexture = material.HasTexture(MainTexPropertyId);
            _shaderHasMainTexture[shaderId] = hasMainTexture;
            return hasMainTexture;
        }

        /// <summary>The terminal screen is a map surface only while its canvas is on. The
        /// canvas being on is not a consumer by itself: that is the stale override GI and
        /// OBC apply, which this gate undoes when the player is away.</summary>
        private static void TestTerminalScreen(Vector3 viewPosition)
        {
            if (_terminal == null)
                return;
            Canvas screen = _terminal.terminalUIScreen;
            if (screen == null || !screen.isActiveAndEnabled)
                return;

            _viewKnown[MapSlot] = true;
            if (!_surfaceViewed[MapSlot])
                _surfaceViewed[MapSlot] = IsBoundsViewed(
                    new Bounds(screen.transform.position, TerminalScreenBoxSize), viewPosition);
        }

        private static bool IsRendererViewed(Renderer renderer, Vector3 viewPosition)
        {
            if (!renderer.enabled || !renderer.gameObject.activeInHierarchy)
                return false;
            return IsBoundsViewed(renderer.bounds, viewPosition);
        }

        private static bool IsBoundsViewed(Bounds bounds, Vector3 viewPosition)
        {
            return VanillaMonitorRenderGatePolicy.IsSurfaceViewed(
                GeometryUtility.TestPlanesAABB(_planes, bounds), bounds.SqrDistance(viewPosition));
        }

        private static AccessTools.FieldRef<ManualCameraRenderer, bool> ResolveBoolField(string fieldName)
        {
            try
            {
                FieldInfo field = AccessTools.Field(typeof(ManualCameraRenderer), fieldName);
                return field != null && field.FieldType == typeof(bool)
                    ? AccessTools.FieldRefAccess<ManualCameraRenderer, bool>(field)
                    : null;
            }
            catch (Exception ex)
            {
                // Only the HeadMountedCamera skip count is lost; the gate itself still works.
                if (LogGate.Once("LethalCCTV.RenderGate.field." + fieldName, LogScope.Session))
                    SurveillanceBootstrap.Log?.LogWarning(
                        $"[LethalCCTV] Vanilla monitor render gate could not read ManualCameraRenderer.{fieldName}; the HeadMountedCamera skip count in the guard report is not counted; check the game version: {ex.Message}");
                return null;
            }
        }

        private static void LogUnavailable(string reason)
        {
            SurveillanceBootstrap.Log?.LogWarning(
                $"[LethalCCTV] Vanilla monitor render gate unavailable; no-op: {reason} (#1433).");
        }
    }
}
