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
using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class CCTVOperatorStation
    {
        private const string RootName = "LethalCCTV_VanillaOperatorStation";
        private const float StationDistanceFromMonitor = 1.28f;
        private const float StationDropFromTopMonitor = 3.18f;
        private const float StationSlotOffsetFromDeadline = 1.45f;
        // NOT ".lethalbundle": LethalLevelLoader auto-loads every *.lethalbundle in the
        // plugins folder, and a second AssetBundle.LoadFromFile on an already-loaded
        // bundle returns null.
        private const string StationPropsBundleFile = "y4ngz-cctv-stationprops.stationbundle";
        private const string StationPropsBundleName = "y4ngz-cctv-stationprops";
        // The press clip voices the vanilla monitor bezel buttons.
        private const string AccessButtonPressClipAssetName = "Y4NGZ_CCTV_ButtonPress";


        // Access button default: desk-flat beside the joystick.
        private static readonly Vector3 AccessButtonLocalPosition = new Vector3(0.489f, 1.089f, 1.025f);
        private static readonly Vector3 AccessButtonLocalEuler = new Vector3(270f, 0.3f, 0f);
        private static readonly Vector3 AccessButtonLocalScale = new Vector3(0.487f, 0.487f, 0.487f);

        // CCTV sticky note default: the pose Lawson authored through the ship-scoped
        // placement editor and verified in game. The note is placed from an authored
        // anchor under this root; an operator-authored placement (target "note") still
        // wins.
        private static readonly Vector3 NoteLocalPosition = new Vector3(1.33f, 2.53f, 1.37f);
        private static readonly Vector3 NoteLocalEuler = new Vector3(351.47f, 263.85f, 0f);
        private static readonly Vector3 NoteLocalScale = Vector3.one * CCTVStickyNoteItem.VanillaNoteScale;
        private const float BrakeLeverCardinalTiltDeg = 7f;
        internal const float JoystickIdleAfterSeconds = 0.16f;
        // Focus/radar seat defaults.
        private static readonly Vector3 FocusLocalPosition = new Vector3(-0.55f, 1.92f, 0.547f);
        // Face the monitor wall with a level horizon and leave room for both hands.
        private static readonly Vector3 FocusLocalEuler = new Vector3(7f, 87f, 0f);
        private static readonly Vector3 RadarFocusLocalPosition = FocusLocalPosition;
        private static readonly Vector3 RadarFocusLocalEuler = new Vector3(358.49f, 133.75f, 342.72f);
        private static readonly Vector3 OperatorPoseLocalPosition = new Vector3(0.04f, 1.12f, 0.56f);
        private static readonly Vector3 OperatorPoseLocalEuler = new Vector3(0f, 87f, 0f);
        // Standing anchor of the player root (and its capsule): 0.07m forward of FocusLocalPosition along
        // +X (-0.48). CCTV_Station_Idle pulls CameraContainer back to FocusLocalPosition (-0.55, ~1.96, 0.547)
        // for the monitor framing and draws the body 0.22m ahead of this anchor, at the console: left hand
        // on the joystick knob, right hand on the console. The pose is solved in
        // asset-pipeline/CctvOperatorPosePreview.cs; docs/CCTV_OPERATOR_ANIMATION.md has the layout.
        private static readonly Vector3 PlayerRootLocalPosition = new Vector3(
            -0.48f,
            0f,
            FocusLocalPosition.z);
        private static readonly Vector3 PlayerRootLocalEuler = OperatorPoseLocalEuler;

        private static GameObject _root;
        private static Transform _focusViewAnchor;
        private static Transform _radarViewAnchor;
        private static Transform _playerRootAnchor;
        private static Transform _operatorPoseAnchor;
        private static Transform _noteAnchor;
        private static float _nextProbeAt;
        private static AssetBundle _stationPropsBundle;
        private static bool _stationPropsBundleLoadAttempted;
        private static bool _warnedStationPropsBundleMissing;
        private static bool _stationEventsSubscribed;
        private static Transform _joystickTiltPivot;
        private static Transform _rightHandTarget;
        private static Quaternion _joystickTiltBaseLocalRotation = Quaternion.identity;
        private static Vector3 _joystickTiltNeutralLocalAxis = Vector3.up;
        private static readonly CCTVJoystickPhaseDriver _joystickPhase = new CCTVJoystickPhaseDriver();
        private static float _lastJoystickMoveAt;
        private static bool _joystickCameraControlActive;
        private static float _nextBrakeLeverControlResolveAt;
        // Backoff for the brake-lever resolve, which would otherwise re-run a
        // scene-wide FindObjectOfType<StartMatchLever> at 1 Hz forever.
        private static readonly float[] BrakeLeverResolveBackoffSeconds = { 1.0f, 5.0f, 15.0f };
        private static int _brakeLeverResolveFailures;
        // Re-aiming every 0.5s over static ship geometry would cost 8-18 ms per
        // pass for a result that only changes on station spawn, teardown and focus
        // takeover. Those three all force an immediate re-aim (Ensure's spawn
        // path, Shutdown resetting _nextFocusAnchorAimAt to 0, and the
        // force: true calls from MonitorFocus), so the timer is only a
        // slow safety net for anything that moves an anchor without an event.
        private const float FocusAnchorAimIntervalSeconds = 5.0f;
        private static float _nextFocusAnchorAimAt;
        private static bool _warnedBrakeLeverControlMissing;
        private static bool _loggedBrakeLeverControlRig;
        private static string _rightHandGripSource = "unresolved";
        private static AudioClip _accessButtonPressClip;
        private static bool _accessButtonPressClipLoadAttempted;

        // Cache for the MonitorWall probe. GameObject.Find walks the whole scene
        // by path, so the wall is resolved from StartOfRound.elevatorTransform
        // when available (no scene walk at all) and only cached-through afterwards.
        private static Transform _monitorWallCache;

        private static Transform ResolveMonitorWall()
        {
            if (_monitorWallCache != null)
                return _monitorWallCache;

            Transform ship = StartOfRound.Instance != null ? StartOfRound.Instance.elevatorTransform : null;
            Transform wall = ship != null ? ship.Find(MonitorWallLookup.WallShipPath) : null;
            if (wall == null)
                wall = MonitorWallLookup.FindWallRoot()?.transform;

            _monitorWallCache = wall;
            return wall;
        }

        // Until the staged build publishes, the station reads as absent: IsReady is
        // false and every station-built anchor and hand target is null, so focus, the
        // note spawn and the operator range checks never see it.
        internal static bool IsReady => _root != null && _buildStage == StationBuildStage.None;
        /// <summary>A staged build is under way: the root exists, the anchors are not
        /// published yet. Not the same as a missing station.</summary>
        internal static bool IsBuilding => _root != null && _buildStage != StationBuildStage.None;
        internal static Transform FocusViewAnchor => IsReady ? _focusViewAnchor : null;
        internal static Transform RadarViewAnchor => IsReady ? _radarViewAnchor : null;
        internal static Transform PlayerRootAnchor => !IsReady ? null : _playerRootAnchor != null ? _playerRootAnchor : _operatorPoseAnchor;
        internal static Transform OperatorPoseAnchor => IsReady ? _operatorPoseAnchor : null;
        /// <summary>
        /// Spawn pose for the CCTV controls sticky note. Null until the
        /// station is published; CCTVStickyNoteItem re-asks every frame.
        /// </summary>
        internal static Transform NoteAnchor => IsReady ? _noteAnchor : null;

        // The build is one ship-setup stage per frame: the claim that creates the root
        // at its pose, then Anchors (anchors, radar aim, focus aim), ControlRig (lever
        // rig, access button) and Publish, each on its own ShipStageGate claim. The
        // cursor names the next stage; None once published or with no build open.
        // Shutdown (un-purchase, stale root, teardown) drops the partial root and
        // resets it, so the next probe starts over from the pose.
        private enum StationBuildStage
        {
            None,
            Anchors,
            ControlRig,
            Publish,
        }

        private static StationBuildStage _buildStage;
        private static double _buildPoseMs;
        private static double _buildAnchorsMs;
        private static double _buildRigMs;
        private static int _buildStartedFrame;
        private static string _buildPoseSource;

        // World-space point the player must actually aim at to use the station.
        // Keep the interaction anchored to the monitor, not the desk controls.
        internal static void Ensure()
        {
            EnsureStationEventSubscriptions();

            if (_root != null)
            {
                if (_root.scene.IsValid() && _root.activeInHierarchy)
                {
                    if (!CCTVTerminalUnlockable.IsPurchased())
                    {
                        Shutdown();
                        return;
                    }
                    if (_buildStage != StationBuildStage.None)
                    {
                        ContinueStationBuild();
                        return;
                    }
                    // Self-heals per frame: covers mid-day purchase and a destroyed clone.
                    long warmupStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    RunPendingWarmupStep();
                    RecordEnsureStep("CCTVOperatorStation.Ensure.ExistingRoot.Warmup", warmupStartedAt);
                    long buttonStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    CCTVAccessButton.Ensure(_root.transform);
                    RecordEnsureStep("CCTVOperatorStation.Ensure.ExistingRoot.AccessButton", buttonStartedAt);
                    return;
                }

                Shutdown();
            }

            if (!CCTVTerminalUnlockable.IsPurchased())
                return;

            if (Time.unscaledTime < _nextProbeAt)
                return;

            // Another stage owning this frame defers the pose stage to the next frame
            // without arming the 1 s probe throttle.
            if (!ShipStageGate.TryBegin(out long stageGateStartedAt))
                return;

            _nextProbeAt = Time.unscaledTime + 1.0f;

            long stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            bool poseResolved = TryResolveStationPose(out Transform ship, out Vector3 worldPosition, out Quaternion worldRotation, out string poseSource) &&
                ResolveMonitorWall() != null;
            RecordEnsureStep("CCTVOperatorStation.Ensure.PoseAndWall", stepStartedAt);
            if (!poseResolved)
            {
                // Nothing was built: hand the frame back to the next stage.
                ShipStageGate.End(ShipStageGate.StationBuildPose, stageGateStartedAt, didWork: false);
                return;
            }

            _root = new GameObject(RootName);
            _root.transform.SetParent(ship, worldPositionStays: true);
            _root.transform.SetPositionAndRotation(worldPosition, worldRotation);
            _root.transform.localScale = Vector3.one;

            // Re-assert after the stale-root Shutdown above dropped them, so the
            // freshly spawned station is subscribed within this same pass.
            EnsureStationEventSubscriptions();

            _buildStage = StationBuildStage.Anchors;
            _buildPoseMs = TicksToMs(System.Diagnostics.Stopwatch.GetTimestamp() - stepStartedAt);
            _buildAnchorsMs = 0d;
            _buildRigMs = 0d;
            _buildStartedFrame = Time.frameCount;
            _buildPoseSource = poseSource;
            ShipStageGate.End(ShipStageGate.StationBuildPose, stageGateStartedAt, didWork: true);
        }

        // One stage per ShipStageGate claim.
        private static void ContinueStationBuild()
        {
            if (_buildStage == StationBuildStage.None || _root == null)
                return;
            if (!ShipStageGate.TryBegin(out long stageGateStartedAt))
                return;

            StationBuildStage stage = _buildStage;
            RunStationBuildStage(stage);
            ShipStageGate.End(stage == StationBuildStage.Anchors ? ShipStageGate.StationBuildAnchors
                : stage == StationBuildStage.ControlRig ? ShipStageGate.StationBuildControlRig
                : ShipStageGate.StationBuildPublish, stageGateStartedAt, didWork: true);
        }

        private static void RunStationBuildStage(StationBuildStage stage)
        {
            long stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            switch (stage)
            {
                case StationBuildStage.Anchors:
                {
                    long childStartedAt = stepStartedAt;
                    CreateAnchors(_root.transform);
                    RecordEnsureStep("CCTVOperatorStation.Ensure.CreateAnchors", childStartedAt);
                    childStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    AimRadarAnchorFromFocusDefault();
                    RecordEnsureStep("CCTVOperatorStation.Ensure.SavedPlacements", childStartedAt);
                    childStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    EnsureFocusAnchorAimed();
                    RecordEnsureStep("CCTVOperatorStation.Ensure.FocusAim", childStartedAt);
                    _buildAnchorsMs = TicksToMs(System.Diagnostics.Stopwatch.GetTimestamp() - stepStartedAt);
                    _buildStage = StationBuildStage.ControlRig;
                    return;
                }
                case StationBuildStage.ControlRig:
                {
                    ConfigureBrakeLeverControlRig();
                    RecordEnsureStep("CCTVOperatorStation.Ensure.LeverRig", stepStartedAt);
                    long childStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    CCTVAccessButton.Ensure(_root.transform);
                    RecordEnsureStep("CCTVOperatorStation.Ensure.AccessButton", childStartedAt);
                    _buildRigMs = TicksToMs(System.Diagnostics.Stopwatch.GetTimestamp() - stepStartedAt);
                    _buildStage = StationBuildStage.Publish;
                    return;
                }
                default:
                    PublishStation();
                    return;
            }
        }

        private static void PublishStation()
        {
            _buildStage = StationBuildStage.None;

            // The HUD-dim scene scan warm-up runs on the next self-heal tick
            // instead of here so the spawn pass stays short.
            _pendingWarmupStep = 1;

            // Warning only when the three timed steps together exceed 20 ms; else Debug.
            SurveillanceBootstrap.LogAt(
                SurveillanceBootstrap.Log,
                CctvDiagnosticLogPolicy.SpawnReceipt(_buildPoseMs + _buildAnchorsMs + _buildRigMs),
                $"[LethalCCTV.Timing] station spawn pass split: pose={_buildPoseMs:F1}ms anchors={_buildAnchorsMs:F1}ms " +
                $"controlRig={_buildRigMs:F1}ms over {Time.frameCount - _buildStartedFrame + 1} frame(s) (#1498); " +
                "warmups deferred to the next frames (#280).");
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] Vanilla CCTV standing operator station spawned from {_buildPoseSource}. " +
                $"rootWorld={FormatVector(_root.transform.position)} rootLocal={FormatVector(_root.transform.localPosition)} " +
                $"rootEuler={FormatVector(_root.transform.eulerAngles)} control={GetPath(_joystickTiltPivot)} interactTarget=vanilla-red-monitor-button.");
            _buildPoseSource = null;
        }

        private static int _pendingWarmupStep;

        private static void RunPendingWarmupStep()
        {
            if (_pendingWarmupStep == 0)
                return;

            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            MonitorFocus.PrewarmFocusHudScan();
            _pendingWarmupStep = 0;
            RecordEnsureStep("CCTVOperatorStation.Ensure.Warmup.FocusHudScan", startedAt);

            // Warm-up timing is profiling detail on a one-shot path, not a fault. It stays at
            // Warning only while the diagnostics toggle asks for it.
            string warmup =
                "[LethalCCTV.Timing] station warmup (focus HUD scan) took " +
                $"{TicksToMs(System.Diagnostics.Stopwatch.GetTimestamp() - startedAt):F1}ms (#280).";
            if (SurveillanceBootstrap.Config?.PerformanceTimingLogging?.Value == true)
                SurveillanceBootstrap.Log?.LogWarning(warmup);
            else
                SurveillanceBootstrap.Log?.LogDebug(warmup);
        }

        private static void RecordEnsureStep(string name, long startedAt)
        {
            SurveillanceBootstrap.RecordLateUpdateNestedStep(
                name, System.Diagnostics.Stopwatch.GetTimestamp() - startedAt);
        }

        private static double TicksToMs(long ticks)
        {
            return ticks * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
        }

        internal static void Shutdown()
        {
            ReleaseJoystickSession();
            ClearStationEventSubscriptions();
            CCTVAccessButton.Shutdown();

            if (_root != null)
                UnityEngine.Object.Destroy(_root);

            _root = null;
            _pendingWarmupStep = 0;
            // A partial build's root went with _root above; the next probe starts at the pose.
            _buildStage = StationBuildStage.None;
            _buildPoseSource = null;
            _focusViewAnchor = null;
            _radarViewAnchor = null;
            _playerRootAnchor = null;
            _operatorPoseAnchor = null;
            _noteAnchor = null;
            _focusAnchorAimApplied = false;
            _radarAimRejectionLogged = false;
            _radarScreenRenderer = null;
            _radarScreenCenterLocal = Vector3.zero;
            _radarScreenCenterResolved = false;
            _nextRadarScreenCenterResolveAt = 0f;
            _joystickTiltPivot = null;
            _rightHandTarget = null;
            _joystickTiltBaseLocalRotation = Quaternion.identity;
            _joystickPhase.Reset();
            _lastJoystickMoveAt = 0f;
            _joystickCameraControlActive = false;
            _nextBrakeLeverControlResolveAt = 0f;
            _nextFocusAnchorAimAt = 0f;
            _monitorWallCache = null;
            _brakeLeverResolveFailures = 0;
            _warnedBrakeLeverControlMissing = false;
            _loggedBrakeLeverControlRig = false;
        }

        private static void EnsureStationEventSubscriptions()
        {
            if (_stationEventsSubscribed)
                return;

            CCTVStationEvents.ChairEntered += OnStationChairEntered;
            CCTVStationEvents.ChairExited += OnStationChairExited;
            CCTVStationEvents.CameraControlChanged += OnStationCameraControlChanged;
            CCTVStationEvents.JoystickMoved += OnStationJoystickMoved;
            _stationEventsSubscribed = true;
        }

        // Mirror of EnsureStationEventSubscriptions. Without it the four handlers
        // would stay on CCTVStationEvents after every Shutdown (ship phase change,
        // un-purchase, plugin teardown) and accumulate across sessions.
        private static void ClearStationEventSubscriptions()
        {
            if (!_stationEventsSubscribed)
                return;

            CCTVStationEvents.ChairEntered -= OnStationChairEntered;
            CCTVStationEvents.ChairExited -= OnStationChairExited;
            CCTVStationEvents.CameraControlChanged -= OnStationCameraControlChanged;
            CCTVStationEvents.JoystickMoved -= OnStationJoystickMoved;
            _stationEventsSubscribed = false;
        }

        private static void OnStationChairEntered(PlayerControllerB _)
        {
            long chairT0 = CctvChairEventTimer.Start();
            long chairT = chairT0;
            BeginJoystickSession(_);
            CctvChairEventTimer.Stop("Core.OnStationChairEntered.joystick-begin", chairT);
            chairT = CctvChairEventTimer.Start();
            _joystickCameraControlActive = false;
            ResetJoystickMotionTarget(immediate: true);
            UpdateJoystickMotion(force: true);
            CctvChairEventTimer.Stop("Core.OnStationChairEntered.neutral-pose", chairT);
            CctvChairEventTimer.Stop("Core.OnStationChairEntered", chairT0);
        }

        private static void OnStationChairExited(PlayerControllerB _)
        {
            // The animation session retains the lever through its exit hold.
            // Entry failures without a session still release on chair exit.
            if (!Y4NGZPlayerAnimationBridge.IsLocalSessionActive(_)) ReleaseJoystickSession(_);
            _joystickCameraControlActive = false;
            ResetJoystickMotionTarget();
        }

        private static void OnStationCameraControlChanged(bool active)
        {
            _joystickCameraControlActive = active;
            if (!active)
                ResetJoystickMotionTarget();
        }

        private static void OnStationJoystickMoved(Vector2 appliedDeltaDeg)
        {
            _lastJoystickMoveAt = Time.unscaledTime;
            _joystickPhase.SetRequested(appliedDeltaDeg);
        }

        private static AssetBundle TryGetStationPropsBundle()
        {
            if (_stationPropsBundle != null)
                return _stationPropsBundle;
            if (_stationPropsBundleLoadAttempted)
                return null;

            _stationPropsBundleLoadAttempted = true;

            // Reuse an instance another loader already holds (LethalLevelLoader grabs
            // *.lethalbundle files). LoadFromFile on an already-loaded bundle returns null.
            _stationPropsBundle = FindAlreadyLoadedStationPropsBundle();
            if (_stationPropsBundle != null)
            {
                SurveillanceBootstrap.Log?.LogInfo("[LethalCCTV] CCTV station props bundle reused from an already-loaded AssetBundle instance (likely LethalLevelLoader).");
                return _stationPropsBundle;
            }

            string pluginDirectory = GetPluginDirectory();
            string[] bundleCandidates =
            {
                Path.Combine(pluginDirectory ?? string.Empty, StationPropsBundleFile),
                Path.Combine(pluginDirectory ?? string.Empty, "Assets", StationPropsBundleFile),
            };

            for (int i = 0; i < bundleCandidates.Length; i++)
            {
                string path = bundleCandidates[i];
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    continue;

                try
                {
                    _stationPropsBundle = AssetBundle.LoadFromFile(path);
                    if (_stationPropsBundle != null)
                    {
                        SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] CCTV station props bundle loaded from '{path}'.");
                        return _stationPropsBundle;
                    }

                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] AssetBundle.LoadFromFile returned null for station props bundle '{path}' (duplicate load by another mod?).");
                }
                catch (Exception ex)
                {
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Station props bundle load failed for '{path}': {ex.Message}");
                }
            }

            if (!_warnedStationPropsBundleMissing)
            {
                _warnedStationPropsBundleMissing = true;
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] Station props bundle '{StationPropsBundleFile}' could not be loaded from '{pluginDirectory}'; " +
                    "the provided rolling chair / joystick prefabs are unavailable and generated fallback props will be used.");
            }

            return null;
        }

        private static AssetBundle FindAlreadyLoadedStationPropsBundle()
        {
            foreach (AssetBundle bundle in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (bundle != null &&
                    string.Equals(bundle.name, StationPropsBundleName, StringComparison.OrdinalIgnoreCase))
                {
                    return bundle;
                }
            }

            return null;
        }

        private static AudioClip LoadAudioClipAsset(AssetBundle bundle, string assetName)
        {
            if (bundle == null || string.IsNullOrWhiteSpace(assetName))
                return null;

            AudioClip clip = bundle.LoadAsset<AudioClip>(assetName);
            if (clip != null)
                return clip;

            clip = bundle.LoadAsset<AudioClip>(assetName + ".mp3");
            if (clip != null)
                return clip;

            string[] assetNames = bundle.GetAllAssetNames();
            if (assetNames == null)
                return null;

            for (int i = 0; i < assetNames.Length; i++)
            {
                string candidate = assetNames[i];
                string fileName = Path.GetFileNameWithoutExtension(candidate);
                if (!string.Equals(fileName, assetName, StringComparison.OrdinalIgnoreCase))
                    continue;

                clip = bundle.LoadAsset<AudioClip>(candidate);
                if (clip != null)
                    return clip;
            }

            return null;
        }

        /// <summary>
        /// Button press clip from the station props bundle, shared by the taken-over
        /// vanilla monitor bezel buttons (CCTVVanillaMonitorButtons).
        /// </summary>
        internal static bool NeedsButtonPressClip => !_accessButtonPressClipLoadAttempted;

        internal static AudioClip GetButtonPressClip()
        {
            if (_accessButtonPressClipLoadAttempted)
                return _accessButtonPressClip;

            _accessButtonPressClipLoadAttempted = true;
            AssetBundle bundle = TryGetStationPropsBundle();
            if (bundle == null)
                return null;

            _accessButtonPressClip =
                LoadAudioClipAsset(bundle, AccessButtonPressClipAssetName) ??
                LoadAudioClipAsset(bundle, "press");

            if (_accessButtonPressClip != null)
                SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] CCTV button press audio loaded from '{StationPropsBundleFile}' asset='{_accessButtonPressClip.name}'.");
            else
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Station props bundle did not contain button press audio; monitor buttons will interact silently.");

            return _accessButtonPressClip;
        }
    }
}
