using System;
using System.Reflection;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;
using Y4NGZCore.Modules;
using Y4NGZCore.Modules.Hud;

using Y4NGZCompany.Facility.Mainframe;
namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal sealed class MainframeInteractionSession
    {
        private const float PlayerBlendDuration = 0.52f;
        private const float CameraApproachDuration = 0.52f;
        private const float KeyboardGlanceHoldSeconds = 1.10f;
        private const float CameraFocusBlendDuration = 0.90f;
        private const float TeleportFailsafeDistance = 5.25f;
        private const string HudHoldWarnKey = "cctv.mainframe.hudHold";

        // Lethal Company renders at a very low internal resolution and the mainframe screen is a
        // world-space canvas drawn by the gameplay camera, so the only way to give the screen text
        // more actual pixels is to make the screen cover more of the frame. The focus pose is fixed
        // by the prefab anchor, so the remaining lever is a modest lens zoom held for as long as
        // the player is reading the screen. Restored with the rest of the camera state on Stop.
        private const float FocusFovFactor = 0.72f;
        private const float MinFocusFieldOfView = 36f;

        private readonly MonoBehaviour _owner;
        private readonly Transform _root;
        private readonly MainframeSupport _mainframe;
        private readonly MainframeScreenController _screen;

        private MainframeTypingArms _arms;
        private bool _armsEnabledAtBegin;

        private Transform _playerRootAnchor;
        private Transform _focusAnchor;
        private Transform _glanceAnchor;
        private Transform _screenCenter;
        private bool _missingAnchorLogged;

        private PlayerControllerB _player;
        private Camera _camera;
        private Transform _cameraTransform;
        private Transform _savedCameraParent;
        private float _savedCameraUp;
        private float _savedCameraFieldOfView;
        private float _savedCameraNearClipPlane;
        private bool _cameraStateCaptured;
        private Vector3 _introStartPosition;
        private Quaternion _introStartRotation;

        private Vector3 _playerStartPosition;
        private Quaternion _playerStartRotation;
        private bool _savedInSpecialInteractAnimation;
        private bool _savedEnteringSpecialAnimation;
        private bool _savedDisableLookInput;
        private bool _savedDisableMoveInput;
        private bool _savedDisableInteract;
        private bool _savedControllerEnabled;
        private bool _controllerStateCaptured;
        private bool _enteredCrouching;
        private bool _armoryBodyClaimed;

        private GrabbableObject _hiddenHeldItem;
        private Renderer[] _visorRenderers;
        private bool[] _visorRendererStates;

        private string _enterTrigger;
        private string _stopTrigger;
        private int _startingHealth = -1;
        private int _lastHealth = -1;
        private float _startedAt;
        private int _startedFrame;
        private float _playerBlendStartedAt;
        private short _sessionYaw;
        private bool _active;
        private bool _playerBlendComplete;
        private bool _hudHeld;
        private bool _stationOverlayMode;
        private object _stationOverlayHandle;
        private bool _exitingOverlay;
        private float _overlayExitStartedAt;
        private float _typingPulseUntil;
        private float _typingLayerWeight;
        private string _pendingExitReason;

        private static MainframeInteractionSession _activeLocalSession;
        // The session that owns the local body for FirstPersonViewCompat: armed before entering
        // special animation or starting typing arms, and cleared in Stop so a fault never strands it.
        private static MainframeInteractionSession _seatedLocalSession;
        private static int _lastActiveFrame = -1;

        internal bool IsActive => _active;

        internal static bool IsAnyLocalSessionActive =>
            _activeLocalSession != null && _activeLocalSession.IsActive;

        internal static bool IsLocalSessionActiveFor(PlayerControllerB player)
        {
            MainframeInteractionSession session = _activeLocalSession;
            return player != null && session != null && session._active && ReferenceEquals(session._player, player);
        }

        internal static bool WasActiveThisFrame => _lastActiveFrame == Time.frameCount;

        /// <summary>Terminal keystrokes (typed characters, arrows, Enter) route into the active
        /// local session's typing arms; no-op when no session or arms are active.</summary>
        internal static void NotifyScreenKeystroke(int fingerIndex, float strength)
        {
            MainframeInteractionSession session = _activeLocalSession;
            if (session == null || !session.IsActive || session._exitingOverlay)
                return;

            ulong mainframeNetId = session._mainframe != null ? session._mainframe.NetworkObjectId : 0UL;
            CCTVOperatorAnimSync.NotifyLocalMainframeKeystroke(session._player, mainframeNetId);

            if (session._stationOverlayMode)
            {
                session._typingPulseUntil = Time.unscaledTime + 0.42f;
                return;
            }

            session._arms?.PlaySemanticKeystroke(fingerIndex, strength);
        }

        /// <summary>True while a local mainframe session owns <paramref name="player"/>'s body.
        /// <paramref name="armsVisible"/> is true while typing arms are presented (or the arms
        /// renderer's state at Begin); <paramref name="enteredCrouching"/> is the pre-seat crouch
        /// posture recorded before standing the player up. Read every frame by FirstPersonViewCompat.</summary>
        internal static bool TryGetLocalSeatArms(PlayerControllerB player, out bool armsVisible, out bool enteredCrouching)
        {
            MainframeInteractionSession session = _seatedLocalSession;
            bool seated = player != null && session != null && ReferenceEquals(session._player, player);
            armsVisible = seated && (session._arms != null || session._armsEnabledAtBegin);
            enteredCrouching = seated && session._enteredCrouching;
            return seated;
        }

        /// <summary>The terminal's LOGOUT: ends the active local session as Escape would.</summary>
        internal static void StopActiveLocalSession(string reason)
        {
            MainframeInteractionSession session = _activeLocalSession;
            if (session != null && session.IsActive)
                session.Stop(reason);
        }

        /// <summary>
        /// Plugin teardown. Ends the active local session (which releases its HUD hold) and, should
        /// that throw, still lets the mainframe's holder go, so a torn-down plugin never leaves the HUD hidden.
        /// </summary>
        internal static void Shutdown()
        {
            try
            {
                StopActiveLocalSession("plugin-shutdown");
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][MainframeInteract] Failed to stop the session at shutdown: {ex.Message}");
            }
            finally
            {
                _activeLocalSession = null;
                try
                {
                    MainframeHudHold.Release();
                }
                catch (Exception ex)
                {
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][MainframeInteract] Failed to restore HUD at shutdown: {ex.Message}");
                }
            }
        }

        internal MainframeInteractionSession(
            MonoBehaviour owner,
            Transform root,
            MainframeSupport mainframe,
            MainframeScreenController screen)
        {
            _owner = owner;
            _root = root;
            _mainframe = mainframe;
            _screen = screen;
        }

        /// <summary>
        /// Entry gate shared by hover prompt, interact activation, async claim resolution, and
        /// session start so Pause Menu, F9 DebugGUI / unlocked-cursor modals, Chat, enemy grabs,
        /// and active special animations can never start a mainframe session.
        /// </summary>
        internal static bool CanPlayerStartSession(PlayerControllerB player)
        {
            if (player == null || !player.gameObject.activeInHierarchy || !IsLocalPlayer(player))
                return false;
            if (player.isPlayerDead || !player.isPlayerControlled)
                return false;
            if (player.inTerminalMenu || player.isTypingChat || player.inSpecialMenu)
                return false;
            if (player.quickMenuManager != null && player.quickMenuManager.isMenuOpen)
                return false;
            if (player.inAnimationWithEnemy != null)
                return false;
            if (player.inSpecialInteractAnimation || player.enteringSpecialAnimation)
                return false;
            if (player.isClimbingLadder || player.inShockingMinigame || player.inVehicleAnimation)
                return false;
            if (player.disableLookInput || player.disableInteract)
                return false;
            if (Cursor.lockState != CursorLockMode.Locked || Cursor.visible)
                return false;
            return true;
        }

        internal bool Begin(PlayerControllerB player)
        {
            if (_active)
                Stop("reenter");

            if (!CanPlayerStartSession(player))
                return false;

            if (_mainframe == null || _screen == null || !EnsureAnchors())
                return false;

            if (_mainframe.IsLockedOut)
                return false;

            _player = player;
            _camera = player.gameplayCamera;
            _cameraTransform = _camera != null ? _camera.transform : null;
            _playerStartPosition = player.transform.position;
            _playerStartRotation = player.transform.rotation;
            _sessionYaw = ResolveAnchorYaw();
            _startedAt = Time.unscaledTime;
            _startedFrame = Time.frameCount;
            _playerBlendStartedAt = _startedAt;
            _playerBlendComplete = false;
            _startingHealth = ReadPlayerHealth(player);
            _lastHealth = _startingHealth;
            _enterTrigger = null;
            _stopTrigger = CCTVOperatorAnimSync.MainframeDefaultStopTrigger;
            _enteredCrouching = player.isCrouching;
            _armsEnabledAtBegin = player.thisPlayerModelArms != null && player.thisPlayerModelArms.enabled;
            _active = true;
            _activeLocalSession = this;
            MarkActiveThisFrame();

            try
            {
                _stationOverlayMode = false;
                _stationOverlayHandle = null;
                _exitingOverlay = false;
                _typingPulseUntil = 0f;
                _typingLayerWeight = 0f;
                _pendingExitReason = null;

                // Capture standing world pitch before PlayableOverlay modifies cameraUp or CameraContainer.
                float entryCameraPitch = _cameraTransform != null
                    ? MonitorFocus.GetSignedCameraPitchDegrees(_cameraTransform.rotation)
                    : player.cameraUp;

                // Pass B: Prefer the vanilla-faithful PlayableOverlay + SpecialStation path
                // (unified Mainframe_Station_Enter/Idle/Typing/Exit clips driving CameraContainer +
                // ScavengerModelArmsOnly + full TP rig at native 1:1 FOV with helmet visor visible).
                if (StationOverlayBridge.TryStartMainframeStation(
                        player,
                        _playerRootAnchor,
                        out object overlayHandle,
                        out string overlayReason))
                {
                    _stationOverlayMode = true;
                    _stationOverlayHandle = overlayHandle;
                    StationOverlayBridge.BindHands(overlayHandle, player, _playerRootAnchor, true, true,
                        () => new StationPose(true, Time.unscaledTime - _startedAt,
                            _exitingOverlay ? Time.unscaledTime - _overlayExitStartedAt : 0f),
                        entryCameraPitch, _screenCenter);
                    _seatedLocalSession = this;

                    CapturePlayerControlState();
                    HoldHudForSession();
                    // Enter vanilla special-animation state WITHOUT firing raw SA_typeOnTerminal
                    // (PlayableOverlay drives the full clip over PreviousInputs).
                    _savedInSpecialInteractAnimation = player.inSpecialInteractAnimation;
                    _savedEnteringSpecialAnimation = player.enteringSpecialAnimation;
                    player.disableLookInput = true;
                    player.disableMoveInput = true;
                    player.disableInteract = true;
                    player.UpdateSpecialAnimationValue(true, _sessionYaw);
                    player.inSpecialInteractAnimation = true;
                    player.enteringSpecialAnimation = false;

                    CCTVOperatorAnimSync.SendMainframeEnter(
                        player,
                        _sessionYaw,
                        _mainframe != null ? _mainframe.NetworkObjectId : 0UL);
                    _screen.BeginTerminalSession(_camera);

                    SurveillanceBootstrap.Log?.LogInfo(
                        "[LethalCCTV][MainframeInteract] session_started (StationOverlay) " +
                        $"player=#{player.playerClientId} yaw={_sessionYaw} hacked={_mainframe.IsHacked} " +
                        $"health={_startingHealth} root='{(_root != null ? _root.name : "<null>")}'.");
                    return true;
                }

                // Fallback legacy path when SpecialStation overlay bundle/API is unavailable.
                _armoryBodyClaimed = MainframeArmoryBodyClaim.TryClaim(player);
                _seatedLocalSession = this;

                CaptureCameraState();
                if (_cameraTransform != null)
                {
                    _introStartPosition = _cameraTransform.position;
                    _introStartRotation = _cameraTransform.rotation;
                }
                CapturePlayerControlState();
                HideLocalViewObstructions();
                HoldHudForSession();
                CCTVOperatorAnimSync.ResolveVanillaTerminalAnimation(out _enterTrigger, out _stopTrigger);
                EnterSpecialAnimation();
                CCTVOperatorAnimSync.SendMainframeEnter(
                    player,
                    _sessionYaw,
                    _mainframe != null ? _mainframe.NetworkObjectId : 0UL);
                _arms = new MainframeTypingArms(_root);
                if (!_arms.Begin(player))
                    _arms = null;

                _screen.BeginTerminalSession(_camera);

                SurveillanceBootstrap.Log?.LogInfo(
                    "[LethalCCTV][MainframeInteract] session_started " +
                    $"player=#{player.playerClientId} yaw={_sessionYaw} hacked={_mainframe.IsHacked} " +
                    $"health={_startingHealth} enteredCrouching={_enteredCrouching} " +
                    $"armoryClaim={_armoryBodyClaimed} root='{(_root != null ? _root.name : "<null>")}'.");

                return true;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][MainframeInteract] Begin failed; aborting mainframe session: {ex.Message}");
                Stop("begin-failed");
                return false;
            }
        }

        internal void Tick()
        {
            if (!_active)
                return;

            MarkActiveThisFrame();

            string interruptReason = GetInterruptReason();
            if (!string.IsNullOrEmpty(interruptReason))
            {
                StopImmediate(interruptReason);
                return;
            }

            if (_stationOverlayMode)
            {
                if (_exitingOverlay)
                {
                    float exitElapsed = Time.unscaledTime - _overlayExitStartedAt;
                    if (exitElapsed >= StationOverlayBridge.MainframeExitDurationSeconds ||
                        !StationOverlayBridge.IsActive(_stationOverlayHandle))
                    {
                        StopImmediate(_pendingExitReason ?? "exit-complete");
                    }
                    return;
                }

                if (IsExitPressed())
                {
                    Stop("escape");
                    return;
                }

                if (!StationOverlayBridge.IsActive(_stationOverlayHandle))
                {
                    StopImmediate("overlay-ended");
                    return;
                }

                float idleBlend = StationOverlayBridge.BlendEntry(
                    _stationOverlayHandle, Time.unscaledTime - _startedAt, keyboard: true);

                // Smoothly blend Layer 2 (Typing) while user is actively typing
                float dt = Mathf.Max(Time.unscaledDeltaTime, 1f / 240f);
                float typingTarget = (idleBlend > 0.5f && Time.unscaledTime < _typingPulseUntil) ? 1f : 0f;
                float typingRate = typingTarget > _typingLayerWeight ? 10f : 5f;
                _typingLayerWeight = Mathf.MoveTowards(_typingLayerWeight, typingTarget, dt * typingRate);
                StationOverlayBridge.TrySetLayerWeight(_stationOverlayHandle, StationOverlayBridge.MainframeLayerTyping, _typingLayerWeight);
                return;
            }

            if (IsExitPressed())
            {
                Stop("escape");
                return;
            }

            DrivePlayerAnchorBlend();
            _arms?.Tick();
        }

        internal void LateTick()
        {
            if (!_active)
                return;

            MarkActiveThisFrame();
            if (_stationOverlayMode)
            {
                if (!_exitingOverlay)
                    HoldHudForSession();
                return;
            }

            // HUDManager's Update has lerped each held element group toward vanilla's target; hide them again.
            HoldHudForSession();

            if (_playerBlendComplete)
                SetPlayerRootToAnchor();

            DriveCameraLate();
            _arms?.LateTick(Time.unscaledTime - _startedAt);
        }

        internal void Stop(string reason)
        {
            if (!_active && _player == null && !_armoryBodyClaimed && !ReferenceEquals(_seatedLocalSession, this))
                return;

            // Graceful crisp 0.40s Mainframe_Station_Exit pull-back for normal user exits
            bool graceful = _stationOverlayMode && !_exitingOverlay && IsGracefulExitReason(reason);
            if (graceful && _stationOverlayHandle != null &&
                StationOverlayBridge.TryBeginExit(_stationOverlayHandle, out _))
            {
                _exitingOverlay = true;
                _overlayExitStartedAt = Time.unscaledTime;
                _pendingExitReason = reason;
                _mainframe?.ReleaseOperatorClaim();
                if (_player != null)
                {
                    CCTVOperatorAnimSync.SendMainframeExit(
                        _player,
                        _mainframe != null ? _mainframe.NetworkObjectId : 0UL);
                }
                ReleaseHudForSession();
                if (_screen != null)
                    _screen.EndTerminalSession(reason ?? "session-ended");
                return;
            }

            StopImmediate(reason);
        }

        private static bool IsGracefulExitReason(string reason)
        {
            return string.Equals(reason, "escape", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(reason, "logout", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(reason, "completed", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(reason, "interact", StringComparison.OrdinalIgnoreCase);
        }

        private void StopImmediate(string reason)
        {
            if (!_active && _player == null && !_armoryBodyClaimed && !ReferenceEquals(_seatedLocalSession, this))
                return;

            MarkActiveThisFrame();

            PlayerControllerB player = _player;
            try
            {
                if (_stationOverlayHandle != null)
                {
                    if (!_exitingOverlay || StationOverlayBridge.IsActive(_stationOverlayHandle))
                    {
                        StationOverlayBridge.TryStop(
                            _stationOverlayHandle,
                            string.Equals(reason, "plugin-shutdown", StringComparison.Ordinal) ? "Shutdown" : "Interrupted");
                    }
                    _stationOverlayHandle = null;
                }

                if (player != null)
                {
                    if (!_stationOverlayMode)
                        TryTriggerPlayerAnimator(player, _stopTrigger);
                    RestoreSpecialAnimation(player);
                    RestorePlayerControl(player);
                    if (!_exitingOverlay)
                    {
                        CCTVOperatorAnimSync.SendMainframeExit(
                            player,
                            _mainframe != null ? _mainframe.NetworkObjectId : 0UL);
                    }
                }
                if (!_exitingOverlay)
                    _mainframe?.ReleaseOperatorClaim();

                _arms?.Stop(reason);
                _arms = null;
                if (!_stationOverlayMode)
                {
                    RestoreLocalViewObstructions(player);
                    RestoreCameraState(player);
                }
                ReleaseHudForSession();

                if (!_exitingOverlay && _screen != null)
                    _screen.EndTerminalSession(reason ?? "session-ended");

                SurveillanceBootstrap.Log?.LogInfo(
                    "[LethalCCTV][MainframeInteract] session_stopped " +
                    $"reason='{reason ?? "unspecified"}' overlay={_stationOverlayMode} player=#{(player != null ? player.playerClientId.ToString() : "<none>")}.");
            }
            finally
            {
                if (_armoryBodyClaimed)
                {
                    MainframeArmoryBodyClaim.Release(player);
                    _armoryBodyClaimed = false;
                }

                if (ReferenceEquals(_seatedLocalSession, this))
                    _seatedLocalSession = null;

                if (ReferenceEquals(_activeLocalSession, this))
                    _activeLocalSession = null;

                _player = null;
                _camera = null;
                _cameraTransform = null;
                _savedCameraParent = null;
                _savedCameraUp = 0f;
                _cameraStateCaptured = false;
                _introStartPosition = Vector3.zero;
                _introStartRotation = Quaternion.identity;
                _controllerStateCaptured = false;
                _enteredCrouching = false;
                _enterTrigger = null;
                _stopTrigger = null;
                _startingHealth = -1;
                _lastHealth = -1;
                _sessionYaw = 0;
                _active = false;
                _playerBlendComplete = false;
                _stationOverlayMode = false;
                _stationOverlayHandle = null;
                _exitingOverlay = false;
                _overlayExitStartedAt = 0f;
                _typingPulseUntil = 0f;
                _typingLayerWeight = 0f;
                _pendingExitReason = null;
            }
        }

        private bool EnsureAnchors()
        {
            if (_playerRootAnchor == null)
                _playerRootAnchor = FindDeepChild(_root, "MainframePlayerRootAnchor");
            if (_focusAnchor == null)
                _focusAnchor = FindDeepChild(_root, "MainframeFocusViewAnchor");
            if (_glanceAnchor == null)
                _glanceAnchor = FindDeepChild(_root, "MainframeKeyboardGlanceAnchor");
            if (_screenCenter == null)
                _screenCenter = FindDeepChild(_root, "MainframeScreenCenter");

            bool ready = _playerRootAnchor != null && _focusAnchor != null && _glanceAnchor != null;
            if (!ready && !_missingAnchorLogged)
            {
                _missingAnchorLogged = true;
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV][MainframeInteract] Missing MainframePlayerRootAnchor, MainframeKeyboardGlanceAnchor, or MainframeFocusViewAnchor; mainframe session disabled.");
            }

            return ready;
        }

        private void CaptureCameraState()
        {
            if (_camera == null || _cameraTransform == null)
                return;

            // Capture container-rest camera parameters rather than gameplayCamera.localPosition,
            // which may hold a transient FPV forward shift at the moment interaction begins.
            _savedCameraParent = _cameraTransform.parent;
            _savedCameraUp = _player != null ? _player.cameraUp : 0f;
            _savedCameraFieldOfView = _camera.fieldOfView;
            _savedCameraNearClipPlane = _camera.nearClipPlane;
            _cameraStateCaptured = true;
        }

        private void RestoreCameraState(PlayerControllerB player)
        {
            if (!_cameraStateCaptured || _camera == null || _cameraTransform == null)
                return;

            if (_cameraTransform.parent == _savedCameraParent)
            {
                _cameraTransform.localPosition = Vector3.zero;
                _cameraTransform.localEulerAngles = CctvExitCameraPose.HandbackLocalEuler(
                    Vector3.zero,
                    _savedCameraUp,
                    out _);
            }

            _camera.fieldOfView = _savedCameraFieldOfView;
            _camera.nearClipPlane = _savedCameraNearClipPlane;

            if (player != null)
            {
                player.cameraUp = _savedCameraUp;
                if (!player.isPlayerDead && player.isPlayerControlled)
                {
                    MonitorFocus.EnforceExitCameraLocalYawInvariant(
                        player,
                        "mainframe-session-stopped",
                        reassertNextFrame: false);
                }
            }
        }

        /// <summary>The held item (parented to the right hand the typing
        /// pose drives) and the helmet visor rim both cover the screen during the close-up.
        /// Hide both locally for the session; remote clients are unaffected.</summary>
        private void HideLocalViewObstructions()
        {
            if (_player == null)
                return;

            try
            {
                GrabbableObject held = _player.currentlyHeldObjectServer;
                if (held != null)
                {
                    held.EnableItemMeshes(false);
                    _hiddenHeldItem = held;
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][MainframeInteract] Failed to hide held item meshes: {ex.Message}");
            }

            if (_player.localVisor != null)
            {
                _visorRenderers = _player.localVisor.GetComponentsInChildren<Renderer>(true);
                _visorRendererStates = new bool[_visorRenderers.Length];
                for (int i = 0; i < _visorRenderers.Length; i++)
                {
                    _visorRendererStates[i] = _visorRenderers[i] != null && _visorRenderers[i].enabled;
                    if (_visorRenderers[i] != null)
                        _visorRenderers[i].enabled = false;
                }
            }
        }

        private void RestoreLocalViewObstructions(PlayerControllerB player)
        {
            try
            {
                // Only re-enable if it is still the held object; drops/pocketing during an
                // interrupt are managed by vanilla and must not be overridden.
                if (_hiddenHeldItem != null && player != null &&
                    ReferenceEquals(player.currentlyHeldObjectServer, _hiddenHeldItem))
                {
                    _hiddenHeldItem.EnableItemMeshes(true);
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][MainframeInteract] Failed to restore held item meshes: {ex.Message}");
            }

            if (_visorRenderers != null && _visorRendererStates != null)
            {
                for (int i = 0; i < _visorRenderers.Length && i < _visorRendererStates.Length; i++)
                {
                    if (_visorRenderers[i] != null)
                        _visorRenderers[i].enabled = _visorRendererStates[i];
                }
            }

            _hiddenHeldItem = null;
            _visorRenderers = null;
            _visorRendererStates = null;
        }

        // The session's HUD groups are a hold on the shared suppression stack (MainframeHudHold), taken at
        // Begin, re-asserted every LateTick and released at Stop. Per-frame path, so a failure warns once.
        // Taken and re-asserted only while Y4NGZUI's [Hide HUD] At Stations is on (StationHudHideSignal;
        // true when Y4NGZUI is absent). Turned off mid-session, the hold is released at once and the next LateTick
        // after it turns back on takes it again; _hudHeld is that state, so the off path costs nothing per frame.
        private void HoldHudForSession()
        {
            try
            {
                if (StationHudHideSignal.HideAtStations)
                {
                    MainframeHudHold.Take(HUDManager.Instance);
                    _hudHeld = true;
                }
                else if (_hudHeld)
                {
                    MainframeHudHold.Release();
                    _hudHeld = false;
                }
            }
            catch (Exception ex)
            {
                ModuleDiagnostics.WarnOnce(HudHoldWarnKey, $"[LethalCCTV][MainframeInteract] Failed to hold HUD for session: {ex.Message}");
            }
        }

        private void ReleaseHudForSession()
        {
            _hudHeld = false;
            try
            {
                MainframeHudHold.Release();
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][MainframeInteract] Failed to restore HUD after session: {ex.Message}");
            }
        }

        private void CapturePlayerControlState()
        {
            if (_player == null)
                return;

            _savedInSpecialInteractAnimation = _player.inSpecialInteractAnimation;
            _savedEnteringSpecialAnimation = _player.enteringSpecialAnimation;
            _savedDisableLookInput = _player.disableLookInput;
            _savedDisableMoveInput = _player.disableMoveInput;
            _savedDisableInteract = _player.disableInteract;

            if (_player.thisController != null)
            {
                _savedControllerEnabled = _player.thisController.enabled;
                _controllerStateCaptured = true;
            }
        }

        private void EnterSpecialAnimation()
        {
            if (_player == null)
                return;

            try
            {
                _player.Crouch(false);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][MainframeInteract] Crouch(false) failed: {ex.Message}");
            }

            try
            {
                _player.disableLookInput = true;
                _player.disableMoveInput = true;
                _player.disableInteract = true;
                _player.UpdateSpecialAnimationValue(true, _sessionYaw);
                _player.inSpecialInteractAnimation = true;
                _player.enteringSpecialAnimation = false;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][MainframeInteract] Failed to enter special-animation stance: {ex.Message}");
            }

            TryTriggerPlayerAnimator(_player, _enterTrigger);
        }

        private void RestoreSpecialAnimation(PlayerControllerB player)
        {
            if (player == null)
                return;

            // Never clobber an enemy grab's special-animation state on forced exit.
            if (player.inAnimationWithEnemy != null)
                return;

            try
            {
                player.UpdateSpecialAnimationValue(false, 0);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][MainframeInteract] UpdateSpecialAnimationValue(false) failed: {ex.Message}");
            }

            bool otherSpecialOwnerLive = player.isClimbingLadder
                || player.inShockingMinigame
                || player.inVehicleAnimation
                || player.inTerminalMenu;
            player.inSpecialInteractAnimation = CctvFocusInputLockPolicy.ShouldRestorePriorLock(
                _savedInSpecialInteractAnimation, otherSpecialOwnerLive);
            player.enteringSpecialAnimation = CctvFocusInputLockPolicy.ShouldRestorePriorLock(
                _savedEnteringSpecialAnimation, otherSpecialOwnerLive);
        }

        private void RestorePlayerControl(PlayerControllerB player)
        {
            if (player == null)
                return;

            bool assertingContextLive = HasBlockingUiOrOtherLockOwner(player);
            player.disableLookInput = CctvFocusInputLockPolicy.ShouldRestorePriorLock(_savedDisableLookInput, assertingContextLive);
            player.disableMoveInput = CctvFocusInputLockPolicy.ShouldRestorePriorLock(_savedDisableMoveInput, assertingContextLive);
            player.disableInteract = CctvFocusInputLockPolicy.ShouldRestorePriorLock(_savedDisableInteract, assertingContextLive);

            if (_controllerStateCaptured && player.thisController != null)
                player.thisController.enabled = _savedControllerEnabled;
        }

        private static bool HasBlockingUiOrOtherLockOwner(PlayerControllerB player)
        {
            if (player == null)
                return false;
            if (player.inTerminalMenu || player.isTypingChat || player.inSpecialMenu)
                return true;
            if (player.quickMenuManager != null && player.quickMenuManager.isMenuOpen)
                return true;
            if (player.isPlayerDead || player.inAnimationWithEnemy != null)
                return true;
            if (player.isClimbingLadder || player.inShockingMinigame || player.inVehicleAnimation)
                return true;
            return false;
        }

        private void DrivePlayerAnchorBlend()
        {
            if (_player == null || _playerRootAnchor == null)
                return;

            float t = Mathf.Clamp01((Time.unscaledTime - _playerBlendStartedAt) / Mathf.Max(0.01f, PlayerBlendDuration));
            float k = Smooth(t);

            Vector3 targetPosition = _playerRootAnchor.position;
            Quaternion targetRotation = Quaternion.Euler(0f, _playerRootAnchor.eulerAngles.y, 0f);
            Vector3 position = Vector3.Lerp(_playerStartPosition, targetPosition, k);
            Quaternion rotation = Quaternion.Slerp(_playerStartRotation, targetRotation, k);

            _player.transform.SetPositionAndRotation(position, rotation);
            if (t >= 1f)
            {
                _playerBlendComplete = true;
                SetPlayerRootToAnchor();
            }
        }

        private void SetPlayerRootToAnchor()
        {
            if (_player == null || _playerRootAnchor == null)
                return;

            _player.transform.SetPositionAndRotation(
                _playerRootAnchor.position,
                Quaternion.Euler(0f, _playerRootAnchor.eulerAngles.y, 0f));
        }

        private void DriveCameraLate()
        {
            if (_cameraTransform == null || _playerRootAnchor == null || _glanceAnchor == null || _focusAnchor == null)
                return;

            float time = Time.unscaledTime - _startedAt;
            // Blend from the camera's actual captured pose: LC's real standing eye height is
            // taller than a fixed guess.
            Vector3 standPos = _introStartPosition;
            Quaternion standRot = _introStartRotation;

            float lookUpStart = CameraApproachDuration + KeyboardGlanceHoldSeconds;
            Vector3 camPos;
            Quaternion camRot;
            float focusBlend;

            if (time < CameraApproachDuration)
            {
                float k = Smooth(time / Mathf.Max(0.01f, CameraApproachDuration));
                camPos = Vector3.Lerp(standPos, _glanceAnchor.position, k);
                camRot = Quaternion.Slerp(standRot, _glanceAnchor.rotation, k);
                focusBlend = 0f;
            }
            else if (time < lookUpStart)
            {
                camPos = _glanceAnchor.position;
                camRot = _glanceAnchor.rotation;
                focusBlend = 0f;
            }
            else
            {
                float k = Smooth(Mathf.Clamp01((time - lookUpStart) / Mathf.Max(0.01f, CameraFocusBlendDuration)));
                camPos = Vector3.Lerp(_glanceAnchor.position, _focusAnchor.position, k);
                camRot = Quaternion.Slerp(_glanceAnchor.rotation, _focusAnchor.rotation, k);
                focusBlend = k;
            }

            _cameraTransform.SetPositionAndRotation(camPos, camRot);
            ApplyFocusZoom(focusBlend);
        }

        /// <summary>
        /// Narrows the lens as the camera settles on the screen, so the screen fills more of the
        /// frame and its text lands on more of the game's (very few) internal pixels. The zoom
        /// tracks the same blend as the pose, so it never pops, and it is driven every late frame
        /// from the captured base FOV, so a vanilla FOV write earlier in the frame cannot fight it.
        /// </summary>
        private void ApplyFocusZoom(float focusBlend)
        {
            if (!_cameraStateCaptured || _camera == null)
                return;

            float baseFov = Mathf.Max(1f, _savedCameraFieldOfView);
            float zoomedFov = Mathf.Max(MinFocusFieldOfView, baseFov * FocusFovFactor);
            _camera.fieldOfView = Mathf.Lerp(baseFov, Mathf.Min(baseFov, zoomedFov), Mathf.Clamp01(focusBlend));
        }

        private string GetInterruptReason()
        {
            if (_player == null || !_player.gameObject.activeInHierarchy)
                return "player-missing";

            if (!IsLocalPlayer(_player))
                return "not-local-player";

            if (_mainframe == null)
                return "mainframe-missing";

            if (_mainframe.IsLockedOut)
                return "lockout";

            if (!_exitingOverlay &&
                _mainframe.IsSpawned &&
                NetworkManager.Singleton != null &&
                NetworkManager.Singleton.IsListening &&
                _mainframe.IsOccupiedByOther(_player))
            {
                return "occupied-by-other";
            }

            try
            {
                if (_player.isPlayerDead)
                    return "death";
                if (!_player.isPlayerControlled)
                    return "player-not-controlled";
                if (_player.inAnimationWithEnemy != null)
                    return "enemy-grab";
                if (_player.quickMenuManager != null && _player.quickMenuManager.isMenuOpen)
                    return "quick-menu";
                if (_player.teleportedLastFrame)
                    return "teleported";
                if (_player.isClimbingLadder)
                    return "ladder";
                if (_player.inShockingMinigame || _player.inVehicleAnimation)
                    return "other-activity";
                if (_player.inTerminalMenu)
                    return "terminal-menu";
                if (_player.inSpecialMenu)
                    return "special-menu";
                if (_player.isTypingChat)
                    return "chat";
                if (_player.enteringSpecialAnimation)
                    return "other-special-entering";
                if (!_player.inSpecialInteractAnimation)
                    return "special-animation-lost";
            }
            catch
            {
                return "player-state-error";
            }

            int health = ReadPlayerHealth(_player);
            if (_lastHealth >= 0 && health >= 0 && health < _lastHealth)
                return "damaged";
            if (health >= 0)
                _lastHealth = health;

            if (_playerRootAnchor != null)
            {
                Vector3 offset = _player.transform.position - _playerRootAnchor.position;
                offset.y = 0f;
                if (offset.sqrMagnitude > TeleportFailsafeDistance * TeleportFailsafeDistance)
                    return "distance-failsafe";
            }

            return null;
        }

        private short ResolveAnchorYaw()
        {
            float yaw = _playerRootAnchor != null
                ? _playerRootAnchor.eulerAngles.y
                : (_root != null ? _root.eulerAngles.y : 0f);
            return (short)Mathf.RoundToInt(Mathf.Repeat(yaw, 360f));
        }

        private bool IsExitPressed()
        {
            Keyboard keyboard = Keyboard.current;
            return (keyboard != null && keyboard.escapeKey.wasPressedThisFrame)
                || CctvSeatKeyPolicy.Leaves(CctvPadExit.MenuPressed, CctvPadExit.InteractPressed,
                    Time.frameCount - _startedFrame, Time.unscaledTime - _startedAt);
        }

        private static bool IsLocalPlayer(PlayerControllerB player)
        {
            PlayerControllerB localPlayer = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            return player != null && localPlayer != null && ReferenceEquals(player, localPlayer);
        }

        private static void MarkActiveThisFrame()
        {
            _lastActiveFrame = Time.frameCount;
        }

        private static float Smooth(float x)
        {
            x = Mathf.Clamp01(x);
            return x * x * (3f - 2f * x);
        }

        private static int ReadPlayerHealth(PlayerControllerB player)
        {
            if (player == null)
                return -1;

            try
            {
                Type type = player.GetType();
                FieldInfo field = type.GetField("health", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (field != null)
                {
                    object value = field.GetValue(player);
                    if (value is int i)
                        return i;
                    if (value is short s)
                        return s;
                    if (value is byte b)
                        return b;
                }

                PropertyInfo property = type.GetProperty("health", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (property != null)
                {
                    object value = property.GetValue(player, null);
                    if (value is int i)
                        return i;
                    if (value is short s)
                        return s;
                    if (value is byte b)
                        return b;
                }
            }
            catch (Exception ex)
            {
                if (Y4NGZCore.Diagnostics.LogGate.Once("LethalCCTV.MainframeInteract.healthRead"))
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV][MainframeInteract] Reading the player health failed; damage will not end the session: {ex.Message}");
            }

            return -1;
        }

        private static void TryTriggerPlayerAnimator(PlayerControllerB player, string trigger)
        {
            if (player == null || player.playerBodyAnimator == null || string.IsNullOrWhiteSpace(trigger))
                return;

            if (!AnimatorHasTrigger(player.playerBodyAnimator, trigger))
                return;

            player.playerBodyAnimator.ResetTrigger(trigger);
            player.playerBodyAnimator.SetTrigger(trigger);
        }

        private static bool AnimatorHasTrigger(Animator animator, string trigger)
        {
            if (animator == null || string.IsNullOrWhiteSpace(trigger))
                return false;

            AnimatorControllerParameter[] parameters = animator.parameters;
            for (int i = 0; i < parameters.Length; i++)
            {
                if (parameters[i].type == AnimatorControllerParameterType.Trigger &&
                    string.Equals(parameters[i].name, trigger, StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private static Transform FindDeepChild(Transform root, string name)
        {
            if (root == null || string.IsNullOrEmpty(name))
                return null;

            foreach (Transform child in root.GetComponentsInChildren<Transform>(true))
            {
                if (string.Equals(child.name, name, StringComparison.Ordinal))
                    return child;
            }

            return null;
        }
    }
}
