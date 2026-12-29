using System.Collections;
using System.Collections.Generic;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.ShipSystems.Surveillance;
using Y4NGZCompany.Facility.Security;
using Y4NGZCompany.Facility.Interior;
using Y4NGZCompany.Facility.Lockdown;
using Y4NGZCompany.Facility.Interior.Placement;
using Y4NGZCompany.Facility.Interior.Placement.Authored;
using Y4NGZCompany.Facility.Stash;
using LethalCCTV.Api;
using UnityEngine;

namespace Y4NGZCompany.Bootstrap
{
    public class SurveillanceBootstrap : MonoBehaviour
    {
        // Hosted on LethalCCTVPlugin's own "LethalCCTV_Host" GameObject, which is both
        // DontDestroyOnLoad'd and stamped HideFlags.HideAndDontSave so it survives the boot
        // scene transition. Expose the instance so other systems can parent their roots here
        // and inherit that persistence via the parent chain; self-DDOL on a freshly-created
        // root GO does not keep them alive across the main-menu -> moon scene transition.
        internal static SurveillanceBootstrap Instance;

        /// <summary>Set once the process is genuinely shutting down, so an OnDestroy that fires
        /// for any other reason is reported as the fault it is rather than swallowed.</summary>
        private static bool _applicationQuitting;

        internal static ManualLogSource Log;
        // The typed config object, bound in Initialize.
        internal static LethalCCTVConfig Config;

        /// <summary>The existing "Performance Timing Logging" switch, read where the log
        /// decision is made (not cached) so a runtime toggle takes effect.</summary>
        internal static bool PerformanceTimingEnabled => Config?.PerformanceTimingLogging?.Value == true;

        /// <summary>Emits <paramref name="message"/> at the level <see cref="CctvDiagnosticLogPolicy"/> chose.</summary>
        internal static void LogAt(ManualLogSource log, CctvLogTier tier, string message)
        {
            switch (tier)
            {
                case CctvLogTier.Warning: log?.LogWarning(message); break;
                case CctvLogTier.Info: log?.LogInfo(message); break;
                case CctvLogTier.Debug: log?.LogDebug(message); break;
            }
        }

        internal static SoftDependencies SoftDeps;
        internal static DungeonCameraSpawner CameraSpawner;

        private Harmony _harmony;
        private Coroutine _subscribeCoroutine;
        private float _nextMonitorSpawnProbeTime;
        private float _nextIdleCompatTickAt;
        private bool _lastKnownShipPhase = true;
        private const float IdleCompatTickIntervalSeconds = 0.5f;

        /// <summary>Round-scoped handshake between the camera pipeline and the
        /// support camera injector.
        ///
        /// <c>CamerasReady</c> is raised while <c>DungeonCameraSpawner.SpawnPipelineInProgress</c>
        /// is still set. <see cref="RunCamerasReadyFollowUps"/> runs
        /// <c>CctvSecurityCameraRegistry.RegisterCameras</c> - which begins with
        /// <c>Cameras.Clear()</c> - inside that call. The spawner raises it from its staged
        /// prop pass, on the frame the last camera prop is built (inside the dungeon-finished
        /// event only when there is no prop to build), with the camera list already complete.
        /// An injector released on the pipeline flag alone would have no defined ordering
        /// against the registry rebuild; when the injector wins, its
        /// <c>RegisterSupplementaryCamera</c> entries are wiped by the clear for the whole round.
        ///
        /// This flag is the "the registry now holds this round's cameras" token. It is cleared as
        /// soon as a placement pass is observed running (and again when the follow-up coroutine
        /// starts) and set only after <c>RegisterCameras</c> has returned, so an injector that
        /// waits on it can never be the one that runs first.
        ///
        /// It starts true: an install or a flow where the pipeline never runs must not block
        /// support spawning forever.</summary>
        internal static bool SecurityRegistryReadyForRound = true;

        /// <summary>Consecutive frames the token has been observed closed with no
        /// placement pass and no follow-up coroutine running. See the recovery block in
        /// <see cref="LateUpdateCore"/>.</summary>
        private int _staleRegistryTokenFrames;
        private const int StaleRegistryTokenRecoveryFrames = 5;

        internal void Initialize(ConfigFile configFile, ManualLogSource logger)
        {
            Instance = this;
            Log = logger;
            logger.LogInfo($"[LethalCCTV] Awake starting. v{SurveillancePluginInfo.PLUGIN_VERSION}");
            try
            {
            CctvConfigSurfaceMigration.Migrate(configFile, logger);
            CctvModuleConfig.Bind(configFile, logger);
            CctvPlanetCardPresentation.Register();
            CctvMoonSecurityDirectory.Register();
            Config = new LethalCCTVConfig(configFile);
            CCTVTerminalUnlockable.InitializeOwnership(Config);
            SoftDeps = new SoftDependencies();
            OpenBodyCamsCompat.Initialize();
            CCTVTerminalUnlockable.Register();
            // The controls sticky note. Registered here beside the other
            // network prefab so it is in allItemsList before any save loads.
            CCTVStickyNoteItem.Register();

            // Harmony bootstrap: must run before anything that depends on patched
            // behaviour.
            ApplyHarmonyPatchesSafe();
            SubscribeRoundEvents();
            // Hooks scene unload for the target registry and picks up objects that
            // existed before the lifecycle patches. One scan per process; every later spawn
            // reaches the registry through the patches.
            CctvTargetRegistry.Initialize();

            Log.LogInfo($"[LethalCCTV] Plugin loaded. v{SurveillancePluginInfo.PLUGIN_VERSION}");
            Log.LogInfo($"[LethalCCTV] Soft-dep OpenBodyCams: {SoftDeps.OpenBodyCams}");
            Log.LogInfo($"[LethalCCTV] Soft-dep FacilityMeltdown: {SoftDeps.FacilityMeltdown}");
            Log.LogInfo($"[LethalCCTV] Soft-dep Y4NGZUpgrades: {SoftDeps.Y4NGZUpgrades}");
            // This plugin owns the interior support spawner's (mainframe + Company Stash)
            // lifecycle calls: prefab warm-up here, the per-frame tick and the round reset in
            // CctvRoundLifecyclePatches.
            InteriorSupportSpawner.WarmUpRuntimePrefabs();
            Y4NGZCompany.Facility.Security.Drone.SecurityDroneAssets.EnsureRegistered();

            // Y4NGZCompany raises this before it grants a companion-mod placement request, so
            // an already-spawned mainframe's footprint is reserved before anything else can be
            // placed on top of it.
            InteriorFixtureHooks.BeforeExternalPlacementRequest +=
                InteriorSupportSpawner.RegisterExistingMainframeBeforePlacementRequests;
            InteriorFixtureHooks.FixturePreviewFactory = InteriorSupportSpawner.CreatePlacementPreview;

            // The CCTV sticky note is authored through the F9 Y4NGZDebugTools
            // ghost editor, which reaches Y4NGZCompany's authored-placement debug API
            // by reflection; that API routes ship-scoped kinds here. The note's pose
            // is ship-local (anchor under the station root), so it persists in this
            // plugin's own station placement profile, never in the tile-local store.
            ShipScopedPlacementHooks.SaveHandler = CCTVOperatorStation.SaveShipScopedPlacement;
            ShipScopedPlacementHooks.SavedPoseResolver = CCTVOperatorStation.TryGetShipScopedSavedPose;
            ShipScopedPlacementHooks.DeleteHandler = CCTVOperatorStation.DeleteShipScopedPlacement;

            CameraPlacementReviewStore.Load();
            AuthoredInteriorPlacementStore.Load();
            InteriorAuthoredPlacementStore.Load();

            // Registers the meltdown-start listener once for the process lifetime;
            // MeltdownAPI exposes no unregister, so this must not be per-round. The compat
            // bridge itself lives in Y4NGZCore so every package shares one
            // copy, so the CCTV-specific reaction is subscribed here rather than hard-coded
            // inside the bridge.
            FacilityMeltdownCompat.MeltdownStarted += CctvSecurityDirector.OnFacilityMeltdownStarted;
            FacilityMeltdownCompat.Initialize();

            var filter = new TileExclusionFilter(Config);
            CameraSpawner = new DungeonCameraSpawner(Config, filter);
            CameraSpawner.CamerasReady += OnCamerasReady;
            CameraSpawner.PassSuperseded += SupersedeCameraPass;

            // The camera prop bundle is read here, at boot. Props are built by the camera
            // pass's staged slices, which must never pay the ~60 ms bundle read; a later
            // config toggle still loads it lazily.
            if (Config.PhysicalCameraVisualsEnabled.Value)
                PhysicalCameraVisualLoader.TryLoad();

            // Display-side night-vision hot reload. SettingChanged on either
            // of the two entries pushes fresh values into every live quad material.
            Config.NightVisionParamsChanged += OnNightVisionParamsChanged;

            // LcInputActions wiring and the focus audio sources. Constructed once
            // at plugin load; persists across scene transitions under the plugin host.
            MonitorFocus.Initialize();
            Y4NGZPlayerAnimationBridge.Initialize();
            CCTVMonitorFeedSync.Initialize();
            SupportCameraSync.Initialize();
            CctvDeviceCommands.Initialize();
            CctvOutlineManager.Initialize();
            if (Config.ReconLoggingEnabled.Value)
                Log.LogWarning($"[LethalCCTV] CCTV outline diagnostics armed. build={SurveillancePluginInfo.PLUGIN_VERSION}");
            CCTVMarkerManager.Initialize();
            CCTVWalkieTalkieBridge.Initialize();

            // RoundManager.OnFinishedGeneratingDungeon is an instance event on the
            // RoundManager singleton, which does not exist yet at chainload. Defer the
            // subscription via a coroutine that polls until RoundManager.Instance is up.
            _subscribeCoroutine = StartCoroutine(SubscribeWhenRoundManagerReady());
            }
            catch (System.Exception ex)
            {
                logger.LogError($"[LethalCCTV] Awake failed before camera spawner startup completed: {ex}");
            }
        }

        private void ApplyHarmonyPatchesSafe()
        {
            _harmony = new Harmony(SurveillancePluginInfo.PLUGIN_GUID);
            TryPatch(typeof(QuickMenuPatch));
            TryPatch(typeof(CameraOperatorOpenMenuPerformedPatch));
            TryPatch(typeof(CameraOperatorPingScanPatch));
            TryPatch(typeof(CameraOperatorScanNodesPatch));
            TryPatch(typeof(CameraOperatorActivateItemPatch));
            TryPatch(typeof(CameraOperatorActivateItemCancelPatch));
            TryPatch(typeof(CameraOperatorJumpPerformedPatch));
            TryPatch(typeof(CameraOperatorPlayerUpdatePatch));
            TryPatch(typeof(CameraOperatorPlayerLookInputPatch));
            TryPatch(typeof(CCTVOperatorAnimSyncSuppressPatch));
            TryPatch(typeof(CCTVMonitorModeButtonPatch));
            TryPatch(typeof(CCTVMonitorModeShipLeavePatch));
            TryPatch(typeof(CCTVMonitorOwnershipManualCameraRendererUpdatePatch));
            TryPatch(typeof(CCTVMonitorOwnershipStartOfRoundLateUpdatePatch));
            TryPatch(typeof(Y4NGZCompany.ShipSystems.Surveillance.BodycamRecLandingPatch));
            // This plugin resets its own round state.
            TryPatch(typeof(CctvRoundLifecyclePatches));
            TryPatch(typeof(CctvInteriorSupportTickPatch));
            TryPatch(typeof(CctvPlanetCardTextPatch));
            TryPatch(typeof(CctvPlanetCardHook));
            TryPatch(typeof(CctvPlanetCardResetPatch));
            // Vanilla's shotgun damage pass is enemy-only, so a camera can only be
            // shot if we add the pass ourselves.
            TryPatch(typeof(Y4NGZCompany.Facility.Cameras.CctvShotgunCameraPatch));
            // BetterArmory ignores the trigger collider CCTV needs for its hitbox;
            // this optional reflection patch reproduces its authoritative pellet traces.
            TryPatch(typeof(Y4NGZCompany.Facility.Cameras.BetterArmoryCameraDamagePatch));
            // Mainframe Intercom PA. The Dissonance playback tap is resolved by name and
            // skipped when missing (the PA then stays unavailable); the voice patches keep a remote
            // operator 2D and the local operator's push-to-talk mic open.
            TryPatch(typeof(Y4NGZCompany.Facility.Cameras.CctvIntercomPaTapPatch));
            TryPatch(typeof(Y4NGZCompany.Facility.Cameras.CctvIntercomPaVoicePatches));
            // CCTV station feed sound: its voice tap shares the PA tap's Dissonance target and is
            // skipped with it; the one-shot mirror is inert unless the feed sound runs.
            TryPatch(typeof(CctvFeedVoiceTapPatch));
            TryPatch(typeof(CctvFeedOneShotPatch));
            TryPatch(typeof(CctvFeedSoundVoicePatch));
            // Core builds the gates and installs the two entrance patches; Contracted's assets win when it is installed.
            CctvLockdownAssets.Register();
            // Security shutdown guards (doors, power, breaker); inert unless a shutdown holds.
            TryPatch(typeof(SecurityShutdownPatches));
            TryPatch(typeof(CctvTerminalOwnershipLifecyclePatch));
            // Purchased and free terminals reload through vanilla SpawnUnlockable, which
            // must wake/restore the inactive network-prefab template.
            TryPatch(typeof(CctvTerminalStoreSpawnPatch));
            // Vanilla STORE rows: no Bodycam row while its buy is blocked; an owned CCTV Terminal shows no price.
            TryPatch(typeof(CctvVanillaStoreRowsPatch));
            // Saved ship items are cloned from Item.spawnPrefab, so the inactive
            // sticky note template is woken for the load the same way.
            TryPatch(typeof(CctvStickyNoteLoadPatch));
            // Spawn/despawn registry behind the CCTV target cache. One class per
            // boundary so a failed target cannot take the other categories with it.
            TryPatch(typeof(CctvTargetRegistryNetworkSpawnPatch));
            TryPatch(typeof(CctvTargetRegistryNetworkDespawnPatch));
            TryPatch(typeof(CctvTargetRegistryItemPatches));
            TryPatch(typeof(CctvTargetRegistryEnemyPatches));
            TryPatch(typeof(CctvTargetRegistryEntrancePatch));
            TryPatch(typeof(CctvTargetRegistryDevicePatches));
            TryPatch(typeof(CctvTargetRegistryStashPatch));
            // Mainframe SECURITY OFF keeps hazards off and SPAWN SUPPRESS holds the vents;
            // both inert until the action runs. One class per hazard type.
            TryPatch(typeof(SecurityTurretLockPatches));
            TryPatch(typeof(SecurityLandmineLockPatches));
            TryPatch(typeof(SecuritySpikeTrapLockPatches));
            TryPatch(typeof(Y4NGZCompany.Facility.Mainframe.MainframeSpawnSuppressPatch));
            TryPatch(typeof(Y4NGZCompany.Facility.Security.Drone.SecurityDroneAgentEnablePatch));
            TryPatch(typeof(Y4NGZCompany.Facility.Security.Drone.SecurityDroneLifecyclePatches));
            TryPatch(typeof(Y4NGZCompany.Facility.Security.Drone.SecurityDroneShovelPatch));
            TryPatch(typeof(CctvFeedLightingCullPatch));
            // The vanilla ship-monitor render gate patches by hand on its own Harmony
            // id (ordered after GI/OBC), with or without either mod; it guards itself.
            VanillaMonitorRenderGate.Install();
            // First Person View hides the vanilla arms the operator session presents; the
            // compat patches it by hand on its own Harmony id and no-ops without the mod.
            FirstPersonViewCompat.Install();
        }

        private void TryPatch(System.Type patchType)
        {
            try
            {
                // PatchAll(Type) without the result: a class whose Prepare declined patches nothing.
                System.Collections.Generic.List<System.Reflection.MethodInfo> patched =
                    _harmony.CreateClassProcessor(patchType, allowUnannotatedType: true).Patch();
                if (patched != null && patched.Count > 0)
                    Log.LogInfo($"[LethalCCTV] Harmony patch applied: {patchType.Name}");
                else
                    Log.LogInfo($"[LethalCCTV] Harmony patch not applied: {patchType.Name} patched no method.");
            }
            catch (System.Exception ex)
            {
                Log.LogWarning($"[LethalCCTV] Harmony patch skipped: {patchType.Name}: {ex.GetType().Name}: {ex.Message}");
            }
        }

        /// <summary>Binds <see cref="CctvRoundEventSubscriptions"/> to the live handlers, once per process.</summary>
        private static void SubscribeRoundEvents()
        {
            CctvRoundEventSubscriptions.Subscribe(
                CctvSupportState.EnsureInitialized,
                CctvPlanetCardPresentation.End,
                Y4NGZCompany.Facility.Security.Drone.SecurityDroneLifecyclePatches.OnSessionStarted,
                message => Log.LogWarning(message));
        }

        private IEnumerator SubscribeWhenRoundManagerReady()
        {
            while (RoundManager.Instance == null)
            {
                yield return null;
            }
            CameraSpawner.Subscribe(RoundManager.Instance);
            _subscribeCoroutine = null;
        }

        /// <summary>The CamerasReady follow-ups: station ensure, focus
        /// teardown, registry rebuild, alarm fixture spawn, quad-monitor render-texture
        /// allocation. The first four run inside the CamerasReady call, i.e. at the end of the
        /// camera pass (the frame its last staged prop is built); monitor spawn waits one
        /// more frame.</summary>
        private Coroutine _camerasReadyCoroutine;

        /// <summary>This round's station is being prepared (the follow-ups run from the registry
        /// rebuild to the base Assign); <see cref="ShipCameraFeeds"/> queues its feeds into it.</summary>
        internal static bool CamerasReadyFollowUpsRunning => Instance != null && Instance._camerasReadyCoroutine != null;

        private void OnCamerasReady(IReadOnlyList<CCTVCamera> cameras)
        {
            StopCamerasReadyFollowUps();
            int passGeneration = CameraSpawner != null ? CameraSpawner.PassGeneration : 0;
            _camerasReadyCoroutine = StartCoroutine(RunCamerasReadyFollowUps(cameras, passGeneration));
        }

        /// <summary>Also the spawner's PassSuperseded handler. A camera pass that starts or
        /// is cancelled ends the previous pass's follow-ups, which would otherwise bind the next
        /// pass's holders (the shared camera list) before that pass is ready.</summary>
        private void SupersedeCameraPass()
        {
            StopCamerasReadyFollowUps();
            SupportCameraSync.BeforeRebuild();
        }

        internal static void ResetCameraPass()
        {
            Instance?.StopCamerasReadyFollowUps();
            SupportCameraSync.Reset();
        }

        private void StopCamerasReadyFollowUps()
        {
            if (_camerasReadyCoroutine == null) return;

            StopCoroutine(_camerasReadyCoroutine);
            _camerasReadyCoroutine = null;
            QuadCameraAssignment.DiscardPreparedOrder();
        }

        /// <summary>The follow-ups' own check after each yield, for a pass that moved on
        /// without stopping them. Only the running follow-up can reach it, so it owns the handle.</summary>
        private bool CamerasReadyPassSuperseded(int passGeneration)
        {
            if (CameraSpawner == null || CameraSpawner.PassGeneration == passGeneration) return false;

            QuadCameraAssignment.DiscardPreparedOrder();
            _camerasReadyCoroutine = null;
            return true;
        }

        /// <summary>A cameras-ready MoveNext above this is reported with its per-call
        /// breakdown. The coroutine runs outside LateUpdate, so the slow-pass report never sees
        /// it.</summary>
        private const double CamerasReadyStepLogThresholdMilliseconds = 20.0;

        private IEnumerator RunCamerasReadyFollowUps(IReadOnlyList<CCTVCamera> cameras, int passGeneration)
        {
            // The registry rebuild below starts with Cameras.Clear(). Nothing may
            // register a supplementary camera until it has run.
            SecurityRegistryReadyForRound = false;

            // One QPC read per call; the line is only built over the threshold.
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();

            // Station + focus teardown. ForceExit must run before anything
            // rebinds, because the previous round's active-pane holder is already a
            // destroyed Unity object by the time this fires.
            CCTVOperatorStation.Ensure();
            long t1 = System.Diagnostics.Stopwatch.GetTimestamp();

            // Dungeon regen destroys the previous round's CCTVCamera GOs.
            // If a player is mid-focus when this fires, their active-pane
            // holder is about to become a destroyed-Unity-object; force-exit
            // first so disableLookInput stash-restore runs cleanly before
            // the new round's rebind.
            MonitorFocus.ForceExit("dungeon-regen");
            long t2 = System.Diagnostics.Stopwatch.GetTimestamp();
            MonitorFocus.ClearZoomState();
            long t3 = System.Diagnostics.Stopwatch.GetTimestamp();
            CCTVMarkerManager.ClearAll();
            long t4 = System.Diagnostics.Stopwatch.GetTimestamp();
            CctvTargetCache.Clear();
            long t6 = System.Diagnostics.Stopwatch.GetTimestamp();

            // Registry rebuild. The token is raised the instant RegisterCameras
            // returns, so a support injector parked on it resumes no earlier than the
            // following frame - strictly after Cameras.Clear().
            CctvSecurityCameraRegistry.RegisterCameras(cameras);
            SupportCameraSync.BaseReady(cameras);
            SecurityRegistryReadyForRound = true;
            long t7 = System.Diagnostics.Stopwatch.GetTimestamp();

            // Alarm fixture spawn (local on every peer): the budgeted runner starts now when an
            // inside teleport already exists, otherwise its own deferred wait for them first.
            InteriorAlarmSpawner.SpawnForRegisteredCameras();
            long t8 = System.Diagnostics.Stopwatch.GetTimestamp();

            double step1Milliseconds = TicksToMilliseconds(t8 - t0);
            if (step1Milliseconds > CamerasReadyStepLogThresholdMilliseconds)
            {
                double station = TicksToMilliseconds(t1 - t0);
                double forceExit = TicksToMilliseconds(t2 - t1);
                double zoom = TicksToMilliseconds(t3 - t2);
                double markers = TicksToMilliseconds(t4 - t3);
                double targetCache = TicksToMilliseconds(t6 - t4);
                double register = TicksToMilliseconds(t7 - t6);
                double alarms = TicksToMilliseconds(t8 - t7);
                string largest = "station";
                double largestMs = station;
                PickLargestStep(ref largest, ref largestMs, "forceExit", forceExit);
                PickLargestStep(ref largest, ref largestMs, "zoom", zoom);
                PickLargestStep(ref largest, ref largestMs, "markers", markers);
                PickLargestStep(ref largest, ref largestMs, "targetCache", targetCache);
                PickLargestStep(ref largest, ref largestMs, "register", register);
                PickLargestStep(ref largest, ref largestMs, "alarms", alarms);
                Log.LogWarning(
                    $"[LethalCCTV.Timing] cameras-ready step 1 took {step1Milliseconds:0.0}ms: " +
                    $"station={station:0.0}ms forceExit={forceExit:0.0}ms zoom={zoom:0.0}ms " +
                    $"markers={markers:0.0}ms targetCache={targetCache:0.0}ms " +
                    $"register={register:0.0}ms alarms={alarms:0.0}ms; largest={largest} (#1433)");
            }
            yield return null;
            if (CamerasReadyPassSuperseded(passGeneration)) yield break;

            // Next frame - monitor spawn and render-texture allocation.
            long s0 = System.Diagnostics.Stopwatch.GetTimestamp();
            bool purchased = CCTVTerminalUnlockable.IsPurchased();
            long s1 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!purchased)
            {
                AbandonCamerasReadyUnpurchased();
                yield break;
            }

            // Spawn idempotent across rounds: reuses the existing monitor + RTs.
            // Assign clears any prior round's binds via its own Unassign() call.
            QuadMonitor.Spawn();
            long s2 = System.Diagnostics.Stopwatch.GetTimestamp();
            // The camera page order is built here, provisionally; Assign commits it
            // on the next frame (it re-orders only if its input changed in between).
            QuadCameraAssignment.PrepareAssign(cameras);
            long s3 = System.Diagnostics.Stopwatch.GetTimestamp();

            double step2Milliseconds = TicksToMilliseconds(s3 - s0);
            if (step2Milliseconds > CamerasReadyStepLogThresholdMilliseconds)
            {
                double purchase = TicksToMilliseconds(s1 - s0);
                double spawn = TicksToMilliseconds(s2 - s1);
                double order = TicksToMilliseconds(s3 - s2);
                // Top-level calls only.
                string largest = "purchase";
                double largestMs = purchase;
                PickLargestStep(ref largest, ref largestMs, "spawn", spawn);
                PickLargestStep(ref largest, ref largestMs, "order", order);
                Log.LogWarning(
                    $"[LethalCCTV.Timing] cameras-ready step 2 took {step2Milliseconds:0.0}ms: " +
                    $"purchase={purchase:0.0}ms spawn={spawn:0.0}ms order={order:0.0}ms; " +
                    $"largest={largest} (#1433, #1498)");
            }
            yield return null;
            if (CamerasReadyPassSuperseded(passGeneration)) yield break;

            // Next frame - bindings and the feed reassert.
            long a0 = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!CCTVTerminalUnlockable.IsPurchased())
            {
                AbandonCamerasReadyUnpurchased();
                yield break;
            }
            // Assign only arms the radar prewarm; LateUpdate pays the raster from the
            // next frame on, in ~3 ms slices, and logs its own line when it publishes.
            QuadCameraAssignment.Assign(cameras);
            long a1 = System.Diagnostics.Stopwatch.GetTimestamp();
            // The monitor keeps the vanilla display until a player actually
            // enters CCTV; reassert whatever the shared feed
            // state currently says instead of forcing CCTV mode on.
            CCTVMonitorFeedSync.ApplyFeedToDisplay();
            long a2 = System.Diagnostics.Stopwatch.GetTimestamp();

            double step3Milliseconds = TicksToMilliseconds(a2 - a0);
            if (step3Milliseconds > CamerasReadyStepLogThresholdMilliseconds)
            {
                double assign = TicksToMilliseconds(a1 - a0);
                double feed = TicksToMilliseconds(a2 - a1);
                Log.LogWarning(
                    $"[LethalCCTV.Timing] cameras-ready step 3 took {step3Milliseconds:0.0}ms: " +
                    $"assign={assign:0.0}ms feed={feed:0.0}ms; largest={(assign >= feed ? "assign" : "feed")} (#1498)");
            }
            _camerasReadyCoroutine = null;
        }

        private void AbandonCamerasReadyUnpurchased()
        {
            QuadCameraAssignment.DiscardPreparedOrder();
            QuadCameraAssignment.Unassign();
            QuadMonitor.Despawn();
            ResetPersistentMonitorWarm();
            Log.LogInfo("[LethalCCTV] CCTV terminal not purchased; camera feeds remain offline.");
            _camerasReadyCoroutine = null;
        }

        private static void PickLargestStep(ref string largestName, ref double largestMs, string name, double ms)
        {
            if (ms <= largestMs) return;
            largestName = name;
            largestMs = ms;
        }

        private void OnNightVisionParamsChanged()
        {
            QuadMonitor.ApplyNightVisionParams();
        }

        /// <summary>Diagnostic timing for LateUpdate: the method total cannot say which
        /// subsystem owns a hitch. Every step is timed every frame (one QPC
        /// read per step); when a full pass exceeds the threshold, the breakdown below names the
        /// culprit, including an "unattributed" remainder covering the work that runs outside
        /// RunLateUpdateStep (camera-spawner subscribe, monitor spawn probe, feed clears).</summary>
        private const double SlowPassLogThresholdMilliseconds = 5.0;
        /// <summary>Threshold used when the diagnostics toggle is off. 5 ms is an
        /// investigation threshold, not a problem threshold. One frame at 60 fps is the
        /// point at which a pass is a real problem, so that is what an ordinary session
        /// reports on.</summary>
        private const double SlowPassPlayThresholdMilliseconds = 16.0;
        private const float SlowPassLogIntervalSeconds = 5f;
        /// <summary>Severity escape hatch for the 5s throttle: an ordinary 5-10ms pass can arm the
        /// throttle moments before a far worse one and hide its breakdown. Passes this
        /// far above budget are rare enough to log unconditionally, and they are precisely the
        /// ones worth reading.</summary>
        private const double ExtremePassLogThresholdMilliseconds = 60.0;
        private static readonly Dictionary<string, double> _frameStepMilliseconds = new Dictionary<string, double>(32);
        private static readonly Dictionary<string, double> _frameNestedStepMilliseconds = new Dictionary<string, double>(32);
        private static float _nextSlowPassLogAt;
        private static double _harnessMilliseconds;
        // Tile AABB memo counters at pass start; the Slow/EXTREME line reports the
        // pass's own uncached computes and churn hits.
        private static long _passTileAabbUncachedComputesAtStart;
        private static long _passTileAabbUncachedTicksAtStart;
        private static long _passTileAabbChurnHitsAtStart;

        private void LateUpdate()
        {
            // This host must pump the shared registry too, for the same reason
            // the Contracted and Ship Systems hosts do: the registry holds subscribers that belong
            // to no one plugin - the cross-plugin module handshake is registered by Y4NGZCore - and
            // on a profile with LethalCCTV installed but neither of the other two, nothing else
            // would ever call it and the handshake would silently never run.
            //
            // Every host pumps the WHOLE list, not its own subscribers, so the ModuleTickOrder
            // sequence survives having several hosts; ModuleTickRegistry.Tick(int) is frame-scoped,
            // so whichever host Unity reaches first that frame does the work and the others return
            // 0. Outside the try/finally on purpose: this pump has its own per-subscriber isolation
            // and its own fault log, and it must not be attributed to CCTV's timing report.
            Y4NGZCore.Lifecycle.ModuleTickRegistry.Tick(Time.frameCount);

            _frameStepMilliseconds.Clear();
            _frameNestedStepMilliseconds.Clear();
            _harnessMilliseconds = 0.0;
            _passTileAabbUncachedComputesAtStart = DungeonCameraSpawner.TileAabbUncachedComputes;
            _passTileAabbUncachedTicksAtStart = DungeonCameraSpawner.TileAabbUncachedTicks;
            _passTileAabbChurnHitsAtStart = DungeonCameraSpawner.TileAabbChurnHits;
            long passStart = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                LateUpdateCore();
            }
            finally
            {
                ReportSlowPass(TicksToMilliseconds(System.Diagnostics.Stopwatch.GetTimestamp() - passStart));
                if (Config != null && Config.CameraTraceEnabled != null && Config.CameraTraceEnabled.Value)
                {
                    CctvCameraTrace.Tick();
                    CctvFeedSwitchTrace.Tick();
                }
            }
        }

        private static double TicksToMilliseconds(long ticks)
        {
            return ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        private void ReportSlowPass(double passMilliseconds)
        {
            bool diagnostics = Config?.PerformanceTimingLogging?.Value == true;
            if (passMilliseconds < (diagnostics
                    ? SlowPassLogThresholdMilliseconds
                    : SlowPassPlayThresholdMilliseconds))
                return;

            bool extreme = passMilliseconds >= ExtremePassLogThresholdMilliseconds;
            if (!extreme && Time.unscaledTime < _nextSlowPassLogAt)
                return;

            _nextSlowPassLogAt = Time.unscaledTime + SlowPassLogIntervalSeconds;
            _frameStepMilliseconds["RunLateUpdateStep.Harness"] = _harnessMilliseconds;

            double attributed = 0.0;
            var line = new System.Text.StringBuilder(320);
            line.Append(extreme
                ? "[LethalCCTV.Timing] EXTREME LateUpdate pass "
                : "[LethalCCTV.Timing] Slow LateUpdate pass ");
            line.Append(passMilliseconds.ToString("0.00"));
            line.Append("ms (cameras=");
            line.Append(CameraSpawner != null ? CameraSpawner.SpawnedCameras.Count : -1);
            line.Append(", focused=");
            line.Append(MonitorFocus.IsFocused);
            line.Append("):");
            foreach (KeyValuePair<string, double> step in _frameStepMilliseconds)
            {
                attributed += step.Value;
                if (step.Value < 0.5)
                    continue;
                line.Append(' ');
                line.Append(step.Key);
                line.Append('=');
                line.Append(step.Value.ToString("0.00"));
                line.Append("ms");
            }

            // Nested timings explain an opaque outer step without contributing to the
            // top-level attribution sum (which would otherwise double-count their time).
            foreach (KeyValuePair<string, double> step in _frameNestedStepMilliseconds)
            {
                if (step.Value < 0.5)
                    continue;
                line.Append(' ');
                line.Append(step.Key);
                line.Append('=');
                line.Append(step.Value.ToString("0.00"));
                line.Append("ms");
            }

            long aabbUncached = DungeonCameraSpawner.TileAabbUncachedComputes - _passTileAabbUncachedComputesAtStart;
            if (aabbUncached > 0)
            {
                line.Append(" aabbUncached=");
                line.Append(aabbUncached);
                line.Append('(');
                line.Append(TicksToMilliseconds(
                    DungeonCameraSpawner.TileAabbUncachedTicks - _passTileAabbUncachedTicksAtStart).ToString("0.00"));
                line.Append("ms)");
            }

            long aabbChurnHits = DungeonCameraSpawner.TileAabbChurnHits - _passTileAabbChurnHitsAtStart;
            if (aabbChurnHits > 0)
            {
                line.Append(" aabbChurnHits=");
                line.Append(aabbChurnHits);
            }

            double unattributed = passMilliseconds - attributed;
            if (unattributed >= 0.5)
            {
                line.Append(" unattributed=");
                line.Append(unattributed.ToString("0.00"));
                line.Append("ms");
            }

            // An extreme pass is a fault worth shouting about whatever the toggle says. An
            // ordinary slow pass is profiling detail, so it only reaches Warning while the
            // diagnostics toggle is on.
            if (extreme || diagnostics)
                Log?.LogWarning(line.ToString());
            else
                Log?.LogInfo(line.ToString());
        }

        /// <summary>Adds time to a nested step on this pass's Slow/EXTREME line. A step recorded
        /// outside a pass (SyncRightMonitor from PrimeMonitorOwnershipNow, a test pumping the
        /// scheduler directly) is dropped by the clear at the start of the next pass.</summary>
        internal static void RecordLateUpdateNestedStep(string stepName, long elapsedTicks)
        {
            _frameNestedStepMilliseconds.TryGetValue(stepName, out double accumulated);
            _frameNestedStepMilliseconds[stepName] = accumulated + TicksToMilliseconds(elapsedTicks);
        }

        // Cached delegates for the steps that wrap instance methods or need a closure. Allocating
        // these per frame would show up as GC pressure in the very profile this instrumentation
        // exists to read.
        private System.Action _stepCameraSpawnerSubscribe;
        private System.Action _stepCameraSpawnerStagedProps;
        private System.Action _stepTerminalNotPurchasedTeardown;
        private System.Action _stepEnsurePersistentMonitor;
        private System.Action _stepClearFeedsWhenShipPhaseBegins;
        private System.Action _stepReadFocusState;
        private System.Action _stepSweepMotorTickAll;
        private System.Action _stepRenderSchedulerPump;
        private System.Action _stepShipCameraFeedsTick;
        private System.Action _stepMovingCameraFeedsTick;
        private bool _focusedThisFrame;

        // The unpurchased teardown is latched: it runs once per unpurchased transition
        // and re-arms as soon as the terminal is purchased again (the purchased branch
        // below clears the latch).
        private bool _unpurchasedTeardownDone;

        private void EnsureLateUpdateStepDelegates()
        {
            if (_stepCameraSpawnerSubscribe != null) return;

            _stepCameraSpawnerSubscribe = SubscribeCameraSpawner;
            _stepCameraSpawnerStagedProps = StepCameraSpawnerStagedProps;
            _stepTerminalNotPurchasedTeardown = TearDownForUnpurchasedTerminal;
            _stepEnsurePersistentMonitor = EnsurePersistentMonitor;
            _stepClearFeedsWhenShipPhaseBegins = ClearFeedsWhenShipPhaseBegins;
            _stepReadFocusState = ReadFocusState;
            _stepSweepMotorTickAll = TickCameraSweepMotors;
            _stepRenderSchedulerPump = CctvRenderScheduler.Pump;
            _stepShipCameraFeedsTick = ShipCameraFeeds.Tick;
            _stepMovingCameraFeedsTick = MovingCameraFeeds.Tick;
        }

        // Re-subscribe every frame (reference-compare no-op when unchanged):
        // RoundManager is recreated when the player quits to the menu and
        // re-hosts, and the one-shot Awake coroutine only ever sees the first
        // instance.
        private void SubscribeCameraSpawner()
        {
            if (RoundManager.Instance != null)
                CameraSpawner?.Subscribe(RoundManager.Instance);
        }

        private void StepCameraSpawnerStagedProps()
        {
            CameraSpawner?.StepStagedPropPass();
        }

        private void TickCameraSweepMotors()
        {
            // A camera pass still building its staged props holds its cameras at the pose
            // placement validated, so every prop is built against that pose; the sweep starts
            // with CamerasReady and the registry that drives it.
            if (DungeonCameraSpawner.SpawnPipelineInProgress) return;
            CctvCameraSweepMotor.TickAll(CameraSpawner != null
                ? CameraSpawner.SpawnedCameras
                : QuadCameraAssignment.AllAssignedCameras);
        }

        /// <summary>MonitorFocus.IsFocused is read several times per pass and gates most of the
        /// focused-only work; timing the read separately keeps it out of "unattributed".</summary>
        private void ReadFocusState()
        {
            _focusedThisFrame = MonitorFocus.IsFocused;
        }

        private void TearDownForUnpurchasedTerminal()
        {
            // Latch: nothing below re-creates state while unpurchased, so a
            // second pass is pure waste. The latch is cleared when the terminal
            // becomes purchased (LateUpdateCore) and is bypassed here whenever
            // live state reappeared anyway (a monitor spawned, focus entered),
            // which covers a new round starting in an unpurchased state.
            bool hasLiveState = QuadMonitor.MonitorRoot != null || QuadMonitor.SpawnInProgress || MonitorFocus.IsFocused;
            if (_unpurchasedTeardownDone && !hasLiveState)
                return;
            _unpurchasedTeardownDone = true;

            if (MonitorFocus.IsFocused)
                MonitorFocus.ForceExit("terminal-not-purchased");
            // A staged build that was under way when the purchase went away owns render
            // textures and materials nothing else will free.
            QuadMonitor.AbortSpawn("terminal-not-purchased");
            if (QuadMonitor.MonitorRoot != null)
            {
                QuadCameraAssignment.Unassign();
                QuadMonitor.Despawn();
            }
            ResetPersistentMonitorWarm();
            CCTVMarkerManager.ClearAll();
            CctvRenderScheduler.CancelAll();
            CCTVVanillaMonitorDisplay.Shutdown();
            CCTVFocusControlsOverlay.Shutdown();
            CctvFeedSound.Shutdown();
        }

        private void LateUpdateCore()
        {
            // Covers any placement pass observed running before CamerasReady fired,
            // while the registry still holds last round's cameras. The flag stays set
            // across the staged prop frames after the dungeon-finished event, and this holds the
            // token closed for all of them. One bool read per frame.
            if (DungeonCameraSpawner.SpawnPipelineInProgress)
            {
                SecurityRegistryReadyForRound = false;
                _staleRegistryTokenFrames = 0;
            }
            else if (!SecurityRegistryReadyForRound && _camerasReadyCoroutine == null)
            {
                // Staleness recovery. The token is only ever raised by the follow-up
                // coroutine, so a pipeline that dies before raising CamerasReady (its
                // exception is swallowed inside the spawner) or a coroutine stopped
                // mid-window would latch it false for the rest of the session, and every
                // later support-injection pass would burn its full 600-frame wait. If the
                // pipeline flag is clear and no follow-up is running, nothing is coming to
                // raise it - so raise it here. The few-frame delay keeps this off the
                // legitimate handoff window between the pipeline clearing its flag and
                // StartCoroutine assigning the handle.
                if (++_staleRegistryTokenFrames >= StaleRegistryTokenRecoveryFrames)
                {
                    _staleRegistryTokenFrames = 0;
                    SecurityRegistryReadyForRound = true;
                    Log?.LogDebug(
                        "[LethalCCTV] Security registry token was still closed with no camera " +
                        "pipeline or CamerasReady follow-up running; reopening it so support " +
                        "camera injection is not blocked.");
                }
            }
            else
            {
                _staleRegistryTokenFrames = 0;
            }

            EnsureLateUpdateStepDelegates();
            RunLateUpdateStep("CameraSpawner.Subscribe", _stepCameraSpawnerSubscribe);
            // One budgeted slice of the camera props the dungeon-finished pass staged; the
            // slice that builds the last one raises CamerasReady. Ahead of the purchase gate:
            // the cameras, their registry and the alarm fixtures do not depend on the terminal.
            if (DungeonCameraSpawner.SpawnPipelineInProgress)
                RunLateUpdateStep("DungeonCameraSpawner.StepStagedPropPass", _stepCameraSpawnerStagedProps);
            RunLateUpdateStep("CCTVOperatorStation.Ensure", CCTVOperatorStation.Ensure);
            RunLateUpdateStep("CCTVOperatorStation.TickStation", CCTVOperatorStation.TickStation);
            RunLateUpdateStep("Y4NGZPlayerAnimationBridge.Tick", Y4NGZPlayerAnimationBridge.Tick);
            RunLateUpdateStep("CctvCameraSweepMotor.TickAll", _stepSweepMotorTickAll);
            // Both run regardless of purchase state: the buttons module owns the
            // power-toggle removal and the pre-purchase hover tips, and the feed
            // sync resolves claim timeouts.
            RunLateUpdateStep("SupportCameraSync.Tick", SupportCameraSync.Tick);
            RunLateUpdateStep("CCTVMonitorFeedSync.Tick", CCTVMonitorFeedSync.Tick);
            RunLateUpdateStep("CCTVVanillaMonitorButtons.Tick", CCTVVanillaMonitorButtons.Tick);
            RunLateUpdateStep("CCTVAccessButton.Tick", CCTVAccessButton.Tick);

            if (!CCTVTerminalUnlockable.IsPurchased())
            {
                // This branch throttles the compat tick to IdleCompatTickIntervalSeconds like the
                // purchased branch below. The unpurchased tick only suppresses store entries and
                // tears feeds down, so it needs no frame cadence; the reflection/material probe
                // work inside measured 4.77ms on a zero-camera pass.
                if (Time.unscaledTime >= _nextIdleCompatTickAt)
                {
                    _nextIdleCompatTickAt = Time.unscaledTime + IdleCompatTickIntervalSeconds;
                    RunLateUpdateStep("OpenBodyCamsCompat.Tick", OpenBodyCamsCompat.Tick);
                }
                RunLateUpdateStep("TerminalNotPurchased.Teardown", _stepTerminalNotPurchasedTeardown);
                return;
            }

            // Purchased: re-arm the unpurchased teardown for the next transition.
            _unpurchasedTeardownDone = false;

            // Behind the purchase gate deliberately. The note is the CCTV
            // system's controls reference, so a profile that has not bought the
            // system must not find one lying in the ship.
            RunLateUpdateStep("CCTVStickyNoteItem.EnsureSpawnedInShip", CCTVStickyNoteItem.EnsureSpawnedInShip);
            RunLateUpdateStep("EnsurePersistentMonitor", _stepEnsurePersistentMonitor);
            // One ~3 ms slice of the round-start radar raster Assign armed, before the
            // right-screen and focus-inset consumers read the map this frame.
            if (RadarOverlay.PrewarmPending)
                RunLateUpdateStep("RadarOverlay.StepPrewarm", RadarOverlay.StepPrewarm);
            RunLateUpdateStep("CCTVVanillaMonitorDisplay.Tick", CCTVVanillaMonitorDisplay.Tick);
            RunLateUpdateStep("CctvFeedSound.Tick", CctvFeedSound.Tick);
            RunLateUpdateStep("ClearFeedsWhenShipPhaseBegins", _stepClearFeedsWhenShipPhaseBegins);
            // Re-attach ship hull feeds the round dropped. After the ship-phase clear, so the
            // frame that enters orbit sees the Unassign and does not re-queue them.
            if (ShipCameraFeeds.HasFeeds)
                RunLateUpdateStep("ShipCameraFeeds.Tick", _stepShipCameraFeedsTick);
            if (MovingCameraFeeds.HasFeeds)
                RunLateUpdateStep("MovingCameraFeeds.Tick", _stepMovingCameraFeedsTick);
            RunLateUpdateStep("MonitorFocus.IsFocused", _stepReadFocusState);
            bool focused = _focusedThisFrame;

            // The OpenBodyCams compat ticks every frame while focused, otherwise every
            // IdleCompatTickIntervalSeconds.
            if (focused || Time.unscaledTime >= _nextIdleCompatTickAt)
            {
                _nextIdleCompatTickAt = focused
                    ? Time.unscaledTime
                    : Time.unscaledTime + IdleCompatTickIntervalSeconds;
                RunLateUpdateStep("OpenBodyCamsCompat.Tick", OpenBodyCamsCompat.Tick);
            }
            RunLateUpdateStep("MonitorFocus.TickFrame", MonitorFocus.TickFrame);
            RunLateUpdateStep(
                "Y4NGZPlayerAnimationBridge.TickLocalFirstPersonHandsAfterCamera",
                Y4NGZPlayerAnimationBridge.TickLocalFirstPersonHandsAfterCamera);
            RunLateUpdateStep("CCTVFocusControlsOverlay.Tick", CCTVFocusControlsOverlay.Tick);

            // Per-frame mouselook on the active focus pane. Also owns the
            // once-per-LateUpdate isPlayerDead check (death while focused).
            // Cheap: early-return when not focused.
            RunLateUpdateStep("FocusMouselook.Tick", FocusMouselook.Tick);
            if (focused || CCTVMarkerManager.HasActiveMarkers)
                RunLateUpdateStep("CCTVMarkerManager.Tick", CCTVMarkerManager.Tick);

            // The one place LethalCCTV's manual Camera.Render calls run, after
            // every producer above has stated its request for this frame.
            RunLateUpdateStep("CctvRenderScheduler.Pump", _stepRenderSchedulerPump);
        }

        private void RunLateUpdateStep(string stepName, System.Action action)
        {
            if (action == null) return;

            // Always timed (GetTimestamp is a raw QPC read; negligible next to
            // the work being measured): the per-frame breakdown feeds the slow-pass report.
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

            try
            {
                action();
            }
            catch (System.Exception ex)
            {
                if (Y4NGZCore.Diagnostics.LogGate.Once("LethalCCTV.LateUpdate.step." + stepName, Y4NGZCore.Diagnostics.LogScope.Round))
                    Log.LogError($"[LethalCCTV] LateUpdate step '{stepName}' failed: {ex}");
            }
            finally
            {
                long endedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                long elapsed = endedAt - startedAt;
                _frameStepMilliseconds.TryGetValue(stepName, out double accumulated);
                _frameStepMilliseconds[stepName] = accumulated + TicksToMilliseconds(elapsed);

                // The bookkeeping above runs inside the timed pass but outside every step's own
                // measurement, so it is charged to the harness instead of "unattributed".
                _harnessMilliseconds += TicksToMilliseconds(System.Diagnostics.Stopwatch.GetTimestamp() - endedAt);
            }
        }

        /// <summary>The lobby monitor spawn runs as a short chain of heavy stages, never more than one per
        /// frame (<see cref="ShipStageGate"/> also keeps it off the frames the station, the note
        /// bind and the HUD scan use): the vanilla screen shader probe, the night-vision
        /// shader bundle load, the camera props' shared-asset warm-up, then the <see cref="QuadMonitor.SpawnStep"/> stages that build
        /// the monitor privately and publish it atomically. The first three are latched
        /// process-wide, so they cost a frame only the first time.</summary>
        private bool _persistentMonitorStaging;
        private int _persistentMonitorStageCount;
        private double _persistentMonitorTotalStageMilliseconds;
        private double _persistentMonitorWorstStageMilliseconds;

        /// <summary>Any despawn, abort or failed attempt ends the staging; the next attempt waits
        /// out the 0.5 s throttle and starts again from the first stage that is not latched.</summary>
        private void ResetPersistentMonitorWarm()
        {
            _persistentMonitorStaging = false;
            _persistentMonitorStageCount = 0;
            _persistentMonitorTotalStageMilliseconds = 0.0;
            _persistentMonitorWorstStageMilliseconds = 0.0;
        }

        private void EnsurePersistentMonitor()
        {
            if (QuadMonitor.MonitorRoot != null)
            {
                // Another Spawn caller may have won mid-staging; a later respawn starts over.
                ResetPersistentMonitorWarm();
                return;
            }
            // The throttle gates starting a staged spawn; once started, it advances one
            // stage per frame. It is armed when an attempt actually runs a stage or bails on a
            // precondition, not when the frame was merely taken by another heavy stage.
            bool starting = !_persistentMonitorStaging;
            if (starting && Time.unscaledTime < _nextMonitorSpawnProbeTime)
                return;

            // Spawn's own early-outs, re-checked each staged frame, so nothing is built or
            // warmed where Spawn would bail. Once a build is under way QuadMonitor re-checks the
            // hangar through the root it parented under it; this only adds the purchase check
            // and the abort that releases the partial build.
            if (!CCTVTerminalUnlockable.IsPurchased()
                || (!QuadMonitor.SpawnInProgress && GameObject.Find("Environment/HangarShip") == null))
            {
                if (starting)
                    _nextMonitorSpawnProbeTime = Time.unscaledTime + 0.5f;
                QuadMonitor.AbortSpawn("persistent-monitor-preconditions-lost");
                ResetPersistentMonitorWarm();
                return;
            }

            // One heavy ship-setup stage per frame; another stage owning this frame
            // defers this one to the next.
            if (!ShipStageGate.TryBegin(out long startedAt))
                return;
            if (starting)
                _nextMonitorSpawnProbeTime = Time.unscaledTime + 0.5f;

            string timerName;
            bool didWork;
            bool published = false;
            if (!VanillaShaderInfo.Probed)
            {
                VanillaShaderInfo.EnsureProbed();
                timerName = ShipStageGate.ShaderProbe;
                didWork = true;
            }
            else if (VanillaShaderInfo.ProbeSucceeded && !NightVisionShader.LoadAttempted)
            {
                // Spawn returns straight after a failed probe and never reaches the bundle
                // load. TryLoad only reads the bundle (no render callbacks, unlike
                // NightVisionBaker.TryStart, which the PublishPrepare stage still calls itself).
                NightVisionShader.TryLoad();
                timerName = ShipStageGate.NightVisionLoad;
                didWork = true;
            }
            else if (CCTVCameraVisual.SharedWarmPending)
            {
                // The camera props' shared materials and first particle system, built here so the
                // landing frame's first prop slice does not pay for them. Latched after one run.
                CCTVCameraVisual.WarmSharedAssets();
                timerName = ShipStageGate.CameraVisualWarm;
                didWork = true;
            }
            else
            {
                QuadMonitor.SpawnProgress progress = QuadMonitor.SpawnStep();
                timerName = QuadMonitor.LastSpawnStageTimerName;
                didWork = progress != QuadMonitor.SpawnProgress.Idle;
                published = progress == QuadMonitor.SpawnProgress.Published;
                if (!didWork)
                {
                    // Failed precondition or aborted build: retry through the throttle.
                    _nextMonitorSpawnProbeTime = Time.unscaledTime + 0.5f;
                    ResetPersistentMonitorWarm();
                }
            }

            if (published)
            {
                // Spawn's own Assign-time unassign, charged to the publish stage it belongs to.
                long publishStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                QuadCameraAssignment.Unassign();
                RecordLateUpdateNestedStep("SurveillanceBootstrap.EnsurePersistentMonitor.Publish",
                    System.Diagnostics.Stopwatch.GetTimestamp() - publishStartedAt);
            }

            double stageMilliseconds = TicksToMilliseconds(System.Diagnostics.Stopwatch.GetTimestamp() - startedAt);
            ShipStageGate.End(timerName, startedAt, didWork);
            if (!didWork)
                return;

            _persistentMonitorStaging = true;
            _persistentMonitorStageCount++;
            _persistentMonitorTotalStageMilliseconds += stageMilliseconds;
            if (stageMilliseconds > _persistentMonitorWorstStageMilliseconds)
                _persistentMonitorWorstStageMilliseconds = stageMilliseconds;

            // A failed Spawn retries every 0.5 s, so only a build that actually published
            // is worth a Timing line. It warns only when one stage exceeded 20 ms;
            // the total is spread over frames and is not a hitch measure.
            if (published)
            {
                LogAt(
                    Log,
                    CctvDiagnosticLogPolicy.SpawnReceipt(_persistentMonitorWorstStageMilliseconds),
                    $"[LethalCCTV.Timing] persistent monitor spawn: stages={_persistentMonitorStageCount} " +
                    $"total={_persistentMonitorTotalStageMilliseconds:0.0}ms worstStage={_persistentMonitorWorstStageMilliseconds:0.0}ms (#1498)");
                ResetPersistentMonitorWarm();
                Log.LogInfo("[LethalCCTV] Ship-persistent monitor spawned and initialized to display-off state.");
            }
        }

        private void ClearFeedsWhenShipPhaseBegins()
        {
            StartOfRound sor = StartOfRound.Instance;
            if (sor == null) return;

            bool inShipPhase = sor.inShipPhase;
            if (inShipPhase && !_lastKnownShipPhase)
            {
                MonitorFocus.ForceExit("ship-phase");
                MonitorFocus.ClearZoomState();
                QuadCameraAssignment.Unassign();
                CCTVMarkerManager.ClearAll();
                Log.LogInfo("[LethalCCTV] Ship phase detected; CCTV feeds cleared to display-off state.");
            }
            _lastKnownShipPhase = inShipPhase;
        }

        private void OnApplicationQuit()
        {
            _applicationQuitting = true;
        }

        private void OnDestroy()
        {
            // This teardown unsubscribes the dungeon-generation hook and calls
            // Harmony.UnpatchSelf, so an unexpected destroy silently disables every CCTV
            // system for the rest of the run; announce it.
            if (!_applicationQuitting)
            {
                Log?.LogError(
                    "[LethalCCTV] SurveillanceBootstrap host destroyed outside application shutdown " +
                    $"(frame={Time.frameCount}, host='{(gameObject != null ? gameObject.name : "<null>")}', " +
                    $"scene='{(gameObject != null ? gameObject.scene.name : "<null>")}'). " +
                    "Cameras, interior support and all Harmony patches are going down with it.");
            }

            // Tear the bake down FIRST so a late-firing
            // endCameraRendering callback cannot deref anything we're about to
            // destroy. QuadMonitor.Despawn also calls Shutdown (idempotent).
            // Defensive: runs even if a downstream teardown throws and skips
            // Despawn entirely.
            NightVisionBaker.Shutdown();
            CctvTileCullingBypass.Shutdown();

            if (_subscribeCoroutine != null)
            {
                StopCoroutine(_subscribeCoroutine);
                _subscribeCoroutine = null;
            }
            if (_camerasReadyCoroutine != null)
            {
                StopCoroutine(_camerasReadyCoroutine);
                _camerasReadyCoroutine = null;
                QuadCameraAssignment.DiscardPreparedOrder();
            }
            // Stopping the follow-up mid-window would otherwise leave the token
            // closed with nothing left alive to reopen it.
            SecurityRegistryReadyForRound = true;
            if (Config != null)
            {
                Config.NightVisionParamsChanged -= OnNightVisionParamsChanged;
            }
            if (CameraSpawner != null)
            {
                CameraSpawner.CamerasReady -= OnCamerasReady;
                CameraSpawner.PassSuperseded -= SupersedeCameraPass;
                // Nothing drives a staged prop pass once this host is gone.
                CameraSpawner.CancelStagedPropPass("shutdown");
                CameraSpawner.Unsubscribe();
            }
            OpenBodyCamsCompat.Shutdown();
            FirstPersonViewCompat.Shutdown();
            // Latches this owner: Core skips its round-event subscribers and drops its registry
            // ticks (the named-message pump).
            Y4NGZCore.Lifecycle.ModuleTickRegistry.RunTeardown(SurveillancePluginInfo.PLUGIN_GUID);
            _harmony?.UnpatchSelf();
            RadarOverlay.Shutdown();
            CCTVWalkieTalkieBridge.Shutdown();
            CctvFeedSound.Shutdown();
            CCTVMarkerManager.Shutdown();
            Y4NGZPlayerAnimationBridge.Shutdown();
            CCTVVanillaMonitorButtons.Shutdown();
            SupportCameraSync.Shutdown();
            CCTVMonitorFeedSync.Shutdown();
            CctvDeviceCommands.Shutdown();
            CCTVOperatorStation.Shutdown();
            CCTVVanillaMonitorDisplay.Shutdown();
            CCTVFocusControlsOverlay.Shutdown();
            QuadCameraAssignment.Unassign();
            MonitorFocus.Shutdown();
            // The mainframe session's HUD hold is not MonitorFocus's; let it go with the plugin.
            MainframeInteractionSession.Shutdown();
            CctvCameraTrace.Shutdown();
            CctvFeedSwitchTrace.Shutdown();
            // Belt-and-braces: MonitorFocus.Shutdown already routes through
            // ForceExit -> RestoreLocalPlayerObstructors, which restores the
            // phone. This also clears the compat's once-per-reason log gate so a
            // plugin reload starts from a clean slate.
            LethalPhonesCompat.Shutdown();
            QuadMonitor.Despawn();
            ResetPersistentMonitorWarm();
        }
    }
}



