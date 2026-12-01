using System;
using System.Collections.Generic;
using TMPro;
using Y4NGZCompany.Facility.Cameras;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class QuadMonitor
    {
        /// <summary>What one <see cref="SpawnStep"/> call did.</summary>
        internal enum SpawnProgress
        {
            /// <summary>Nothing was built: preconditions failed, the build was aborted, or a monitor already exists.</summary>
            Idle,
            /// <summary>One stage ran; call again on a later frame.</summary>
            Advanced,
            /// <summary>The last stage ran and the monitor is published.</summary>
            Published,
        }

        private enum SpawnStage
        {
            Preflight,
            RenderTexturesA,
            RenderTexturesB,
            QuadrantsA,
            QuadrantsB,
            ScreenAndAnchors,
            FocusChromeGeometry,
            FocusChromeFontResolve,
            FocusChromeFontWarm,
            FocusChromeFontWarmAtlas,
            FocusChromeFontWarmMesh,
            FocusChromeLabels,
            Labels,
            PublishPrepare,
            Publish,
        }

        // One timer per stage, named for the ship-stage line the Playtest log shows. Indexed by SpawnStage.
        private static readonly string[] SpawnStageTimerNames =
        {
            "SurveillanceBootstrap.ShipStage.MonitorSpawn.Preflight",
            "SurveillanceBootstrap.ShipStage.MonitorSpawn.RenderTexturesA",
            "SurveillanceBootstrap.ShipStage.MonitorSpawn.RenderTexturesB",
            "SurveillanceBootstrap.ShipStage.MonitorSpawn.QuadrantsA",
            "SurveillanceBootstrap.ShipStage.MonitorSpawn.QuadrantsB",
            "SurveillanceBootstrap.ShipStage.MonitorSpawn.ScreenAndAnchors",
            "SurveillanceBootstrap.ShipStage.MonitorSpawn.FocusChromeGeometry",
            "SurveillanceBootstrap.ShipStage.FocusChromeFontResolve",
            ShipStageGate.FocusChromeFontWarm,
            "SurveillanceBootstrap.ShipStage.FocusChromeFontWarmAtlas",
            "SurveillanceBootstrap.ShipStage.FocusChromeFontWarmMesh",
            "SurveillanceBootstrap.ShipStage.MonitorSpawn.FocusChromeLabels",
            "SurveillanceBootstrap.ShipStage.MonitorSpawn.Labels",
            "SurveillanceBootstrap.ShipStage.MonitorSpawn.PublishPrepare",
            "SurveillanceBootstrap.ShipStage.MonitorSpawn.Publish",
        };

        /// <summary>
        /// Everything one staged spawn has built so far. Nothing in here is reachable from the
        /// public statics (MonitorRoot, QuadRTs, ... or the private screen/label fields) until the
        /// Publish stage copies it across in one go, so no caller can observe a half-built monitor;
        /// an abort destroys exactly what is listed here.
        /// </summary>
        private sealed class SpawnBuild
        {
            internal SpawnStage Stage;
            internal GameObject Hangar;
            internal GameObject Root;
            internal Mesh QuadMesh;
            internal Vector3 WorldPos;
            internal Quaternion WorldRot;
            internal int RtWidth;
            internal int RtHeight;
            internal RenderTextureFormat RawFormat;
            internal readonly RenderTexture[] RTs = new RenderTexture[4];
            internal readonly RenderTexture[] RawRTs = new RenderTexture[4];
            internal readonly Material[] Materials = new Material[4];
            internal readonly Material[] OutlineMaterials = new Material[4];
            internal GameObject ScreenBacking;
            internal Material ScreenBackingMaterial;
            internal GameObject FocusScreen;
            internal Material FocusScreenMaterial;
            internal GameObject FocusChromeRoot;
            internal readonly List<Material> FocusChromeMaterials = new List<Material>(8);
            internal TMP_FontAsset FocusChromeFontAsset;
            internal Material FocusChromeFontMaterial;
            internal TextMeshPro FocusChromeWarmText;
            internal Transform RuntimeFocusViewAnchor;
            internal TextMeshPro[] CameraLabels;
            internal TextMeshPro PageIndicator;
            internal TextMesh PageIndicatorLegacy;
        }

        private static SpawnBuild _build;

        /// <summary>True from the first stage of a staged spawn until it publishes or aborts.</summary>
        internal static bool SpawnInProgress => _build != null;

        /// <summary>Timer name of the stage the last <see cref="SpawnStep"/> call ran.</summary>
        internal static string LastSpawnStageTimerName { get; private set; }

        /// <summary>
        /// Runs the next stage of the monitor build: root and quad mesh, render textures two
        /// pairs at a time, quadrants two at a time, screen surfaces and anchors, focus chrome
        /// geometry, focus chrome labels, TMP labels, the night-vision start and hide, then the
        /// atomic publish. One call is one stage; <see cref="SurveillanceBootstrap"/> spaces them
        /// one per frame.
        /// A failed stage cleans up everything built so far and reports <see cref="SpawnProgress.Idle"/>.
        /// </summary>
        internal static SpawnProgress SpawnStep()
        {
            if (MonitorRoot != null)
            {
                // A published monitor wins; a half-built one is dead weight.
                AbortSpawn("monitor-already-published");
                return SpawnProgress.Idle;
            }

            if (_build == null)
            {
                if (!TryBeginBuild())
                    return SpawnProgress.Idle;
            }
            else if (!BuildPreconditionsHold(_build, out string lostReason))
            {
                AbortSpawn(lostReason);
                return SpawnProgress.Idle;
            }

            SpawnBuild build = _build;
            LastSpawnStageTimerName = SpawnStageTimerNames[(int)build.Stage];
            try
            {
                if (!RunSpawnStage(build))
                    return SpawnProgress.Idle;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log.LogError($"[LethalCCTV] QuadMonitor.Spawn failed in stage {build.Stage}: {ex}");
                AbortSpawn("stage-failed");
                return SpawnProgress.Idle;
            }

            return MonitorRoot != null ? SpawnProgress.Published : SpawnProgress.Advanced;
        }

        /// <summary>
        /// Synchronous build: finishes any staged build already under way, or runs a whole one.
        /// For callers that need the monitor now (round-start Assign, the vanilla monitor button,
        /// the Play Mode fixture); the per-frame path is <see cref="SpawnStep"/>.
        /// </summary>
        internal static void Spawn()
        {
            // Idempotent across round-to-round transitions — QuadCameraAssignment.Assign
            // rebinds new cameras to the same RTs.
            if (MonitorRoot != null)
                return;

            while (SpawnStep() == SpawnProgress.Advanced)
            {
            }
        }

        /// <summary>
        /// Drops an unpublished build: purchase lost, scene change, despawn, or a stage that
        /// threw. Safe to call with no build in progress (it then does nothing, so it can never
        /// touch a published monitor or its night-vision bake).
        /// </summary>
        internal static void AbortSpawn(string reason)
        {
            SpawnBuild build = _build;
            if (build == null)
                return;

            _build = null;
            CleanupBuild(build);
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] QuadMonitor staged spawn aborted at stage {build.Stage} ({reason}); partial render textures and materials released.");
        }

        private static bool TryBeginBuild()
        {
            if (!CCTVTerminalUnlockable.IsPurchased())
            {
                SurveillanceBootstrap.Log.LogInfo("[LethalCCTV] QuadMonitor.Spawn skipped; CCTV terminal is not purchased.");
                return false;
            }

            GameObject hangar = GameObject.Find("Environment/HangarShip");
            if (hangar == null)
            {
                SurveillanceBootstrap.Log.LogWarning("[LethalCCTV] QuadMonitor.Spawn: HangarShip not found — skipping spawn.");
                return false;
            }

            VanillaShaderInfo.EnsureProbed();
            if (!VanillaShaderInfo.ProbeSucceeded)
            {
                // Fatal-skip: cameras keep spawning, focus mode just has nothing to focus on.
                // The ERROR log emitted by EnsureProbed is the diagnostic signal.
                return false;
            }

            _build = new SpawnBuild { Hangar = hangar, Stage = SpawnStage.Preflight };
            return true;
        }

        /// <summary>Re-checked before every stage after the first: the frames between stages are
        /// where a purchase refund, a scene unload or a Despawn can land.</summary>
        private static bool BuildPreconditionsHold(SpawnBuild build, out string lostReason)
        {
            if (!CCTVTerminalUnlockable.IsPurchased())
            {
                lostReason = "terminal-not-purchased";
                return false;
            }
            // Unity null: the hangar (and the root parented under it) die together with the scene.
            if (build.Hangar == null || build.Root == null)
            {
                lostReason = "scene-unloaded";
                return false;
            }
            lostReason = null;
            return true;
        }

        private static bool RunSpawnStage(SpawnBuild b)
        {
            long stepStartedAt;
            switch (b.Stage)
            {
                case SpawnStage.Preflight:
                {
                    b.WorldRot = SurveillanceBootstrap.Config.MonitorRotation;
                    b.WorldPos = SurveillanceBootstrap.Config.MonitorPosition + (b.WorldRot * Vector3.forward * MONITOR_FORWARD_OFFSET_M);

                    b.Root = new GameObject("LethalCCTV_QuadMonitor");
                    b.Root.transform.SetParent(b.Hangar.transform, worldPositionStays: false);
                    b.Root.transform.localPosition = b.Hangar.transform.InverseTransformPoint(b.WorldPos);
                    b.Root.transform.localRotation = b.WorldRot;
                    b.Root.transform.localScale = Vector3.one * MONITOR_ROOT_SCALE;

                    stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    b.QuadMesh = GetQuadMesh();
                    RecordSpawnStep("QuadMonitor.Spawn.QuadMesh", stepStartedAt);
                    if (b.QuadMesh == null)
                    {
                        SurveillanceBootstrap.Log.LogError("[LethalCCTV] QuadMonitor.Spawn: failed to obtain Quad mesh from Resources or primitive fallback. Aborting.");
                        AbortSpawn("no-quad-mesh");
                        return false;
                    }

                    stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    EnsureEmptySlotBlackRT();
                    RecordSpawnStep("QuadMonitor.Spawn.EmptySlotRenderTexture", stepStartedAt);

                    b.RtWidth = ResolveRenderTextureWidth();
                    b.RtHeight = ResolveRenderTextureHeight(b.RtWidth);
                    b.RawFormat = SystemInfo.SupportsRenderTextureFormat(RenderTextureFormat.ARGBHalf)
                        ? RenderTextureFormat.ARGBHalf : RenderTextureFormat.ARGB32;
                    b.Stage = SpawnStage.RenderTexturesA;
                    break;
                }
                case SpawnStage.RenderTexturesA:
                    CreateRenderTexturePairs(b, 0, 2);
                    b.Stage = SpawnStage.RenderTexturesB;
                    break;
                case SpawnStage.RenderTexturesB:
                    CreateRenderTexturePairs(b, 2, 4);
                    b.Stage = SpawnStage.QuadrantsA;
                    break;
                case SpawnStage.QuadrantsA:
                    CreateQuadrants(b, 0, 2);
                    b.Stage = SpawnStage.QuadrantsB;
                    break;
                case SpawnStage.QuadrantsB:
                    CreateQuadrants(b, 2, 4);
                    b.Stage = SpawnStage.ScreenAndAnchors;
                    break;
                case SpawnStage.ScreenAndAnchors:
                    stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    CreateScreenBacking(b);
                    CreateFocusScreen(b);
                    b.RuntimeFocusViewAnchor = CreateRuntimeInteractionAnchors(b.Root.transform);
                    RecordSpawnStep("QuadMonitor.Spawn.ScreenAndAnchors", stepStartedAt);
                    b.Stage = SpawnStage.FocusChromeGeometry;
                    break;
                case SpawnStage.FocusChromeGeometry:
                    stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    CreateFocusChromeGeometry(b);
                    RecordSpawnStep("QuadMonitor.Spawn.FocusChrome", stepStartedAt);
                    b.Stage = SpawnStage.FocusChromeFontResolve;
                    break;
                case SpawnStage.FocusChromeFontResolve:
                    stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    ResolveFocusChromeFont(b);
                    RecordSpawnStep("QuadMonitor.Spawn.FocusChromeFontResolve", stepStartedAt);
                    break;
                case SpawnStage.FocusChromeFontWarm:
                    stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    WarmFocusChromeFont(b);
                    RecordSpawnStep("QuadMonitor.Spawn.FocusChromeFontWarm", stepStartedAt);
                    break;
                case SpawnStage.FocusChromeFontWarmAtlas:
                    stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    WarmFocusChromeFontAtlas(b);
                    RecordSpawnStep("QuadMonitor.Spawn.FocusChromeFontWarmAtlas", stepStartedAt);
                    break;
                case SpawnStage.FocusChromeFontWarmMesh:
                    stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    WarmFocusChromeFontMesh(b);
                    RecordSpawnStep("QuadMonitor.Spawn.FocusChromeFontWarmMesh", stepStartedAt);
                    break;
                case SpawnStage.FocusChromeLabels:
                    stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    CreateFocusChromeLabels(b);
                    RecordSpawnStep("QuadMonitor.Spawn.FocusChromeLabels", stepStartedAt);
                    b.Stage = SpawnStage.Labels;
                    break;
                case SpawnStage.Labels:
                    stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    b.CameraLabels = new TextMeshPro[4];
                    TMP_FontAsset labelFont = ResolveTMPFontAsset();
                    if (labelFont != null)
                    {
                        for (int i = 0; i < 4; i++)
                            b.CameraLabels[i] = CreateCameraLabel(b.Root.transform, i, labelFont);
                    }
                    else
                    {
                        SurveillanceBootstrap.Log.LogWarning("[LethalCCTV] CAM labels: TMP_FontAsset unavailable — camera labels skipped this load.");
                    }

                    CreatePageIndicator(b);
                    RecordSpawnStep("QuadMonitor.Spawn.TMP", stepStartedAt);
                    b.Stage = SpawnStage.PublishPrepare;
                    break;
                case SpawnStage.PublishPrepare:
                    PreparePublish(b);
                    b.Stage = SpawnStage.Publish;
                    // The root is hidden and inactive now; nothing is left to disable.
                    return true;
                case SpawnStage.Publish:
                    PublishBuild(b);
                    return true;
            }

            // Nothing about the half-built monitor may draw while later stages are still to come.
            DisableStagedRenderers(b.Root);
            return true;
        }

        private static void CreateRenderTexturePairs(SpawnBuild b, int first, int endExclusive)
        {
            for (int i = first; i < endExclusive; i++)
            {
                long stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                var rt = new RenderTexture(b.RtWidth, b.RtHeight, 16, RenderTextureFormat.ARGB32)
                {
                    name = $"LethalCCTV_Quad{i}_RT",
                    useDynamicScale = false,
                    autoGenerateMips = false,
                    filterMode = FilterMode.Bilinear,
                };
                rt.Create();
                b.RTs[i] = rt;

                var rawRt = new RenderTexture(b.RtWidth, b.RtHeight, 16, b.RawFormat, RenderTextureReadWrite.Linear)
                {
                    name = $"LethalCCTV_Quad{i}_RawRT",
                    useDynamicScale = false,
                    autoGenerateMips = false,
                    filterMode = FilterMode.Bilinear,
                };
                rawRt.Create();
                b.RawRTs[i] = rawRt;
                RecordSpawnStep("QuadMonitor.Spawn.RenderTextures", stepStartedAt);
            }
        }

        private static void CreateQuadrants(SpawnBuild b, int first, int endExclusive)
        {
            for (int i = first; i < endExclusive; i++)
            {
                long stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                b.Materials[i] = CreateQuadrant(b.Root.transform, i, b.QuadMesh, b.RTs[i]);
                b.OutlineMaterials[i] = CreateQuadrantOutline(b.Root.transform, i, b.QuadMesh);
                RecordSpawnStep("QuadMonitor.Spawn.QuadrantMeshesAndMaterials", stepStartedAt);
            }
        }

        /// <summary>
        /// Everything the publish does not need inside its atomic run, one frame
        /// earlier to keep that run short: the night-vision bake starts and
        /// takes its config, and the physical visuals are hidden and the root deactivated. The
        /// bake's registration map is empty until Assign registers feeds, so it ignores every
        /// camera meanwhile, and an abort before Publish still shuts it down in CleanupBuild.
        /// </summary>
        private static void PreparePublish(SpawnBuild b)
        {
            // Subscribe before publishing targets or binding cameras. The empty
            // registration map ignores unrelated cameras until Assign registers feeds.
            long childStartedAt = CctvChildTiming.Start();
            NightVisionBaker.TryStart();
            childStartedAt = CctvChildTiming.Record("QuadMonitor.Spawn.Publish.NightVisionStart", childStartedAt);

            // Seed the bake material with current config values
            // before any render fires. Silent no-op when bake is inactive (the
            // wall material is plain HDRP/Unlit with no _Gain / _GrayscaleEnabled
            // properties to write to in the raw-fallback path).
            ApplyNightVisionParams();
            childStartedAt = CctvChildTiming.Record("QuadMonitor.Spawn.Publish.NightVisionParams", childStartedAt);
            HidePhysicalMonitorVisuals(b.Root);
            CctvChildTiming.Record("QuadMonitor.Spawn.Publish.HideVisuals", childStartedAt);
        }

        /// <summary>
        /// The atomic step: every public and private static is set in one run with no frame
        /// boundary inside it, then the initial page indicator renders.
        /// </summary>
        private static void PublishBuild(SpawnBuild b)
        {
            long childStartedAt = CctvChildTiming.Start();
            MonitorRoot = b.Root;
            QuadRTs = b.RTs;
            RawRTs = b.RawRTs;
            QuadMaterials = b.Materials;
            QuadOutlineMaterials = b.OutlineMaterials;
            _screenBacking = b.ScreenBacking;
            _screenBackingMaterial = b.ScreenBackingMaterial;
            _focusScreen = b.FocusScreen;
            _focusScreenMaterial = b.FocusScreenMaterial;
            _focusChromeRoot = b.FocusChromeRoot;
            _focusChromeMaterials.AddRange(b.FocusChromeMaterials);
            _runtimeFocusViewAnchor = b.RuntimeFocusViewAnchor;
            _cameraLabels = b.CameraLabels;
            _pageIndicator = b.PageIndicator;
            _pageIndicatorLegacy = b.PageIndicatorLegacy;
            _physicalMonitorVisualsHidden = true;
            _build = null;

            // Seed the per-slot current-display-texture mirror to match the
            // wall material bindings made in CreateQuadrant (each slot bound
            // to its QuadRTs[i]). SelectCameras (about to run from Assign)
            // fires the mirror calls per slot.
            for (int i = 0; i < 4; i++) _slotCurrentDisplayTex[i] = b.RTs[i];
            CctvChildTiming.Record("QuadMonitor.Spawn.Publish.Statics", childStartedAt);

            SurveillanceBootstrap.Log.LogInfo(
                $"[LethalCCTV] QuadMonitor spawned at {b.WorldPos} rot={b.WorldRot.eulerAngles} " +
                $"with 4 Quad meshes ({QUADRANT_WIDTH_M}m × {QUADRANT_HEIGHT_M}m each) " +
                $"using cloned shader '{VanillaShaderInfo.ShaderName}' and texture property '{VanillaShaderInfo.MainTexturePropertyName}'.");

            // Initial indicator render. QuadCameraAssignment.Assign will overwrite this
            // immediately after Spawn returns; in the brief gap, TotalPages may be 0
            // (no Assign yet), which renders as "No Cameras", the intentional
            // zero-state.
            childStartedAt = CctvChildTiming.Start();
            UpdatePageIndicator(QuadCameraAssignment.CurrentPage, QuadCameraAssignment.TotalPages);
            CctvChildTiming.Record("QuadMonitor.Spawn.Publish.PageIndicator", childStartedAt);
        }

        /// <summary>Quiet per-stage version of the final hide: the root stays active so TMP and
        /// material setup behave exactly as in a one-frame build, but nothing in it can draw.</summary>
        private static void DisableStagedRenderers(GameObject root)
        {
            if (root == null)
                return;

            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(includeInactive: true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null)
                    renderers[i].enabled = false;
            }
        }

        /// <summary>
        /// Releases everything an unpublished build owns: the bake subscription first, so no late
        /// render callback can touch a half-released target, then every material, render texture
        /// and the root subtree. The shared empty-slot RT is left alone; it is not per-build and
        /// the next build or Despawn handles it.
        /// </summary>
        private static void CleanupBuild(SpawnBuild b)
        {
            NightVisionBaker.Shutdown();

            DestroyAll(b.Materials);
            DestroyAll(b.OutlineMaterials);
            DestroyMaterial(ref b.ScreenBackingMaterial);
            DestroyMaterial(ref b.FocusScreenMaterial);
            for (int i = 0; i < b.FocusChromeMaterials.Count; i++)
            {
                if (b.FocusChromeMaterials[i] != null)
                    UnityEngine.Object.Destroy(b.FocusChromeMaterials[i]);
            }
            b.FocusChromeMaterials.Clear();

            ReleaseAll(b.RTs);
            ReleaseAll(b.RawRTs);

            if (b.Root != null)
                UnityEngine.Object.Destroy(b.Root);
            b.Root = null;

            static void DestroyAll(Material[] materials)
            {
                for (int i = 0; i < materials.Length; i++)
                {
                    if (materials[i] != null)
                        UnityEngine.Object.Destroy(materials[i]);
                    materials[i] = null;
                }
            }

            static void ReleaseAll(RenderTexture[] targets)
            {
                for (int i = 0; i < targets.Length; i++)
                {
                    if (targets[i] != null)
                    {
                        targets[i].Release();
                        UnityEngine.Object.Destroy(targets[i]);
                    }
                    targets[i] = null;
                }
            }
        }
    }
}
