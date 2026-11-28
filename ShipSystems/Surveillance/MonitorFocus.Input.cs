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
        /// This answers from the action alone whenever it exists, disabled included: a disabled
        /// action reports not-pressed. The raw V fallback covers only the window where there is no
        /// action at all — before MonitorFocus initializes, or after Shutdown. The mainframe
        /// terminal's Intercom page also reads the bound keyboard controls through
        /// <see cref="IsWalkiePushToTalkKeyDown"/>, so its hold lasts through disabled-action frames.
        /// </summary>
        internal static bool IsWalkiePushToTalkHeld()
        {
            // The action lookup is isolated behind InputBindingsUnavailable so an
            // InputUtils too old to load LethalCCTVInputActions falls through to the raw-key
            // path instead of throwing a TypeLoadException into this caller's frame.
            if (!InputBindingsUnavailable)
            {
                InputAction action = TryGetWalkiePushToTalkAction();
                if (action != null)
                    return action.IsPressed();
            }

            Keyboard keyboard = Keyboard.current;
            return keyboard != null && keyboard.vKey.isPressed;
        }

        /// <summary>Whether a keyboard key bound to the push-to-talk action is physically
        /// down, read from the device so it holds through frames where the action is disabled. A
        /// rebound action never answers to V, and a composite's modifier part alone (Shift of
        /// Shift+V) is not the talk key; raw V only when there is no action at all.</summary>
        internal static bool IsWalkiePushToTalkKeyDown()
        {
            if (!InputBindingsUnavailable)
            {
                InputAction action = TryGetWalkiePushToTalkAction();
                if (action != null)
                {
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
            }

            Keyboard keyboard = Keyboard.current;
            return keyboard != null && keyboard.vKey.isPressed;
        }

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

        private static void OnPingMarkerPerformed(InputAction.CallbackContext _)
        {
            if (!IsFocused || CctvDeviceCommandLine.ConsumesInput) return;
            ResetStationRadarLookView();
            PlayInteractSfx();
            if (IsFacilityFeedActive && CctvDeviceCommandLine.TryOpen(GetActiveCamera())) return;
            if (TryTriggerCameraContextAction()) return;
            TriggerCameraPing();
        }

        private static void OnWalkiePushToTalkPerformed(InputAction.CallbackContext _)
        {
            if (!IsFocused || CctvDeviceCommandLine.ConsumesInput) return;
            if (SurveillanceBootstrap.Config != null && !SurveillanceBootstrap.Config.AllowWalkieTalkie.Value)
            {
                return;
            }
            CCTVWalkieTalkieBridge.SetLocalSpeaking(true);
            TickBodycamAudioFeedLabel();
        }

        private static void OnWalkiePushToTalkCanceled(InputAction.CallbackContext _)
        {
            // The terminal arbitrates its pointer and keyboard holds together. Station-owned
            // speech still releases unconditionally.
            if (!MainframeTerminalPages.TryReleaseIntercomKey())
                CCTVWalkieTalkieBridge.SetLocalSpeaking(false);
            TickBodycamAudioFeedLabel();
        }

        /// <summary>
        /// One entry for the four arrows and PageUp/PageDown. With the radar focused (Space
        /// held by the seated local operator) an arrow selects the nearest camera marker in its
        /// direction and PageUp/PageDown step the floor tab; otherwise every key steps the camera
        /// list. The routing table lives in <see cref="OperatorRadarNavigation"/>.
        /// </summary>
        private static void HandleNavigationKey(OperatorNavKey key)
        {
            if (!IsFocused || CctvDeviceCommandLine.ConsumesInput) return;

            bool radarFocused = IsLocalRadarOperator && IsStationRadarLookHeld();
            OperatorNavRoute route = OperatorRadarNavigation.Route(key, radarFocused);
            switch (route.Action)
            {
                case OperatorNavAction.DirectionalPick:
                    if (!TrySelectRadarDirectional(route.DirX, route.DirY))
                        NavigateSingleCamera(route.Step);
                    break;
                case OperatorNavAction.FloorStep:
                    if (RadarFloorTabs.StepOverride(route.Step))
                        PlayInteractSfx();
                    break;
                default:
                    NavigateSingleCamera(route.Step);
                    break;
            }
        }

        // Reused across presses: grows to the camera roster once and is never reallocated per key.
        private static RadarPickCandidate[] _radarPickBuffer = new RadarPickCandidate[64];

        private static bool TryGetCurrentFeedWorldPosition(out Vector3 world)
        {
            world = default;
            if (IsFacilityFeedActive)
            {
                CCTVCamera camera = GetActiveCamera();
                if (camera == null) return false;
                world = camera.transform.position;
                return true;
            }

            if (IsBodycamFeedActive
                && OpenBodyCamsCompat.TryGetPlayerAtFeedIndex(ActiveBodycamFeedIndex, out PlayerControllerB player)
                && player != null)
            {
                // The radar follows the redirected position of a dead player (enemy, corpse), not the
                // controller's parked transform; both radar renderers follow the same player.
                world = VanillaRadarFeed.ResolveFollowPlayerPosition(player);
                return true;
            }

            return false;
        }

        /// <summary>
        /// Selects the nearest radar camera marker in the arrow's direction through the same path
        /// list navigation uses. False when the origin cannot be projected or no marker qualifies.
        /// </summary>
        private static bool TrySelectRadarDirectional(float dirX, float dirY)
        {
            IReadOnlyList<CCTVCamera> roster = QuadCameraAssignment.AllAssignedCameras;
            int rosterCount = roster != null ? roster.Count : 0;
            if (rosterCount == 0) return false;
            if (!TryGetCurrentFeedWorldPosition(out Vector3 originWorld)) return false;
            if (!RadarNavigationProjection.TryProject(originWorld, out Vector2 origin)) return false;

            if (_radarPickBuffer.Length < rosterCount)
                Array.Resize(ref _radarPickBuffer, Math.Max(rosterCount, _radarPickBuffer.Length * 2));

            CCTVCamera current = GetActiveCamera();
            bool filtering = RadarFloorTabs.IsFiltering;
            int selectedRank = RadarFloorTabs.SelectedRank;
            int count = 0;
            for (int i = 0; i < rosterCount; i++)
            {
                CCTVCamera camera = roster[i];
                if (camera == null || ReferenceEquals(camera, current)) continue;
                if (!RadarNavigationProjection.IsCameraRadarCandidate(camera)) continue;
                if (!RadarNavigationProjection.TryProject(camera.transform.position, out Vector2 pixels)) continue;
                // Without a floor filter every marker is on the one drawn floor.
                int rank = filtering ? RadarNavigationProjection.GetCameraFloorRank(camera) : selectedRank;
                _radarPickBuffer[count++] = new RadarPickCandidate(pixels.x, pixels.y, rank, i);
            }

            int pick = OperatorRadarNavigation.PickDirectional(
                origin.x, origin.y, dirX, dirY, _radarPickBuffer, count, selectedRank);
            if (pick < 0) return false;

            GetNormalFeedCount(out int bodycamCount, out int facilityCount);
            int global = SurveillanceFeedOrder.ToGlobalIndex(
                SurveillanceFeedKind.Facility, pick, bodycamCount, facilityCount);
            return global >= 0 && SelectNormalFeed(global, playFeedback: true);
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
            RadarTargetSync.ClearFollow();
        }

        private static void TickRadarTargetSync()
        {
            if (!IsLocalRadarOperator)
            {
                if (_radarTargetSyncActive)
                    OnRadarSyncChairExited(null);
                return;
            }

            if (!_radarTargetSyncActive)
            {
                _radarTargetSyncActive = true;
                if (IsBodycamFeedActive
                    && OpenBodyCamsCompat.TryGetPlayerAtFeedIndex(ActiveBodycamFeedIndex, out PlayerControllerB selected))
                    RadarTargetSync.SelectPlayer(selected, IsLocalRadarOperator, RadarSelectionOrigin.Local);
            }

            RadarObservation observation = RadarTargetSync.Tick(IsLocalRadarOperator, out PlayerControllerB incoming);
            bool available = incoming != null && OpenBodyCamsCompat.IndexOfPlayer(incoming) >= 0;
            if (RadarTargetSelection.ShouldApplyIncoming(observation, IsLocalRadarOperator, IsBodycamFeedActive, available))
                TrySelectBodycamForRadar(incoming);
        }

        private static void TrySelectBodycamForRadar(PlayerControllerB player)
        {
            if (!IsLocalRadarOperator || !IsBodycamFeedActive)
                return;
            int index = OpenBodyCamsCompat.IndexOfPlayer(player);
            if (index >= 0)
                SelectNormalFeed(index, playFeedback: false, RadarSelectionOrigin.Radar);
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
            int globalIndex, bool playFeedback, RadarSelectionOrigin origin = RadarSelectionOrigin.Local)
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
                RadarTargetSync.SelectPlayer(player, IsLocalRadarOperator, origin);
            }
            else
            {
                _activeFeedKind = SurveillanceFeedKind.Facility;
                _activeBodycamPlayerSlot = -1;
                RadarTargetSync.ClearFollow();
                QuadCameraAssignment.GoToPage(address.LocalIndex);
            }

            OpenBodyCamsCompat.SetFocusRenderingActive(IsBodycamFeedActive);
            if (origin == RadarSelectionOrigin.Local)
                CCTVMonitorFeedSync.NotifyLocalActiveSlotChanged(ActiveSlot);
            CCTVVanillaMonitorDisplay.NotifyActiveFeedChanged();
            HideCameraScanOverlay();
            PaneHighlight.SetActive(ActiveSlot);
            SyncCameraAudioProxy();
            ApplyZoomToActiveCamera();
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

        // Ticks OpenBodyCams while a bodycam feed with remote camera audio is active.
        private static void TickBodycamAudioFeedLabel()
        {
            if (IsBodycamFeedActive && _cameraAudioProxyListener != null && _cameraAudioProxyListener.enabled)
                OpenBodyCamsCompat.Tick();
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
            SyncCameraAudioProxy();
        }

        private static void TickStationRadarZoomInput()
        {
            if (CctvDeviceCommandLine.ConsumesInput) return;
            if (!IsStationCameraControlActive)
                return;

            Mouse mouse = Mouse.current;
            if (mouse == null)
                return;

            float scroll = mouse.scroll.ReadValue().y;
            if (Mathf.Abs(scroll) < 0.01f)
                return;

            if (IsStationRadarLookHeld()) VanillaRadarFeed.AdjustZoom(scroll / 120f);
            else if (IsFacilityFeedActive)
            {
                CCTVCamera camera = GetActiveCamera();
                if (camera?.Cam == null || camera.IsSecurityBroken) return;
                _zoomByCamera[camera] = Mathf.Clamp01(GetZoom(camera) + scroll / 120f * 0.10f);
                ApplyZoom(camera);
                BoostStationCameraRenderCadence();
            }
        }


    }
}
