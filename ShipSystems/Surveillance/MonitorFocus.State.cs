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
    /// <summary>
    /// Operator-station focus state + LcInputActions exit handling. Entered from
    /// the vanilla monitor station's access button; drives the seated camera pose,
    /// the CCTV feed on the vanilla monitors, and the docked interactive overlays.
    /// </summary>
    internal static partial class MonitorFocus
    {
        private const float OVERLAY_CONTEXT_DURATION = 8f;
        private const float ZOOM_MIN_FOV = 22f;
        private const float RADAR_INSET_REFRESH_INTERVAL = 0.20f;
        // Terminal-like seat transition: long enough to read as a deliberate camera
        // move, short enough not to feel sluggish.
        private const float STATION_FOCUS_EXIT_SECONDS = 0.60f;
        private const float STATION_POSE_SETTLE_RATE = 20f;
        private const float STATION_POSE_SETTLE_TIMEOUT_SECONDS = 1.5f;
        private const float STATION_POSE_SETTLE_POSITION_TOLERANCE_M = 0.01f;
        private const float STATION_POSE_SETTLE_YAW_TOLERANCE_DEG = 0.5f;
        private const float STATION_POSE_SETTLE_CAMERA_TOLERANCE_DEG = 0.5f;
        private const float API_ROOT_WORLD_TELEMETRY_INTERVAL_SECONDS = 1f;
        // One eased camera move, synchronized with the procedural entry contact.
        private const float STATION_FOCUS_ENTER_BUTTON_PRESS_DELAY = 0f;
        private const float STATION_FOCUS_ENTER_TOTAL_SECONDS = CctvIntroTiming.Duration;
        // Fallback only: OperatorAnimSession fires the flip at actual finger contact
        // (ApplyEntryButtonContact, TickInteractionsApiSession via
        // CompleteStationFeedFlipAtPressContact). This timer catches configs where
        // neither runs.
        private const float STATION_FOCUS_ENTER_FEED_FLIP_DELAY = CctvIntroTiming.PressContact;
        private const float STATION_FOCUS_EXIT_HAND_RELEASE_DELAY = 0.15f;
        // Keep a short input margin after the shared enter/camera path.
        private const float STATION_CAMERA_CONTROL_ENABLE_DELAY = CctvIntroTiming.Duration + 0.10f;
        private const int INTRO_CAMERA_FOCUS_RENDER_TELEMETRY_BUDGET = 16;
        // The vanilla operator station uses a locked monitor focus. Holding SPACE
        // eases the seated camera toward the right radar screen with a small
        // head-tilt roll, then returns to the CCTV monitor when released.
        private const float STATION_RADAR_LOOK_YAW_DEG = 28f;
        private const float STATION_RADAR_LOOK_PITCH_DEG = -1.5f;
        private const float STATION_RADAR_LOOK_ROLL_DEG = -3.5f;
        // Fixed glance duration with smoothstep easing. An exponential blend moves
        // fastest on its first frame, which read as a jerk on both press and release.
        private const float STATION_RADAR_GLANCE_SECONDS = 0.46f;
        private const float FOCUS_PLAYER_HUD_REFRESH_INTERVAL = 8.0f;
        private const float STATION_CAMERA_RENDER_BOOST_SECONDS = 0.20f;
        private const float STATION_FOCUS_GAMEPLAY_FAR_CLIP_M = 55f;
        private const float AUDIO_PROXY_VOICE_REFRESH_INTERVAL = 0.35f;
        private const float FOCUS_MACHINE_LOOP_VOLUME = 0.22f;
        private const string FOCUS_AUDIO_DIR = "Audio";
        private const string FOCUS_MACHINE_LOOP_FILE = "old_machine_mx_2_loop.ogg";
        private const string FOCUS_PAGE_FILE = "ui_submit_mx_7.ogg";
        private const string FOCUS_PING_FILE = "retro_computer_beep_mx_1.ogg";
        private const string FOCUS_INTERACT_FILE = "retro_computer_beep_mx_2.ogg";
        private const string FOCUS_BOOT_FILE = "analog_computer_boot.ogg";
        private static readonly Color OVERLAY_ACTIVE_GREEN = new Color(0.20f, 1f, 0.40f, 1f);
        private static readonly Color OVERLAY_SCAN_RED = new Color(1f, 0.25f, 0.22f, 1f);
        private static readonly string[] FocusHudNameTokens =
        {
            "health",
            "sprint",
            "stamina",
            "weight",
            "battery",
            "hotbar",
            "inventory",
            "itemslot",
            "item slot",
            "slot",
            "tooltip",
            "controltip",
            "control tip",
            "cursor",
            "scan",
        };

        private static LethalCCTVInputActions _inputActions;
        private static PlayerControllerB _audioListenerPlayer;
        private static GameObject _cameraAudioProxyRoot;
        private static AudioListener _cameraAudioProxyListener;
        private static AudioClip _scanSfx;
        private static AudioClip _pingSfx;
        private static AudioClip _rotateSfx;
        private static AudioClip _pageSfx;
        private static AudioClip _interactSfx;
        private static AudioClip _bootSfx;
        private static AudioClip _machineLoopSfx;
        private static GameObject _focusMachineLoopRoot;
        private static AudioSource _focusMachineLoopSource;
        private static bool _providedFocusAudioLoadStarted;
        private static float _nextRotateSfxTime;
        private static float _nextRadarInsetRefreshTime;
        private static readonly Dictionary<CCTVCamera, float> _zoomByCamera = new Dictionary<CCTVCamera, float>();
        private static readonly List<FocusHudDimTarget> _focusHudDimTargets = new List<FocusHudDimTarget>(64);
        private static readonly HashSet<int> _focusHudDimTargetIds = new HashSet<int>();
        private static readonly CctvFocusHudHold _focusHudHold = new CctvFocusHudHold();
        private static bool _stationCameraControlActive;
        private static bool _stationCameraControlEnablePending;
        private static float _stationCameraControlEnableAt;
        private static ContextTarget _contextTarget;
        private static float _nextFocusHudDimRefreshAt;
        private static bool _focusHudDimActive;
        private static bool _focusHudSceneScanCompleted;
        private static float _stationCameraRenderBoostUntil;
        private static CCTVCamera _audioProxyCamera;
        private static GameObject _audioProxyTarget;
        private static bool _audioProxyFlip;
        private static float _nextAudioProxyVoiceRefreshAt;

        internal static bool IsFocused { get; private set; }
        internal static bool IsEntryPoseSettleActive => _stationPoseSettleActive;
        internal static bool IsEnterCameraPathComplete =>
            IsFocused &&
            !_focusViewExitPending &&
            (!_physicalFocusViewActive || !_focusViewAnimating);
        // True from the exit glide start until cleanup finishes; ExitFocus is a no-op then.
        internal static bool IsFocusExitInProgress => _isExitingFocus || _focusViewExitPending;
        // True while the focus view drives the gameplay camera; EndPhysicalFocusView
        // writes the handback cameraUp, enforces the exit camera invariant and clears it.
        internal static bool IsPhysicalFocusViewActive => _physicalFocusViewActive;
        /// <summary>
        /// Hitch-clamped elapsed seconds of the enter camera path, or -1 when
        /// the enter path is not animating. The authored hand table and the
        /// press feed-flip must ride THIS clock, not wall time: session-begin
        /// stalls pause the camera path, and a wall clock would
        /// fire the press while the camera is still approaching.
        /// </summary>
        internal const float OperatorEnterDurationSeconds = STATION_FOCUS_ENTER_TOTAL_SECONDS;
        internal static float EnterPresentationClockSeconds =>
            _focusViewAnimating && !_focusViewExitPending && _focusViewEnterPath != null
                ? _focusViewAnimationElapsedSeconds
                : -1f;
        internal const float OperatorExitGlideSeconds = STATION_FOCUS_EXIT_SECONDS;
        /// <summary>
        /// Raw progress (0..1) of the exit camera glide: 0 through the hand-release
        /// delay, then the same hitch-clamped elapsed/duration ApplyPhysicalFocusViewCore uses.
        /// -1 when the exit glide is not animating.
        /// </summary>
        internal static float ExitGlideRawProgress =>
            _focusViewAnimating && _focusViewExitPending ? FocusViewAnimationRawProgress : -1f;
        /// <summary>
        /// Eased progress (0..1) of the enter camera path, with the exact easing the
        /// path position uses (EvaluateStationEnterCameraPath: CctvIntroTiming.Ease(rawT)).
        /// -1 when the enter path is not animating.
        /// </summary>
        internal static float EnterPathEasedProgress =>
            _focusViewAnimating && !_focusViewExitPending && _focusViewEnterPath != null
                ? CctvIntroTiming.Ease(FocusViewAnimationRawProgress)
                : -1f;
        /// <summary>
        /// Eased progress (0..1) of the exit camera glide, with the exact easing the
        /// glide position uses (SmoothFocusTransition(rawT)). -1 when not exiting.
        /// </summary>
        internal static float ExitGlideEasedProgress
        {
            get
            {
                float rawT = ExitGlideRawProgress;
                return rawT < 0f ? -1f : SmoothFocusTransition(rawT);
            }
        }
        // Mirrors ApplyPhysicalFocusViewCore: the camera holds its start pose (and the
        // clock does not advance) until the delay ends, then rawT = elapsed / duration.
        private static float FocusViewAnimationRawProgress =>
            CctvOperatorArmsOwnership.GlideRawProgress(
                Time.unscaledTime,
                _focusViewAnimationDelayUntil,
                _focusViewAnimationElapsedSeconds,
                _focusViewAnimationDuration);

        /// <summary>
        /// The local operator's arms phase. The handback window (glide complete,
        /// cleanup running, or focus over while the session still runs) is HandedBack.
        /// </summary>
        internal static CctvOperatorArmsPhase ResolveLocalArmsPhase() =>
            CctvOperatorArmsOwnership.ResolvePhase(
                _stationPoseSettleActive,
                IsFocused,
                _isExitingFocus,
                _focusViewAnimating,
                _focusViewExitPending,
                _focusViewEnterPath != null,
                Y4NGZPlayerAnimationBridge.IsLocalOperatorSessionActive,
                Y4NGZPlayerAnimationBridge.IsLocalOperatorSessionWindingDown);

        /// <summary>
        /// The vanilla shoulder midpoint and shoulder line (left minus right,
        /// normalised) in the gameplay camera's local frame, captured at the standing eye
        /// when the entry settle begins. False when no valid capture exists.
        /// </summary>
        internal static bool TryGetEntryStandingShoulderRelation(out Vector3 pointInCamera, out Vector3 lineInCamera)
        {
            pointInCamera = _entryStandingShoulderPointInCamera;
            lineInCamera = _entryStandingShoulderLineInCamera;
            return _entryStandingShoulderRelationValid;
        }

        internal static bool IsStationCameraFeedInteractionActive =>
            IsFocused &&
            Time.unscaledTime < _stationCameraRenderBoostUntil;
        internal static bool IsStationRadarLookActive =>
            IsFocused &&
            (_radarLookEventState ||
             _stationRadarLookBlend > 0.001f ||
             IsStationRadarLookHeld());

        internal static bool TryGetApiOperatorFloorRootDelta(out float worldDeltaY)
        {
            worldDeltaY = _stationPlayerPoseFloorDeltaWorldY;
            return _stationPlayerPoseLockActive && _stationPlayerPoseUsesApiFloorRoot;
        }

        private static void BoostStationCameraRenderCadence(float seconds = STATION_CAMERA_RENDER_BOOST_SECONDS)
        {
            if (!IsFocused)
                return;

            float until = Time.unscaledTime + Mathf.Max(0f, seconds);
            if (until > _stationCameraRenderBoostUntil)
                _stationCameraRenderBoostUntil = until;
        }
        private static bool _isExitingFocus;

        // One-shot enter/exit diagnostics. EnterPerf logs the
        // per-phase cost of the EnterFocus frame; ExitSeam samples the camera and
        // body pose through the exit wind-down so the lerp-target vs restored-pose
        // seam is visible in LogOutput.log.
        private static bool _enterPerfLogPending;
        private static int _enterPerfFrame;
        private static float _exitSeamStartedAt;
        private static float _exitSeamLogUntil;
        private static float _exitSeamNextLogAt;
        private static Quaternion _exitSeamReferenceRotation = Quaternion.identity;
        // True only between an exit that began with Performance Timing Logging on (which
        // captured the reference rotation/start time) and the sampling deadline or a switch-off.
        private static bool _exitSeamDiagnosticArmed;
        private static bool _settleViewFramingLogPending;
        private static bool _arrivalViewFramingLogPending;
        private static bool _exitHandbackAnimationCompletePoseCaptured;
        private static Vector3 _exitHandbackAnimationCompletePosition;
        private static Quaternion _exitHandbackAnimationCompleteRotation = Quaternion.identity;
        private static bool _exitPostureLogPending;
        private static PlayerControllerB _exitPosturePlayer;
        private static float _exitPostureRestoredAt;
        private static float _exitPostureLogAt;
        private static int _exitPostureSampleIndex;
        private static PlayerControllerB _exitCameraInvariantPlayer;
        private static int _exitCameraInvariantScheduledFrame = -1;
        internal static bool IsStationCameraControlActive => _stationCameraControlActive;

        // Same-frame race survival for ESC interception. LcInputActions
        // ESC handler and vanilla PlayerControllerB.OpenMenu_performed both fire on the same
        // physical key press in undefined order; if our handler clears IsFocused first, the
        // Harmony prefix on OpenQuickMenu would read IsFocused=false and let the pause menu
        // open. This flag latches "focus was active when ESC was pressed" and survives the
        // entire frame so the prefix can suppress regardless of handler ordering.
        internal static bool WasActiveThisFrame { get; private set; }
        private static int _wasActiveSetFrame = -1;

        private sealed class ContextTarget
        {
            public Component Component;
            public string DisplayName;
            public Vector3 Position;
            public float Radius;
            public bool Commandable;
            public float ExpiresAt;
        }

        private sealed class FocusHudDimTarget
        {
            public CanvasGroup Group;
            // The vanilla element whose group this is, else null; one makes the hold instant.
            public HUDElement Element;
            public int InstanceId;
            public bool AddedByUs;
        }

        // The single-feed station always renders through pane slot 0. ActiveSlot remains
        // as the animation/network compatibility value while _activeFeedKind and the
        // player slot identify the selected entry in the unified feed roster.
        internal static int ActiveSlot { get; private set; }
        private static SurveillanceFeedKind _activeFeedKind = SurveillanceFeedKind.Facility;
        private static int _activeBodycamPlayerSlot = -1;

        internal static bool IsBodycamFeedActive =>
            _activeFeedKind == SurveillanceFeedKind.Bodycam;
        internal static bool IsFacilityFeedActive =>
            _activeFeedKind == SurveillanceFeedKind.Facility;
        internal static int ActiveBodycamFeedIndex => IsBodycamFeedActive
            ? OpenBodyCamsCompat.IndexOfPlayerSlot(_activeBodycamPlayerSlot)
            : -1;

        // Look-suppression stash/restore. _priorDisableLook captures the
        // PRE-focus value so ExitFocus restores faithfully (not unconditional
        // false: vanilla may own a true via inSpecialAnimation, so clobbering
        // it is wrong). _focusedPlayer holds
        // the player reference the stash was taken from; it is nulled after
        // restore so a second ExitFocus call cannot write a stale reference.
        private static bool _priorDisableLook;
        private static bool _priorDisableMove;
        private static bool _priorDisableInteract;
        private static PlayerControllerB _focusedPlayer;
        private static Camera _physicalFocusCamera;
        private static Transform _physicalFocusCameraTransform;
        private static Vector3 _priorFocusCameraLocalPosition;
        private static Quaternion _priorFocusCameraLocalRotation;
        private static float _priorFocusCameraFov;
        private static bool _focusRenderBudgetActive;
        private static Camera _focusRenderBudgetCamera;
        private static float _focusRenderBudgetSavedFarClip;
        // World pose captured before focus camera control begins. Station focus
        // pins the player root separately so the real first-person arms inherit
        // one deterministic operator pose instead of the entry position.
        private static Vector3 _priorFocusCameraWorldPosition;
        private static Quaternion _priorFocusCameraWorldRotation;
        private static Vector3 _focusViewAnimationStartPosition;
        private static Quaternion _focusViewAnimationStartRotation;
        private static float _focusViewAnimationStartFov;
        private static Vector3 _focusViewAnimationTargetPosition;
        private static Quaternion _focusViewAnimationTargetRotation;
        private static float _focusViewAnimationTargetFov;
        private static float _focusViewAnimationStartedAt;
        private static float _focusViewAnimationDelayUntil;
        private static float _focusViewAnimationDuration;
        // Hitch-proof choreography clock: session-begin work can stall the first
        // path frames 100-290ms, and a wall clock would skip the whole walk-in glide.
        // The path
        // advances by at most one nominal step per rendered frame, so heavy
        // frames pause the animation instead of skipping it.
        private const float FOCUS_ANIMATION_MAX_FRAME_STEP_SECONDS = 0.05f;
        private static float _focusViewAnimationElapsedSeconds;
        private static int _focusViewAnimationLastAdvanceFrame = -1;
        private static bool _focusViewAnimating;
        private static bool _focusViewExitPending;
        private static int _introCameraRenderedFramesLogged;
        private static int _introCameraLastRenderedFrame = -1;
        // Enter camera path: two knots (start pose -> focus pose) the
        // enter camera walks through.
        // The segment eases between the knots; equal poses hold the view.
        private struct FocusPathKnot
        {
            internal float T;
            internal Vector3 Position;
            internal Quaternion Rotation;
        }
        private static FocusPathKnot[] _focusViewEnterPath;
        private static bool _physicalFocusViewActive;
        private static bool _stationPoseTrackingLogged;
        private struct StationPlayerPoseSnapshot
        {
            internal bool Valid;
            internal PlayerControllerB Player;
            internal Vector3 Position;
            internal Quaternion Rotation;
            internal Vector3 ServerPosition;
            internal bool SnapToServerPosition;
            internal bool DisableSyncInAnimation;
            internal bool DisableLookInput;
            internal bool FreeRotationInInteractAnimation;
            internal bool ClampLooking;
            internal float MinVerticalClamp;
            internal float MaxVerticalClamp;
            internal float HorizontalClamp;
            internal bool InSpecialInteractAnimation;
            internal bool EnteringSpecialAnimation;
            internal bool HadController;
            internal bool ControllerDetectCollisions;
            internal bool ControllerEnabled;
            internal bool WasCrouching;
            internal bool CameraBaselineCaptured;
            internal Vector3 CameraPlayerLocalPosition;
        }

        private static bool _stationPoseSettleActive;
        private static bool _stationPoseSettleTransferToFocus;
        private static PlayerControllerB _stationPoseSettlePlayer;
        private static Transform _stationPoseSettleAnchor;
        private static Vector3 _stationPoseSettleTargetPosition;
        private static Quaternion _stationPoseSettleTargetRotation;
        private static float _stationPoseSettleTargetCameraUp;
        private static bool _stationPoseSettleEntryCameraPoseCaptured;
        private static Vector3 _stationPoseSettleEntryCameraWorldPosition;
        private static Quaternion _stationPoseSettleEntryCameraWorldRotation = Quaternion.identity;
        // Vanilla shoulder relation in the gameplay camera frame, captured at
        // settle start. Unlike the fields above it outlives the settle: the enter path and
        // the exit glide read it, so it clears on settle abort and at focus end.
        private static bool _entryStandingShoulderRelationValid;
        private static Vector3 _entryStandingShoulderPointInCamera;
        private static Vector3 _entryStandingShoulderLineInCamera;
        // Render-only camera pin during the settle: the settle rides
        // the camera to the desk in ~2 heavy frames, then the enter path snaps
        // it back to the entry pose - a visible back-and-forth teleport. The
        // pin holds the RENDERED camera position at the entry capture and is
        // undone at the next tick before any logic or capture reads it.
        private static bool _stationPoseSettleCameraRenderPinActive;
        private static Vector3 _stationPoseSettleCameraRenderPinSavedPosition;
        private static StationPlayerPoseSnapshot _stationPoseSettleSnapshot;
        private static float _stationPoseSettleStartedAt;
        private static int _stationPoseSettleFrames;
        private static int _stationPoseSettleHardSetFrame = -1;
        private static bool _stationPlayerPoseLockActive;
        private static PlayerControllerB _stationPlayerPosePlayer;
        private static Vector3 _stationPlayerPoseTargetPosition;
        private static Quaternion _stationPlayerPoseTargetRotation = Quaternion.identity;
        private static string _stationPlayerPoseTargetAnchorKind;
        private static bool _stationPlayerPoseUsesApiFloorRoot;
        private static float _stationPlayerPoseFloorDeltaWorldY;
        private static float _stationPlayerPoseNextRootTelemetryAt;
        private static Vector3 _stationPlayerPoseSavedPosition;
        private static Quaternion _stationPlayerPoseSavedRotation;
        private static Quaternion _stationPlayerPoseHandbackRotation = Quaternion.identity;
        private static float _stationPlayerPoseHandbackCameraPitch;
        private static Vector3 _stationPlayerPoseSavedServerPosition;
        private static bool _stationPlayerPoseSavedSnapToServerPosition;
        private static bool _stationPlayerPoseSavedDisableSyncInAnimation;
        private static bool _stationPlayerPoseSavedFreeRotationInInteractAnimation;
        private static bool _stationPlayerPoseSavedInSpecialInteractAnimation;
        private static bool _stationPlayerPoseSavedEnteringSpecialAnimation;
        private static bool _stationPlayerPoseHadController;
        private static bool _stationPlayerPoseSavedControllerDetectCollisions;
        private static bool _stationPlayerPoseSavedControllerEnabled;
        private static bool _stationPlayerPoseSavedWasCrouching;
        private static bool _stationPlayerCameraBaselineCaptured;
        private static Vector3 _stationPlayerCameraPlayerLocalPosition;
        private static CCTVLocalCameraPositionStabilizer _stationPlayerCameraPositionStabilizer;
        // First-person/local renderers and visor can sit directly on the seated
        // camera transition path. Hide only for the local focus view and restore
        // from saved state on every cleanup path.
        private sealed class LocalRendererState
        {
            public Renderer Renderer;
            public bool WasEnabled;
            public ShadowCastingMode ShadowCastingMode;
            public bool ReceiveShadows;
            public bool ForceRenderingOff;
            public bool AllowOcclusionWhenDynamic;
            public bool HasUpdateWhenOffscreen;
            public bool UpdateWhenOffscreen;
            public Transform Transform;
            public Vector3 LocalPosition;
            public bool ApplyFirstPersonArmsOffset;
            public Transform OffsetTransform;
            public Vector3 OffsetLocalPosition;
            public Quaternion OffsetLocalRotation;
        }

        private static readonly List<LocalRendererState> _focusHiddenLocalRenderers = new List<LocalRendererState>();
        private static readonly List<LocalRendererState> _focusForcedLocalRenderers = new List<LocalRendererState>();
        private static bool _obstructorMaskEntryCrouching;
        private static bool _localFirstPersonArmsActiveLogged;
        private static bool _firstPersonArmsCameraPoseCaptured;
        private static Transform _firstPersonArmsCameraPoseRoot;
        private static bool _firstPersonArmsCameraFollowLogged;
        // Per-frame stash of the animator-owned arms-root pose read before the
        // glue write. A second glue in the same frame reuses it instead of
        // re-reading the camera-glued pose it already wrote.
        private static int _firstPersonArmsPresentationFrame = -1;
        private static Transform _firstPersonArmsPresentationRoot;
        private static Vector3 _firstPersonArmsPresentationAnimPosition;
        private static Quaternion _firstPersonArmsPresentationAnimRotation = Quaternion.identity;
        private static bool _holdLocalObstructorsForInteractionsApiRestore;
        private static readonly HashSet<string> _localObstructorCallLogs =
            new HashSet<string>(StringComparer.Ordinal);
        // One boundary-recovery line per (operation:reason), cleared with the
        // obstructor log set so a fresh focus session logs its boundaries again.
        private static readonly HashSet<string> _boundaryInputRecoveryLogs =
            new HashSet<string>(StringComparer.Ordinal);
        private static float _stationRadarLookBlend;
        // Press-contact feed flip (see STATION_FOCUS_ENTER_FEED_FLIP_DELAY).
        private static bool _stationFeedFlipPending;
        private static float _stationFeedFlipAt;
        private static float _stationRadarLookSuppressedUntil;
        private static float _stationFocusAnchorForcedUntil;
        private static bool _radarLookEventState;
        private static bool _chairEventActive;
    }
}
