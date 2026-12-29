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
using UnityEngine.InputSystem.Controls;
using UnityEngine.Networking;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class MonitorFocus
    {
        /// <summary>
        /// Hold state of the rebindable push-to-talk action, for overlay hosts that live
        /// outside station focus and therefore never see the performed/canceled callbacks below.
        /// It answers from the action alone, disabled included: a disabled action reports
        /// not-pressed. With no action (before MonitorFocus initializes, after Shutdown, or when
        /// InputUtils cannot load the bindings) nothing is held and no key is read. The mainframe
        /// terminal's Intercom page also reads the bound keyboard controls through
        /// <see cref="IsWalkiePushToTalkKeyDown"/>, so its hold lasts through disabled-action frames.
        /// </summary>
        internal static bool IsWalkiePushToTalkHeld()
        {
            InputAction action = GetFocusAction(FocusAction.WalkiePushToTalk);
            return action != null && action.IsPressed();
        }

        /// <summary>Whether a keyboard key bound to the push-to-talk action is physically
        /// down, read from the device so it holds through frames where the action is disabled. A
        /// composite's modifier part alone (Shift of Shift+V) is not the talk key. With no action
        /// (before initialization, after Shutdown, or without loadable bindings) no key is read.</summary>
        internal static bool IsWalkiePushToTalkKeyDown()
        {
            InputAction action = GetFocusAction(FocusAction.WalkiePushToTalk);
            if (action == null)
                return false;

            var controls = action.controls;
            var bindings = action.bindings;
            for (int i = 0; i < controls.Count; i++)
            {
                if (!(controls[i] is ButtonControl key) || !(key.device is Keyboard) || !key.isPressed)
                    continue;
                int index = action.GetBindingIndexForControl(key);
                if (index >= 0)
                {
                    var binding = bindings[index];
                    if (binding.isPartOfComposite && binding.name != null &&
                        binding.name.StartsWith("modifier", StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                return true;
            }
            return false;
        }

        // Every seat key asks this first: letters typed in the chat or in the device command line are not commands.
        private static bool TypingHoldsKeys => CctvDeviceCommandLine.ConsumesInput || ChatHoldsKeys;

        private static bool ChatHoldsKeys =>
            CctvSeatKeyPolicy.ChatHoldsKeys(IsOperatorTyping, Time.frameCount, _chatTypedFrame);

        private static bool IsOperatorTyping => _focusedPlayer != null && _focusedPlayer.isTypingChat;

        private static void OnCycleActivePrevPerformed(InputAction.CallbackContext _)
        {
            HandleNavigationKey(OperatorNavKey.Left);
        }

        private static void OnCameraPreCull(Camera camera)
        {
            if (!IsFocused || _isExitingFocus || _focusViewExitPending || _focusViewAnimating)
                return;
            if (_physicalFocusCamera == null || _physicalFocusCameraTransform == null)
                return;
            if (camera != _physicalFocusCamera)
                return;

            ApplyStationPhysicalFocusView();
        }

        private static void OnCycleActiveNextPerformed(InputAction.CallbackContext _)
        {
            HandleNavigationKey(OperatorNavKey.Right);
        }

        private static void OnPagePrevPerformed(InputAction.CallbackContext _)
        {
            HandleNavigationKey(OperatorNavKey.Up);
        }

        private static void OnPageNextPerformed(InputAction.CallbackContext _)
        {
            HandleNavigationKey(OperatorNavKey.Down);
        }

        private static void OnPageUpKeyPerformed(InputAction.CallbackContext _)
        {
            HandleNavigationKey(OperatorNavKey.PageUp);
        }

        private static void OnPageDownKeyPerformed(InputAction.CallbackContext _)
        {
            HandleNavigationKey(OperatorNavKey.PageDown);
        }

        private static void OnRadarZoomPresetPerformed(InputAction.CallbackContext _)
        {
            if (!IsFocused || TypingHoldsKeys || !IsStationCameraControlActive) return;
            VanillaRadarFeed.CycleZoomPreset();
            PlayInteractSfx();
        }

        private static void OnPingMarkerPerformed(InputAction.CallbackContext _)
        {
            if (!IsFocused || TypingHoldsKeys) return;
            if (IsLocalRadarOperator && IsStationRadarLookHeld())
            {
                AcceptRadarCamera();
                return;
            }
            ResetStationRadarLookView();
            PlayInteractSfx();
            if (IsFacilityFeedActive && CctvDeviceCommandLine.TryOpen(GetActiveCamera())) return;
            if (TryTriggerCameraContextAction()) return;
            TriggerCameraPing();
        }

        private static void OnWalkiePushToTalkPerformed(InputAction.CallbackContext _)
        {
            if (!IsFocused || TypingHoldsKeys) return;
            if (SurveillanceBootstrap.Config != null && !SurveillanceBootstrap.Config.AllowWalkieTalkie.Value)
            {
                return;
            }
            CCTVWalkieTalkieBridge.SetLocalSpeaking(true);
        }

        private static void OnWalkiePushToTalkCanceled(InputAction.CallbackContext _)
        {
            // The terminal arbitrates its pointer and keyboard holds together. Station-owned
            // speech still releases unconditionally.
            if (!MainframeTerminalPages.TryReleaseIntercomKey())
                CCTVWalkieTalkieBridge.SetLocalSpeaking(false);
        }

        private static void HandleNavigationKey(OperatorNavKey key)
        {
            if (!IsFocused || IsFocusExitInProgress || TypingHoldsKeys) return;
            bool radar = IsLocalRadarOperator && IsStationRadarLookHeld();
            int step = OperatorRadarNavigation.Step(key, radar);
            if (step == 0) return;
            if (!radar)
                NavigateSingleCamera(step);
            else if (RadarTargetSync.Refresh(_focusedPlayer, step))
                PlayInteractSfx();
        }

        private static void AcceptRadarCamera()
        {
            // Recheck the exact advertised feed. A moving target or changing roster
            // must never turn a stale click into an unrelated camera switch.
            int index = RadarCameraSuggestion.Confirm(out var player);
            if (index < 0) return;
            GetNormalFeedCount(out int bodycams, out int cameras);
            int global = SurveillanceFeedOrder.ToGlobalIndex(
                SurveillanceFeedKind.Facility, index, bodycams, cameras);
            if (global >= 0)
                SelectNormalFeed(global, true, RadarCameraSuggestion.Suggested, player);
        }

        private static bool _radarTargetSyncActive;

        private static bool IsLocalRadarOperator =>
            IsFocused && !IsFocusExitInProgress && _focusedPlayer != null
            && GameNetworkManager.Instance != null
            && ReferenceEquals(_focusedPlayer, GameNetworkManager.Instance.localPlayerController);

        private static void OnRadarSyncChairEntered(PlayerControllerB player)
        {
            TickRadarTargetSync();
        }

        private static void OnRadarSyncChairExited(PlayerControllerB player)
        {
            _radarTargetSyncActive = false;
            RadarTargetSync.Reset();
        }

        private static void TickRadarTargetSync()
        {
            if (!IsLocalRadarOperator)
            {
                if (_radarTargetSyncActive) OnRadarSyncChairExited(null);
                return;
            }
            _radarTargetSyncActive = true;
            RadarTargetSync.Refresh(_focusedPlayer);
            if (CctvFeedFraming.Camera != null)
                CctvFeedFraming.Validate(GetActiveCamera(), VanillaRadarFeed.FollowedPlayer,
                    CCTVMonitorFeedSync.IsLocalOperator && CCTVMonitorFeedSync.IsFeedCctv);
            RadarCameraSuggestion.Tick();
        }

        private static int GetNormalFeedCount(out int bodycamCount, out int facilityCount)
        {
            bodycamCount = OpenBodyCamsCompat.PlayerFeedCount;
            facilityCount = QuadCameraAssignment.TotalPages;
            return SurveillanceFeedOrder.TotalCount(bodycamCount, facilityCount);
        }

        private static int GetCurrentNormalFeedIndex(int bodycamCount, int facilityCount)
        {
            if (IsBodycamFeedActive)
            {
                int bodycamIndex = ActiveBodycamFeedIndex;
                return SurveillanceFeedOrder.ToGlobalIndex(
                    SurveillanceFeedKind.Bodycam,
                    bodycamIndex,
                    bodycamCount,
                    facilityCount);
            }

            if (IsFacilityFeedActive)
            {
                return SurveillanceFeedOrder.ToGlobalIndex(
                    SurveillanceFeedKind.Facility,
                    QuadCameraAssignment.CurrentPage,
                    bodycamCount,
                    facilityCount);
            }

            return -1;
        }

        private static void InitializeFeedSelection()
        {
            CctvFeedFraming.Clear();
            ActiveSlot = 0;
            _activeFeedKind = SurveillanceFeedKind.Facility;
            _activeBodycamPlayerSlot = -1;

            OpenBodyCamsCompat.Tick();
            int bodycamCount = OpenBodyCamsCompat.PlayerFeedCount;
            if (bodycamCount > 0
                && OpenBodyCamsCompat.TryGetPlayerAtFeedIndex(0, out _)
                && OpenBodyCamsCompat.TryGetPlayerSlotAtFeedIndex(0, out int playerSlot))
            {
                _activeFeedKind = SurveillanceFeedKind.Bodycam;
                _activeBodycamPlayerSlot = playerSlot;
                CCTVVanillaMonitorDisplay.NotifyActiveFeedChanged();
                return;
            }

            CCTVVanillaMonitorDisplay.NotifyActiveFeedChanged();
        }

        private static void EnsureActiveFeedAvailable()
        {
            int normalCount = GetNormalFeedCount(out int bodycamCount, out int facilityCount);
            if (IsBodycamFeedActive
                && OpenBodyCamsCompat.TryGetPlayerAtFeedIndex(ActiveBodycamFeedIndex, out _))
                return;
            if (IsFacilityFeedActive && facilityCount > 0)
                return;

            if (normalCount > 0)
            {
                SelectNormalFeed(0, playFeedback: false);
                return;
            }

            CCTVVanillaMonitorDisplay.NotifyActiveFeedChanged();
        }

        private static bool SelectNormalFeed(
            int globalIndex, bool playFeedback, CCTVCamera confirmed = null, PlayerControllerB playerToFrame = null)
        {
            GetNormalFeedCount(out int bodycamCount, out int facilityCount);
            if (!SurveillanceFeedOrder.TryResolve(
                    globalIndex,
                    bodycamCount,
                    facilityCount,
                    out SurveillanceFeedAddress address))
            {
                return false;
            }

            int previousGlobal = GetCurrentNormalFeedIndex(bodycamCount, facilityCount);
            ActiveSlot = 0;

            if (address.Kind == SurveillanceFeedKind.Bodycam)
            {
                if (!OpenBodyCamsCompat.TryGetPlayerAtFeedIndex(address.LocalIndex, out PlayerControllerB player)
                    || !OpenBodyCamsCompat.TryGetPlayerSlotAtFeedIndex(address.LocalIndex, out int playerSlot))
                    return false;
                _activeFeedKind = SurveillanceFeedKind.Bodycam;
                _activeBodycamPlayerSlot = playerSlot;
            }
            else
            {
                _activeFeedKind = SurveillanceFeedKind.Facility;
                _activeBodycamPlayerSlot = -1;
                QuadCameraAssignment.GoToPage(address.LocalIndex);
            }

            CctvFeedFraming.Clear();
            OpenBodyCamsCompat.SetFocusRenderingActive(IsBodycamFeedActive);
            if (confirmed != null && GetActiveCamera() == confirmed && playerToFrame != null)
            {
                CctvCameraSweepMotor.NotifyManualControl(confirmed);
                RadarCameraSuggestion.Frame(confirmed, playerToFrame);
            }
            PublishLocalFeedSelection(forceSelection: confirmed != null);
            CCTVVanillaMonitorDisplay.NotifyActiveFeedChanged();
            HideCameraScanOverlay();
            PaneHighlight.SetActive(ActiveSlot);
            BoostStationCameraRenderCadence(0.25f);

            bool changed = previousGlobal != globalIndex;
            if (IsFocused && playFeedback && changed)
            {
                PlayPageSfx();
                CCTVStationEvents.RaiseCameraSelected(ActiveSlot);
            }
            if (IsFacilityFeedActive)
                QuadCameraAssignment.RequestWakeAllSlots();
            return true;
        }

        private static void NavigateSingleCamera(int delta)
        {
            // Every list key (arrows and PageUp/PageDown) browses the unified roster when the
            // radar is not focused; feed changes never release the physical radar glance.

            int normalCount = GetNormalFeedCount(out int bodycamCount, out int facilityCount);
            if (normalCount <= 0)
                return;

            int current = GetCurrentNormalFeedIndex(bodycamCount, facilityCount);
            if (current < 0)
                current = 0;
            int requested = OperatorRadarNavigation.StepIndex(current, delta, normalCount);

            SelectNormalFeed(requested, playFeedback: true);
        }

        private static string GetActiveFeedLabel()
        {
            if (IsBodycamFeedActive
                && OpenBodyCamsCompat.TryGetPlayerName(ActiveBodycamFeedIndex, out string playerName))
                return playerName;
            CCTVCamera active = GetActiveCamera();
            return active != null ? active.ResolvedLabel : "NO CAMERA";
        }

        internal static string GetActiveFeedDisplayLabel()
        {
            return GetActiveFeedLabel();
        }

        internal static string GetActiveFeedPageLabel()
        {
            int normalCount = GetNormalFeedCount(out int bodycamCount, out int facilityCount);
            int total = normalCount;
            int current = GetCurrentNormalFeedIndex(bodycamCount, facilityCount);
            return total > 0 && current >= 0
                ? $"{current + 1:00}/{total:00}"
                : "00/00";
        }

        internal static void UpdateCameraLabel(int slot, string labelText, bool alignRight = false)
        {
            UpdateActiveSlotLabel(ActiveSlot);
        }

        internal static void UpdateActiveSlotLabel(int activeSlot)
        {
            if (IsBodycamFeedActive)
                OpenBodyCamsCompat.Tick();
            RadarOverlay.UpdateHighlights();
        }

        // The zoom rows' hold latches, and whether bound controls re-resolved since the rows were last read.
        private static StationZoomState _stationZoom;
        private static bool _zoomBindingsChanged;

        // A rebind re-resolves bound controls: a zoom row held across it waits for one release.
        private static void OnFocusBindingsChanged(object source, InputActionChange change)
        {
            if (change == InputActionChange.BoundControlsChanged && IsFocused)
                _zoomBindingsChanged = true;
        }

        private static void TickStationRadarZoomInput()
        {
            if (TypingHoldsKeys) return;
            if (!IsStationCameraControlActive)
                return;

            bool inPressed = IsZoomRowPressed(GetFocusAction(FocusAction.ZoomIn), out bool inWheel);
            bool outPressed = IsZoomRowPressed(GetFocusAction(FocusAction.ZoomOut), out bool outWheel);
            float steps = StationZoomInput.Steps(
                ref _stationZoom, inPressed, inWheel, outPressed, outWheel, _zoomBindingsChanged, Time.unscaledDeltaTime);
            _zoomBindingsChanged = false;
            if (steps == 0f)
                return;

            if (IsStationRadarLookHeld()) VanillaRadarFeed.AdjustZoom(steps);
            else if (IsFacilityFeedActive)
            {
                CCTVCamera camera = GetActiveCamera();
                if (camera?.Cam == null || camera.IsSecurityBroken || camera.IsDynamicFeed) return;
                CctvFeedFraming.Step(camera, steps);
                BoostStationCameraRenderCadence();
                TickLocalOperatorAimSync(forceFlush: false);
            }
        }

        internal static void ResetFeedSelectionForOrbit()
        {
            _activeFeedKind = SurveillanceFeedKind.Facility;
            _activeBodycamPlayerSlot = -1;
            ActiveSlot = 0;
            ClearZoomState();
        }

        internal static void ResetBodycamOnUnmannedExit()
        {
            if (_activeFeedKind != SurveillanceFeedKind.Bodycam)
                return;

            _activeFeedKind = SurveillanceFeedKind.Facility;
            _activeBodycamPlayerSlot = -1;
            OpenBodyCamsCompat.SetFocusRenderingActive(false);
            QuadCameraAssignment.RequestWakeAllSlots();
            CCTVVanillaMonitorDisplay.NotifyActiveFeedChanged();
        }

        internal static void PublishLocalFeedSelection(bool forceSelection = false)
        {
            if (!CCTVMonitorFeedSync.IsLocalOperator)
                return;

            if (IsBodycamFeedActive)
            {
                CCTVMonitorFeedSync.NotifyLocalFeedSelectionChanged(
                    ActiveSlot,
                    SurveillanceFeedKind.Bodycam,
                    _activeBodycamPlayerSlot,
                    yawOffsetDeg: 0f,
                    pitchOffsetDeg: 0f,
                    zoomFovDeg: 0f);
                return;
            }

            CCTVCamera active = GetActiveCamera();
            CctvFeedFraming.Apply(active);
            int cameraIndex = active != null ? active.CameraIndex : CCTVFeedStateMessage.UnsetTargetId;
            float yaw = active != null ? active.YawOffsetDeg : 0f;
            float pitch = active != null ? active.PitchOffsetDeg : 0f;
            float fov = active != null && active.Cam != null ? active.Cam.fieldOfView : 0f;
            CCTVMonitorFeedSync.NotifyLocalFeedSelectionChanged(
                ActiveSlot,
                SurveillanceFeedKind.Facility,
                cameraIndex,
                yaw,
                pitch,
                fov, forceSelection);
        }

        internal static void TickLocalOperatorAimSync(bool forceFlush)
        {
            // Both exit paths flush the wall before releasing the operator claim.
            if (forceFlush) CctvFeedFraming.ClearTake();
            if (!IsFocused || !IsFacilityFeedActive || !CCTVMonitorFeedSync.IsLocalOperator)
                return;

            CCTVCamera active = GetActiveCamera();
            if (active == null) active = QuadCameraAssignment.GetSignalLostCamera(ActiveSlot);
            if (active == null) return;
            CctvFeedFraming.Apply(active);
            float fov = active.Cam != null ? active.Cam.fieldOfView : 0f;
            CCTVMonitorFeedSync.TickLocalAimSend(
                active.CameraIndex,
                active.YawOffsetDeg,
                active.PitchOffsetDeg,
                fov,
                forceFlush);
        }

        internal static void ApplyRemoteObserverFeedState(
            SurveillanceFeedKind feedKind,
            int feedTargetId)
        {
            if (IsFocused)
                return;

            ActiveSlot = 0;
            if (feedKind == SurveillanceFeedKind.Bodycam && feedTargetId >= 0)
            {
                CctvFeedFraming.Clear();
                bool changed = _activeFeedKind != SurveillanceFeedKind.Bodycam ||
                    _activeBodycamPlayerSlot != feedTargetId;
                _activeFeedKind = SurveillanceFeedKind.Bodycam;
                _activeBodycamPlayerSlot = feedTargetId;
                OpenBodyCamsCompat.Tick();
                if (changed)
                    CCTVVanillaMonitorDisplay.NotifyActiveFeedChanged();
                return;
            }

            bool wasBodycam = _activeFeedKind != SurveillanceFeedKind.Facility;
            _activeFeedKind = SurveillanceFeedKind.Facility;
            _activeBodycamPlayerSlot = -1;

            bool pageChanged = false;
            if (CctvFeedFraming.Camera != null && CctvFeedFraming.Camera.CameraIndex != feedTargetId)
                CctvFeedFraming.Clear();
            if (feedTargetId != CCTVFeedStateMessage.UnsetTargetId)
            {
                IReadOnlyList<CCTVCamera> assigned = QuadCameraAssignment.AllAssignedCameras;
                if (assigned != null)
                {
                    for (int i = 0; i < assigned.Count; i++)
                    {
                        CCTVCamera candidate = assigned[i];
                        if (candidate != null && candidate.CameraIndex == feedTargetId)
                        {
                            if (QuadCameraAssignment.CurrentPage != i)
                            {
                                QuadCameraAssignment.GoToPage(i);
                                pageChanged = true;
                            }
                            break;
                        }
                    }
                }

                CCTVMonitorFeedSync.ApplyObserverLens(GetActiveCamera(), received: true, selection: true);
            }

            OpenBodyCamsCompat.SetFocusRenderingActive(false);
            if (wasBodycam || pageChanged)
            {
                QuadCameraAssignment.RequestWakeAllSlots();
                CCTVVanillaMonitorDisplay.NotifyActiveFeedChanged();
            }
        }

        // Whether the row reads pressed, and whether the control pressing it is a wheel direction.
        private static bool IsZoomRowPressed(InputAction action, out bool wheel)
        {
            wheel = false;
            if (action == null || !action.IsPressed())
                return false;
            InputControl control = action.activeControl;
            int index = control != null ? action.GetBindingIndexForControl(control) : -1;
            wheel = index >= 0 && StationZoomInput.IsWheelPath(action.bindings[index].effectivePath);
            return true;
        }
    }
}
