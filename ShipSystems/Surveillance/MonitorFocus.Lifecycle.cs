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
using Y4NGZCompany.Experience.Fonts;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class MonitorFocus
    {
        internal static void Initialize()
        {
            SurveillanceBootstrap.Log.LogInfo("[LethalCCTV] MonitorFocus.Initialize: starting.");

            try
            {
                // Plugin-load font scan and OpenBodyCams tick, ahead of the focus audio.
                VanillaFonts.TryGetHud3270Sdf(out _);
                OpenBodyCamsCompat.Tick();
                EnsureFocusSfx();
                EnsureProvidedFocusAudioLoading();
                EnsureFocusMachineLoopSource();
                EnsureCameraAudioProxy();
                CctvOutlineManager.Initialize();

                // The binding set lives behind TryBindInputActions so an InputUtils older
                // than the one we compile against costs only the keyboard controls, not the rest
                // of Initialize. See MonitorFocus.InputBinding.cs for why the try/catch cannot live here.
                TryBindInputActions();

                FocusMouselook.Initialize();
                Camera.onPreCull -= OnCameraPreCull;
                Camera.onPreCull += OnCameraPreCull;

                SurveillanceBootstrap.Log.LogInfo("[LethalCCTV] MonitorFocus initialized.");
            }
            catch (Exception ex)
            {
                // The catch logs the root cause; partial state is left alone for Shutdown to clean up.
                SurveillanceBootstrap.Log.LogError($"[LethalCCTV] MonitorFocus.Initialize threw: {ex}");
            }
        }

        internal static void Shutdown()
        {
            // A sliced prewarm replay may be mid-flight (CanvasGroups added, budget
            // spent). Cancel it first so the sink rolls back its own registrations; the cleanup
            // below returns early while nothing is dimmed and would never reach them.
            CancelFocusHudPrewarm();
            // Teardown lets the HUD go at once, ahead of ForceExit's cleanup, whose release
            // would otherwise fade it back in after this plugin has gone.
            _focusHudHold.ReleaseAllInstant();
            // If shutdown happens while focused (plugin reload, scene tear-down
            // during focus), route through ForceExit so disableLookInput is
            // restored. Without this the stash would leak to the next session
            // with no way to recover.
            ForceExit("shutdown");
            // Immediate (not scheduled): TickFrame stops running after shutdown,
            // so a deferred restore would leave the player invisible.
            RestoreLocalPlayerVisualStateAtControllerRestore();
            EndStationPlayerPoseTracking();
            RestoreAudioListenerToPlayer();
            // A pending exit-invariant reassert must not survive shutdown:
            // TickFrame stops, and PlayerControllerB instances persist across
            // rounds, so a stale slot would fold a stale yaw into a walking
            // player on the next init's first tick.
            _exitCameraInvariantPlayer = null;
            _exitCameraInvariantScheduledFrame = -1;
            Camera.onPreCull -= OnCameraPreCull;

            // The unsubscribe half lives beside the subscribe half, for the same
            // JIT-boundary reason. See MonitorFocus.InputBinding.cs.
            UnbindInputActions();
            RestoreStationFocusRenderBudget();
            if (_cameraAudioProxyRoot != null)
            {
                UnityEngine.Object.Destroy(_cameraAudioProxyRoot);
                _cameraAudioProxyRoot = null;
                _cameraAudioProxyListener = null;
            }
            StopFocusMachineLoop();
            if (_focusMachineLoopRoot != null)
            {
                UnityEngine.Object.Destroy(_focusMachineLoopRoot);
                _focusMachineLoopRoot = null;
                _focusMachineLoopSource = null;
            }
            FocusMouselook.Shutdown();
            RestoreFocusHudDimming();
            ShutdownFocusHudHold();
            // Shutdown station overlay bundle cache cleanly.
            StationOverlayBridge.Shutdown();
            CctvOutlineManager.Shutdown();
            CctvScreenOutlineOverlay.Shutdown();
            _audioListenerPlayer = null;
            _focusedPlayer = null;
            _exitPostureLogPending = false;
            _exitPosturePlayer = null;
            _exitPostureRestoredAt = 0f;
            _exitPostureLogAt = 0f;
            _priorDisableLook = false;
            _priorDisableMove = false;
            _priorDisableInteract = false;
            _focusViewAnimating = false;
            _focusViewExitPending = false;
            _focusViewAnimationDelayUntil = 0f;
            _physicalFocusViewActive = false;
            _stationPoseTrackingLogged = false;
            _stationPlayerPoseLockActive = false;
            _stationPlayerPosePlayer = null;
            _stationPlayerPoseSavedPosition = Vector3.zero;
            _stationPlayerPoseSavedRotation = Quaternion.identity;
            _stationPlayerPoseHandbackRotation = Quaternion.identity;
            _stationPlayerPoseHandbackCameraPitch = 0f;
            _stationPlayerPoseSavedServerPosition = Vector3.zero;
            _stationPlayerPoseSavedSnapToServerPosition = false;
            _stationPlayerPoseSavedDisableSyncInAnimation = false;
            _stationPlayerPoseSavedFreeRotationInInteractAnimation = false;
            _stationPlayerPoseSavedInSpecialInteractAnimation = false;
            _stationPlayerPoseSavedEnteringSpecialAnimation = false;
            _stationPlayerPoseHadController = false;
            _stationPlayerPoseSavedControllerDetectCollisions = false;
            _stationPlayerCameraBaselineCaptured = false;
            _stationPlayerCameraPlayerLocalPosition = Vector3.zero;
            if (_stationPlayerCameraPositionStabilizer != null)
                UnityEngine.Object.Destroy(_stationPlayerCameraPositionStabilizer);
            _stationPlayerCameraPositionStabilizer = null;
            _stationRadarLookBlend = 0f;
            _stationRadarLookSuppressedUntil = 0f;
            _stationFocusAnchorForcedUntil = 0f;
            _nextRadarInsetRefreshTime = 0f;
            _radarLookEventState = false;
            _holdLocalObstructorsForInteractionsApiRestore = false;
            _localObstructorCallLogs.Clear();
            _boundaryInputRecoveryLogs.Clear();
            _stationCameraControlActive = false;
            _stationCameraControlEnablePending = false;
            _stationCameraControlEnableAt = 0f;
            IsFocused = false;
            _isExitingFocus = false;
            ClearEntryStandingShoulderRelation();
            ActiveSlot = 0;
            _activeFeedKind = SurveillanceFeedKind.Facility;
            _activeBodycamPlayerSlot = -1;
        }

        internal static CCTVCamera GetActiveCamera()
        {
            if (!IsFacilityFeedActive)
                return null;
            return QuadCameraAssignment.GetBoundCamera(ActiveSlot);
        }

        internal static bool ShouldSuppressPlayerInput(PlayerControllerB player)
        {
            if (!IsFocused || _isExitingFocus || player == null) return false;
            if (_focusedPlayer != null && ReferenceEquals(player, _focusedPlayer)) return true;
            PlayerControllerB local = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            return local != null && ReferenceEquals(player, local);
        }

        internal static void ApplyFocusInputLock(PlayerControllerB player)
        {
            if (player == null) return;
            player.disableLookInput = true;
            player.disableMoveInput = true;
            player.disableInteract = true;
        }

        private static void EnforceFocusInputLock()
        {
            if (_isExitingFocus) return;
            PlayerControllerB player = _focusedPlayer != null
                ? _focusedPlayer
                : (GameNetworkManager.Instance != null ? GameNetworkManager.Instance.localPlayerController : null);
            if (!ShouldSuppressPlayerInput(player)) return;
            ApplyFocusInputLock(player);
        }

        private static bool HasFocusCleanupState()
        {
            return IsFocused
                || _focusedPlayer != null
                || _physicalFocusViewActive
                || _focusViewAnimating
                || _focusViewExitPending
                || _stationPlayerPoseLockActive
                // Pose settle owns the player before IsFocused flips, so an
                // exit that lands mid-settle still has state to unwind.
                || _stationPoseSettleActive
                || _focusHudDimActive
                || _focusHiddenLocalRenderers.Count > 0
                || _focusForcedLocalRenderers.Count > 0;
        }

        /// <summary>
        /// Terminal / quick menu / chat entry own the input flags legitimately; they
        /// suppress both the self-heal and the exit-time stash replay.
        /// </summary>
        private static bool HasBlockingUiInputContext(PlayerControllerB player)
        {
            if (player == null) return false;
            if (player.inTerminalMenu) return true;
            if (player.quickMenuManager != null && player.quickMenuManager.isMenuOpen) return true;
            return player.isTypingChat;
        }

        /// <summary>
        /// Someone other than the focus lock can explain an asserted input flag:
        /// a live vanilla special-animation context, the seated mainframe session,
        /// or death.
        /// Gates the relaxed one-flag self-heal branch and the exit-time
        /// "is the captured owner still live" test; the all-three-flag branch is
        /// NOT gated on this.
        /// </summary>
        private static bool HasOtherInputLockOwner(PlayerControllerB player)
        {
            if (player == null) return false;
            if (player.isPlayerDead) return true;
            if (player.inSpecialInteractAnimation || player.enteringSpecialAnimation) return true;
            if (player.isClimbingLadder || player.inShockingMinigame || player.inVehicleAnimation) return true;
            if (player.inAnimationWithEnemy != null) return true;
            if (player.inSpecialMenu) return true;
            if (MainframeInteractionSession.IsAnyLocalSessionActive) return true;
            return false;
        }

        private static bool LooksLikeStaleFocusInputLock(PlayerControllerB player)
        {
            if (player == null) return false;
            return CctvFocusInputLockPolicy.LooksLikeStaleLock(
                player.disableLookInput,
                player.disableMoveInput,
                player.disableInteract,
                HasBlockingUiInputContext(player),
                HasOtherInputLockOwner(player));
        }

        private static void ClearResidualFocusAnimation(PlayerControllerB player, string reason)
        {
            if (player == null) return;
            if (player.inTerminalMenu) return;
            if (player.quickMenuManager != null && player.quickMenuManager.isMenuOpen) return;
            if (player.isTypingChat) return;
            if (!player.inSpecialInteractAnimation && !player.enteringSpecialAnimation) return;

            SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] MonitorFocus clearing residual special-animation state ({reason}).");
            try
            {
                player.UpdateSpecialAnimationValue(false, 0);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] MonitorFocus special-animation reset failed ({reason}): {ex.Message}");
            }

            player.inSpecialInteractAnimation = false;
            player.enteringSpecialAnimation = false;
        }

        private static void RecoverStaleFocusInputLock(PlayerControllerB player, string reason)
        {
            if (!LooksLikeStaleFocusInputLock(player)) return;
            SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] MonitorFocus recovered stale local-player input flags ({reason}).");
            ClearResidualFocusAnimation(player, reason);
            player.disableLookInput = false;
            player.disableMoveInput = false;
            player.disableInteract = false;
        }

        /// <summary>
        /// Lifecycle-boundary self-heal for a stuck local input lock.
        /// ForceExit's early-return branches are reached exactly when MonitorFocus
        /// owns no live session state, so nothing found here belongs to an in-flight
        /// focus session — only to one that already ended badly. RecoverStaleFocusInputLock
        /// is the guard that keeps this off legitimate non-CCTV state: it fires when
        /// look+move+interact are ALL asserted while no terminal, quick menu, or
        /// chat entry explains them, and ClearResidualFocusAnimation runs only from
        /// inside that guard. A second branch handles a PARTIAL leak (one or
        /// two flags), which additionally requires that no other owner can explain
        /// it — see HasOtherInputLockOwner. A non-CCTV special animation (ladder
        /// climb, teleporter beam) is therefore still left untouched, and the
        /// animation state is never cleared on its own here. Safe when the local
        /// player never entered focus: the flags are simply not set and nothing runs.
        /// Logged once per (operation:reason) like the ObstructorMask boundary logs.
        /// </summary>
        private static void RecoverStaleFocusInputLockAtBoundary(string reason)
        {
            PlayerControllerB local = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            bool stale = LooksLikeStaleFocusInputLock(local);
            bool residualAnimation = stale &&
                (local.inSpecialInteractAnimation || local.enteringSpecialAnimation);
            if (stale)
                RecoverStaleFocusInputLock(local, reason);

            if (!_boundaryInputRecoveryLogs.Add(reason))
                return;

            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV][FocusInputRecovery] boundary={reason} frame={Time.frameCount} " +
                $"player={local != null} clearedInputLock={stale} clearedAnimation={residualAnimation}.");
        }

        private static void RestoreFocusInputState()
        {
            PlayerControllerB stashedPlayer = _focusedPlayer;
            if (stashedPlayer != null)
            {
                ClearResidualFocusAnimation(stashedPlayer, "exit-focus-stashed");
                // Replay a captured `true` only while its owner is still
                // live. ClearResidualFocusAnimation above has already dropped OUR
                // seated special-animation flags, so anything still asserting here
                // belongs to someone else. Without this test a stash captured
                // during a transient IsInSpecialAnimationClientRpc collision
                // re-asserts a lock nobody owns. A captured `false` is
                // unaffected, so the normal enter/leave case is unchanged.
                bool assertingContextLive = HasBlockingUiInputContext(stashedPlayer)
                    || HasOtherInputLockOwner(stashedPlayer);
                bool restoreLook = CctvFocusInputLockPolicy.ShouldRestorePriorLock(_priorDisableLook, assertingContextLive);
                bool restoreMove = CctvFocusInputLockPolicy.ShouldRestorePriorLock(_priorDisableMove, assertingContextLive);
                bool restoreInteract = CctvFocusInputLockPolicy.ShouldRestorePriorLock(_priorDisableInteract, assertingContextLive);
                if (!assertingContextLive && (_priorDisableLook || _priorDisableMove || _priorDisableInteract))
                {
                    SurveillanceBootstrap.Log?.LogWarning(
                        "[LethalCCTV][FocusInputRecovery] dropped stale pre-focus input stash " +
                        $"(look={_priorDisableLook} move={_priorDisableMove} interact={_priorDisableInteract}): " +
                        "the asserting owner released during the focus session.");
                }
                stashedPlayer.disableLookInput = restoreLook;
                stashedPlayer.disableMoveInput = restoreMove;
                stashedPlayer.disableInteract = restoreInteract;
            }

            PlayerControllerB local = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (local != null && !ReferenceEquals(local, stashedPlayer))
            {
                RecoverStaleFocusInputLock(local, "exit-focus-local");
            }

            _focusedPlayer = null;
            _priorDisableLook = false;
            _priorDisableMove = false;
            _priorDisableInteract = false;
        }

        // Signature matches the InteractTrigger.onInteract wiring
        // (InteractEvent : UnityEvent<PlayerControllerB>); the caller passes the local
        // player and it is ignored: GameNetworkManager is read instead so a networked
        // interactor cannot use a remote client's state.
        internal static void EnterFocus(PlayerControllerB requestedPlayer)
        {
            // The per-phase stamps and the phases line exist only for the
            // Performance Timing Logging Info; with it off nothing is stamped or formatted.
            // EntryPerfMark below still feeds the entry-frame bucket probe.
            bool enterPerfTiming = SurveillanceBootstrap.PerformanceTimingEnabled;
            long enterPerfStart = enterPerfTiming ? System.Diagnostics.Stopwatch.GetTimestamp() : 0L;
            long enterPerfPrev = enterPerfStart;
            System.Text.StringBuilder enterPerfPhases = enterPerfTiming ? new System.Text.StringBuilder(256) : null;
            void MarkEnterPhase(string phaseName)
            {
                if (enterPerfPhases != null)
                {
                    long now = System.Diagnostics.Stopwatch.GetTimestamp();
                    double ms = (now - enterPerfPrev) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    enterPerfPrev = now;
                    enterPerfPhases.Append(phaseName).Append('=').Append(ms.ToString("F1")).Append("ms ");
                }
                // Same phases also feed the per-entry TickFrame bucket line
                // so one log line accounts for the whole entry tick.
                EntryPerfMark("Enter." + phaseName);
            }
            if (!TryEnterFocusPreflight(
                    allowPoseSettleOwner: true,
                    out PlayerControllerB lp,
                    out _))
                return;

            InitializeFeedSelection();
            _stationCameraControlActive = false;
            _stationCameraControlEnablePending = false;
            _stationCameraControlEnableAt = 0f;
            _stationCameraRenderBoostUntil = 0f;
            _stationRadarLookBlend = 0f;
            _stationRadarLookSuppressedUntil = 0f;
            _stationFocusAnchorForcedUntil = 0f;
            _radarLookEventState = false;
            if (Time.unscaledTime >= _nextRadarInsetRefreshTime)
            {
                _nextRadarInsetRefreshTime = Time.unscaledTime + RADAR_INSET_REFRESH_INTERVAL;
                if (RadarOverlay.ResolveMapTexture() != null)
                    RadarOverlay.GetActiveInteriorFloorLabel();
            }
            MarkEnterPhase("radar-inset");
            VanillaFonts.TryGetHud3270Sdf(out _);
            MarkEnterPhase("overlay-fonts");
            UpdateActiveSlotLabel(ActiveSlot);
            MarkEnterPhase("overlay-prep");
            QuadMonitor.SetPhysicalDisplayBlanked(false);
            MarkEnterPhase("overlay-layer+activate");
            QuadMonitor.SetFocusScreenTexture(null, false);
            MarkEnterPhase("display");

            // Look-suppression stash. Capture BEFORE we set true so the restore
            // path can replay the player's pre-focus state faithfully — vanilla
            // may own a true here via inSpecialAnimation; restoring to that
            // captured value (rather than unconditional false) keeps us out of
            // vanilla's way.
            _focusedPlayer = lp;
            _priorDisableLook = lp.disableLookInput;
            _priorDisableMove = lp.disableMoveInput;
            _priorDisableInteract = lp.disableInteract;
            lp.disableLookInput = true;
            lp.disableMoveInput = true;
            lp.disableInteract = true;
            // The anchor auto-aim depends on StartOfRound UI that may not have been
            // ready at station-spawn time; force one attempt now so the enter
            // animation targets the monitor-derived pose, not the hand-tuned one.
            CCTVOperatorStation.EnsureFocusAnchorAimed(force: true);
            MarkEnterPhase("focus-anchor-aim");
            CCTVOperatorStation.EnsureRadarAnchorAimed(force: true);
            MarkEnterPhase("radar-anchor-aim");
            // The monitor stays vanilla until the enter animation's hand
            // actually presses the red button; TickFrame completes the flip.
            ScheduleStationFeedFlip();
            MarkEnterPhase("anchors+lock");

            // ORDER REMAINS INTENTIONAL: the pre-focus settle has already held
            // the exact canonical root/camera pose for a full frame, so the view
            // path captures that real pose first. Tracking then consumes the
            // settle-start snapshot before applying the existing seated pose lock.
            BeginPhysicalFocusView(lp);
            MarkEnterPhase("BeginPhysicalFocusView.rest");
            if (SurveillanceBootstrap.PerformanceTimingEnabled &&
                _stationPoseSettleTransferToFocus && ReferenceEquals(_stationPoseSettlePlayer, lp))
            {
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][PoseSettle] captured head={FormatDebugVector(_priorFocusCameraWorldPosition)}.");
            }
            BeginStationPlayerPoseTracking(lp);
            MarkEnterPhase("BeginStationPlayerPoseTracking");
            ApplyStationFocusRenderBudget(lp.gameplayCamera);
            MarkEnterPhase("ApplyStationFocusRenderBudget");
            ApplyFocusHudDimming(force: true);
            MarkEnterPhase("hud-dim#1.rest");
            EnsureProvidedFocusAudioLoading();
            MarkEnterPhase("focus-audio-load");

            // Cursor LOCKED: mouselook drives the active
            // pane, so the cursor must not escape the window.
            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;

            IsFocused = true;
            _focusEnteredFrame = Time.frameCount;
            _focusEnteredAt = Time.unscaledTime;
            OpenBodyCamsCompat.SetFocusRenderingActive(IsBodycamFeedActive);
            CctvTargetCache.Invalidate();
            // Replicate the fresh slot (reset to 0 above) so observers pick up
            // the right facility camera as soon as the operator claim lands.
            CCTVMonitorFeedSync.NotifyLocalActiveSlotChanged(ActiveSlot);
            // The vanilla station defers the CCTV-mode flip to the scheduled
            // press-contact event (ScheduleStationFeedFlip above).
            MarkEnterPhase("cctv-mode-activate");
            _chairEventActive = true;
            CctvChairEventTimer.Begin();
            CCTVStationEvents.RaiseChairEntered(lp);
            CctvChairEventTimer.End();
            MarkEnterPhase("chair-event");
            CctvChairEventTimer.Report();
            // Single-feed station: the operator drives the active camera the
            // moment they sit down; E stands up, same as ESC.
            ScheduleStationCameraControlActivation();
            BoostStationCameraRenderCadence(0.35f);
            MarkEnterPhase("render-cadence+boot-sfx");
            StartFocusMachineLoop();
            MarkEnterPhase("StartFocusMachineLoop");
            LogFocusRenderDiagnostics();
            MarkEnterPhase("LogFocusRenderDiagnostics");
            CCTVWalkieTalkieBridge.EnterFocus(lp);
            MarkEnterPhase("walkie-bridge");
            PaneHighlight.SetActive(ActiveSlot);
            MarkEnterPhase("pane-layout");
            ApplyPhysicalFocusView();
            SyncCameraAudioProxy();
            MarkEnterPhase("focus-view+audio+reticle");
            ApplyFocusHudDimming(force: true);
            MarkEnterPhase("hud-dim#2.rest");

            // Rising-edge wake so the feed opens with fresh content even when the
            // player entered focus while not looking at the wall mesh (which means the
            // throttle's visibility gate was holding the cameras idle). The throttle
            // wakes the bound camera on its next Update; no manual render happens here.
            QuadCameraAssignment.RequestWakeAllSlots();
            MarkEnterPhase("RequestWakeAllSlots");
            MarkEnterPhase("wake-render");
            if (enterPerfPhases != null)
            {
                double enterTotalMs = (System.Diagnostics.Stopwatch.GetTimestamp() - enterPerfStart)
                    * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][EnterPerf] EnterFocus frame {Time.frameCount}: total={enterTotalMs:F1}ms | {enterPerfPhases}");
                _enterPerfLogPending = true;
                _enterPerfFrame = Time.frameCount;
            }
        }

        /// <summary>
        /// True between EnterFocus and the enter animation's press contact.
        /// CCTVMonitorFeedSync consults this so a claim broadcast cannot flip
        /// the local display before the hand reaches the button.
        /// </summary>
        internal static bool IsStationFeedFlipPending => _stationFeedFlipPending;

        private static void ScheduleStationFeedFlip()
        {
            _stationFeedFlipPending = true;
            _stationFeedFlipAt = Time.unscaledTime + STATION_FOCUS_ENTER_FEED_FLIP_DELAY;
        }

        private static void TickPendingStationFeedFlip()
        {
            if (!_stationFeedFlipPending) return;
            // A slow render frame must not let the wall-clock fallback beat the
            // camera/hand presentation clock to the physical press.
            if (Y4NGZPlayerAnimationBridge.IsLocalInteractionsApiSessionActive && EnterPresentationClockSeconds >= 0f) return;
            if (Time.unscaledTime < _stationFeedFlipAt) return;
            CompleteStationFeedFlip(playFeedback: true);
        }

        /// <summary>
        /// Fired at the exact frame the finger meets the button, from
        /// OperatorAnimSession.ApplyEntryButtonContact (hand pose past press contact)
        /// and TickInteractionsApiSession (enter presentation clock past press contact),
        /// so cap depress + SFX + feed flip land on visual contact instead of a
        /// wall-clock guess. No-op if the flip already completed
        /// (the STATION_FOCUS_ENTER_FEED_FLIP_DELAY timer is the fallback).
        /// </summary>
        internal static void CompleteStationFeedFlipAtPressContact()
        {
            if (!_stationFeedFlipPending) return;
            CompleteStationFeedFlip(playFeedback: true);
        }

        private static void CompleteStationFeedFlip(bool playFeedback)
        {
            if (!_stationFeedFlipPending) return;
            _stationFeedFlipPending = false;
            _stationFeedFlipAt = 0f;
            if (!CCTVMonitorFeedSync.IsFeedCctv)
                return;
            CCTVMonitorFeedSync.EnsureMapScreenPoweredOnForCctv();
            CCTVVanillaMonitorDisplay.SetCctvModeActive(true, announce: false);
            CCTVVanillaMonitorDisplay.PrimeMonitorOwnershipNow(renderNow: true);
            if (playFeedback)
            {
                // Press contact: depress the physical access button cap in sync
                // with the enter animation's hand press (bezel SFX fallback when
                // the external button isn't alive).
                if (CCTVAccessButton.IsAvailable)
                    CCTVAccessButton.PlayPressAnimation();
                else
                    CCTVVanillaMonitorButtons.PlayRedButtonPressSfx();
                PlayBootSfx();
            }
        }

        internal static void ExitFocus()
        {
            CctvDeviceCommandLine.Close(clearStatus: true);
            if (!HasFocusCleanupState()) return;
            if (_focusViewExitPending) return;
            DisableStationCameraControl();
            // Build the exit glide while the station pose lock still holds. The
            // stand-up event can end the anim session synchronously (a failed API
            // exit begin, a double exit), so the glide is built before that teardown.
            bool exitAnimationStarted = BeginPhysicalFocusExitAnimation();
            CCTVStationEvents.RaiseActionButtonPressed("stand-up");
            if (exitAnimationStarted) return;

            CompleteExitFocusCleanup();
        }

        private static void CompleteExitFocusCleanup()
        {
            CctvDeviceCommandLine.Close(clearStatus: true);
            if (!HasFocusCleanupState()) return;

            // An exit before press contact still lands on the synced feed state
            // (the claim already flipped it to CCTV); complete silently.
            CompleteStationFeedFlip(playFeedback: false);

            // Capture before RestoreFocusInputState nulls the stash; the exit event
            // fires at the bottom of the cleanup with the same player we seated.
            PlayerControllerB exitingPlayer = _focusedPlayer;

            _isExitingFocus = true;
            try
            {

            // Restore look-suppression FIRST, before any other state mutation,
            // and only via the stashed reference (NOT a fresh
            // GameNetworkManager.Instance.localPlayerController lookup — the
            // player object may have been swapped on death/respawn between
            // EnterFocus and ExitFocus, and we want to undo on the EXACT
            // object we modified). Null the reference immediately after
            // restore so a second ExitFocus call cannot write a stale value
            // — protects the multiplayer-respawn case where the local player
            // controller identity can change underneath us.
            RestoreFocusInputState();
            RestoreFocusHudDimming();
            EndPhysicalFocusView();
            ScheduleExitPostureDiagnostic(exitingPlayer);

            RestoreAudioListenerToPlayer();
            CCTVWalkieTalkieBridge.ExitFocus();
            StopFocusMachineLoop();

            QuadMonitor.SetFocusScreenTexture(null, false);
            QuadMonitor.SetPhysicalDisplayBlanked(QuadCameraAssignment.TotalCameraCount == 0);
            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
            PaneHighlight.ClearAll();
            HideCameraScanOverlay();
            _stationCameraControlActive = false;
            _stationCameraControlEnablePending = false;
            _stationCameraControlEnableAt = 0f;
            _stationZoom = default;
            _zoomBindingsChanged = false;
            _stationRadarLookBlend = 0f;
            _stationRadarLookSuppressedUntil = 0f;
            _stationFocusAnchorForcedUntil = 0f;
            if (_radarLookEventState)
            {
                _radarLookEventState = false;
                CCTVStationEvents.RaiseRadarViewChanged(false);
            }
            OpenBodyCamsCompat.SetFocusRenderingActive(false);
            _activeFeedKind = SurveillanceFeedKind.Facility;
            _activeBodycamPlayerSlot = -1;
            RadarFloorTabs.ClearOverride();
            CCTVVanillaMonitorDisplay.NotifyActiveFeedChanged();
            }
            finally
            {
                // Camera handback must be unconditional at the exit boundary:
                // if anything above threw before EndPhysicalFocusView ran, the
                // player would otherwise be left with a hijacked camera and no
                // pose restore while IsFocused already reads false.
                if (_physicalFocusViewActive)
                {
                    try { EndPhysicalFocusView(); }
                    catch (Exception ex)
                    {
                        SurveillanceBootstrap.Log?.LogWarning(
                            $"[LethalCCTV] EndPhysicalFocusView failed during exit cleanup fallback: {ex.Message}");
                    }
                }
                IsFocused = false;
                _isExitingFocus = false;
                ClearEntryStandingShoulderRelation();
                if (_chairEventActive)
                {
                    _chairEventActive = false;
                    CCTVStationEvents.RaiseChairExited(exitingPlayer);
                }
            }
        }

        /// <summary>
        /// Single chokepoint for "the world changed under us, get out of focus."
        /// Called from SurveillanceBootstrap.OnCamerasReady (dungeon regen — destroys the
        /// CCTVCamera GOs we may be panning) and from FocusMouselook.Tick
        /// (local player death — stops the suppressed-look state from
        /// surviving respawn). Routes through ExitFocus so cursor + the
        /// disableLookInput stash-restore both run.
        /// </summary>
        internal static void ForceExit(string reason)
        {
            if (_stationPoseSettleActive)
                AbortEntryPoseSettle(reason);

            if (!HasFocusCleanupState())
            {
                RestoreLocalPlayerObstructors("force-exit-no-cleanup:" + reason);
                EndStationPlayerPoseTracking();
                RecoverStaleFocusInputLockAtBoundary("force-exit-no-cleanup:" + reason);
                return;
            }
            SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] MonitorFocus.ForceExit: reason={reason}");
            _focusViewAnimating = false;
            _focusViewExitPending = false;
            _focusViewAnimationDelayUntil = 0f;
            CompleteExitFocusCleanup();
        }

        private static void OnExitFocusPerformed(InputAction.CallbackContext context)
        {
            if (IsFocused)
            {
                bool isEscape = context.action == _inputActions?.ExitFocusKeyEscape;
                // Pressing [E] on the access button sets IsFocused=true during Interact_performed;
                // ignore the same key-down reaching ExitFocusKey ([E]) on the entry frame/debounce window.
                if (!isEscape &&
                    (Time.frameCount <= _focusEnteredFrame + 1 ||
                     Time.unscaledTime < _focusEnteredAt + 0.25f))
                {
                    return;
                }
                if (CctvDeviceCommandLine.ConsumesInput)
                {
                    WasActiveThisFrame = true;
                    _wasActiveSetFrame = Time.frameCount;
                    if (isEscape) CctvDeviceCommandLine.Close();
                    return;
                }
                // Latch BEFORE ExitFocus mutates IsFocused — order-independent of when
                // vanilla's OpenMenu_performed handler fires on the same frame.
                WasActiveThisFrame = true;
                _wasActiveSetFrame = Time.frameCount;
                ExitFocus();
            }
        }
    }
}
