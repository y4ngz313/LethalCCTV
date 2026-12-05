using System;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.InputSystem;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;
using Y4NGZCore.Bindings;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Takes over the two vanilla map-monitor bezel buttons only after purchase:
    /// - RED cycles Vanilla -&gt; CCTV -&gt; Off -&gt; Vanilla while unoccupied and landed,
    ///   and toggles Vanilla &lt;-&gt; Off in orbit. If the access clone is missing while
    ///   landed it remains the entry fallback; GI retains its power listener while
    ///   CCTV does not target GI's map screen.
    /// - GREY cycles vanilla radar targets while unoccupied on Vanilla or Off (vanilla
    ///   wakes the screen on switch), including in orbit. It is silent on CCTV or
    ///   during an operator claim.
    /// The terminal "switch" command keeps its vanilla behaviour untouched.
    ///
    /// The buttons are anonymous "Cube (2)" objects on the ship's MonitorWall,
    /// so they are located by scanning that subtree's InteractTriggers for
    /// persistent onInteract calls that target StartOfRound.mapScreen — stable
    /// across game updates that rename or move the objects, without a
    /// scene-wide FindObjectsOfType.
    /// </summary>
    internal static class CCTVVanillaMonitorButtons
    {
        // Vanilla rewrites a hover tip's "[LMB]" to a fixed "[E]" on keyboard, so the tips carry the
        // player's bound Interact key instead; they are recomposed when that label changes.
        private const string EntryHoverAction = "View cameras : ";
        private const string SwitchFeedHoverAction = "Switch feed : ";
        private const string SwitchOffHoverAction = "Switch off : ";
        private const string SwitchOnHoverAction = "Switch on : ";
        private const string GreyHoverAction = "Switch radar target : ";
        // The probe is scoped to the ship subtree and backs off geometrically on
        // failure, resetting when the ship/mapScreen changes.
        private static readonly float[] ProbeBackoffSeconds = { 1.0f, 5.0f, 15.0f };
        private const float TipRefreshIntervalSeconds = 0.2f;
        private const float PressSfxVolume = 0.9f;

        private sealed class TakenOverButton
        {
            internal InteractTrigger Trigger;
            internal string OriginalHoverTip;
            internal string OriginalDisabledHoverTip;
            internal bool OriginalInteractable;
            internal InteractEvent OriginalOnInteract;
            internal AudioSource Audio;
        }

        private static TakenOverButton _redButton;
        private static TakenOverButton _greyButton;
        private static float _nextProbeAt;
        private static int _probeFailures;
        private static StartOfRound _probeScopeOwner;
        private static ManualCameraRenderer _probeScopeMapScreen;
        private static bool _loggedProbeExhausted;
        private static float _nextTipRefreshAt;
        private static bool _loggedTakeover;
        private static InputAction _interactAction;
        private static string _hoverToken;
        private static string _entryHoverTip;
        private static string _switchFeedHoverTip;
        private static string _switchOffHoverTip;
        private static string _switchOnHoverTip;
        private static string _greyHoverTip;

        /// <summary>The entry hover tip, shared with the access button, naming the bound Interact key.</summary>
        internal static string EntryHoverTip
        {
            get
            {
                RefreshHoverTips();
                return _entryHoverTip;
            }
        }

        internal static Transform RedButtonTransform =>
            _redButton != null && _redButton.Trigger != null ? _redButton.Trigger.transform : null;

        internal static void Tick()
        {
            // Before entitlement, do not even discover/take over the serialized
            // vanilla listeners. Restore their exact event if entitlement is lost.
            if (!CCTVTerminalUnlockable.IsPurchased())
            {
                if (_redButton != null || _greyButton != null)
                    Shutdown();
                return;
            }

            if (!EnsureButtons())
                return;

            if (Time.unscaledTime >= _nextTipRefreshAt)
            {
                _nextTipRefreshAt = Time.unscaledTime + TipRefreshIntervalSeconds;
                BezelButtonActions actions = ResolveActions();
                RefreshHoverTips();
                RefreshRedButtonState(actions.Red);
                RefreshGreyButtonState(actions.Grey);
            }
        }

        internal static void Shutdown()
        {
            Release(ref _redButton);
            Release(ref _greyButton);
            _nextTipRefreshAt = 0f;
            _loggedTakeover = false;
            _probeScopeOwner = null;
            _probeScopeMapScreen = null;
            ResetProbeBackoff();
        }

        internal static void InvalidateButtonState()
        {
            _nextTipRefreshAt = 0f;
        }

        // InputSystem.actions is the one asset for the whole session, so the action is kept once found.
        private static void RefreshHoverTips()
        {
            _interactAction ??= BindingLabel.Vanilla("Interact");
            string token = BindingLabel.Token(_interactAction);
            if (ReferenceEquals(token, _hoverToken))
                return;

            _hoverToken = token;
            _entryHoverTip = EntryHoverAction + token;
            _switchFeedHoverTip = SwitchFeedHoverAction + token;
            _switchOffHoverTip = SwitchOffHoverAction + token;
            _switchOnHoverTip = SwitchOnHoverAction + token;
            _greyHoverTip = GreyHoverAction + token;
        }

        private static bool EnsureButtons()
        {
            bool redAlive = _redButton != null && _redButton.Trigger != null;
            bool greyAlive = _greyButton != null && _greyButton.Trigger != null;
            if (redAlive && greyAlive)
                return true;

            // Scene reload destroyed the triggers; drop stale wrappers.
            if (_redButton != null && !redAlive)
            {
                _redButton = null;
            }
            if (_greyButton != null && !greyAlive) _greyButton = null;

            // Don't even arm the backoff before the ship exists: a null
            // StartOfRound/mapScreen is the menu, not a failed resolve.
            StartOfRound sor = StartOfRound.Instance;
            ManualCameraRenderer mapScreen = sor != null ? sor.mapScreen : null;
            Transform scope = ResolveProbeScope(sor, mapScreen);
            if (mapScreen == null || scope == null)
                return false;

            // A new StartOfRound/mapScreen means a new ship: the previous
            // failures say nothing about this one, so restart at the fast rate.
            if (!ReferenceEquals(sor, _probeScopeOwner) || !ReferenceEquals(mapScreen, _probeScopeMapScreen))
            {
                _probeScopeOwner = sor;
                _probeScopeMapScreen = mapScreen;
                ResetProbeBackoff();
            }

            if (Time.unscaledTime < _nextProbeAt)
                return _redButton != null || _greyButton != null;

            InteractTrigger[] triggers;
            try { triggers = scope.GetComponentsInChildren<InteractTrigger>(includeInactive: true); }
            catch { triggers = null; }
            if (triggers == null)
            {
                NoteProbeFailure();
                return false;
            }

            for (int i = 0; i < triggers.Length; i++)
            {
                InteractTrigger trigger = triggers[i];
                if (trigger == null || trigger.onInteract == null)
                    continue;

                if (_redButton == null && HasPersistentCall(trigger.onInteract, mapScreen, "SwitchScreenButton"))
                {
                    _redButton = TakeOver(trigger, OnRedPressed, "red/power");
                    continue;
                }
                if (_greyButton == null && HasPersistentCall(trigger.onInteract, mapScreen, "SwitchRadarTargetForward"))
                {
                    _greyButton = TakeOver(trigger, OnGreyPressed, "grey/switch");
                }
            }

            bool resolved = _redButton != null && _greyButton != null;
            if (!resolved)
            {
                NoteProbeFailure();
                return false;
            }

            ResetProbeBackoff();
            if (!_loggedTakeover)
            {
                _loggedTakeover = true;
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] Vanilla monitor buttons taken over: red={GetPath(_redButton.Trigger.transform)} grey={GetPath(_greyButton.Trigger.transform)}.");
            }

            return true;
        }

        /// <summary>
        /// Smallest subtree that provably contains the bezel buttons: they are
        /// children of the ship's MonitorWall (same wall the CCTV station and
        /// vanilla monitor display resolve through). Falls back to the whole
        /// ship, then to the mapScreen's own root — never to the scene.
        /// </summary>
        private static Transform ResolveProbeScope(StartOfRound sor, ManualCameraRenderer mapScreen)
        {
            Transform ship = sor != null ? sor.elevatorTransform : null;
            if (ship != null)
            {
                Transform monitorWall = ship.Find(MonitorWallLookup.WallShipPath);
                if (monitorWall != null)
                    return monitorWall;
                return ship;
            }
            return mapScreen != null ? mapScreen.transform.root : null;
        }

        private static void ResetProbeBackoff()
        {
            _probeFailures = 0;
            _nextProbeAt = 0f;
            _loggedProbeExhausted = false;
        }

        private static void NoteProbeFailure()
        {
            int index = Mathf.Min(_probeFailures, ProbeBackoffSeconds.Length - 1);
            _nextProbeAt = Time.unscaledTime + ProbeBackoffSeconds[index];
            if (_probeFailures < ProbeBackoffSeconds.Length)
                _probeFailures++;

            if (_probeFailures >= ProbeBackoffSeconds.Length && !_loggedProbeExhausted)
            {
                _loggedProbeExhausted = true;
                SurveillanceBootstrap.Log?.LogWarning(
                    "[LethalCCTV] Vanilla monitor buttons did not resolve in the ship subtree; " +
                    $"retrying at {ProbeBackoffSeconds[ProbeBackoffSeconds.Length - 1]:0}s intervals (logged once).");
            }
        }

        private static bool HasPersistentCall(UnityEventBase unityEvent, ManualCameraRenderer target, string methodName)
        {
            int count = unityEvent.GetPersistentEventCount();
            for (int i = 0; i < count; i++)
            {
                if (ReferenceEquals(unityEvent.GetPersistentTarget(i), target) &&
                    string.Equals(unityEvent.GetPersistentMethodName(i), methodName, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static TakenOverButton TakeOver(InteractTrigger trigger, UnityAction<PlayerControllerB> listener, string label)
        {
            var taken = new TakenOverButton
            {
                Trigger = trigger,
                OriginalHoverTip = trigger.hoverTip,
                OriginalDisabledHoverTip = trigger.disabledHoverTip,
                OriginalInteractable = trigger.interactable,
                OriginalOnInteract = trigger.onInteract,
            };

            // Keep the original event and its serialized listener states intact.
            // GI power forwards to it only after the live press policy allows it;
            // release restores the very same event, including runtime listeners.
            trigger.onInteract = new InteractEvent();
            trigger.onInteract.AddListener(listener);

            taken.Audio = trigger.GetComponent<AudioSource>();
            if (taken.Audio == null)
            {
                taken.Audio = trigger.gameObject.AddComponent<AudioSource>();
                taken.Audio.playOnAwake = false;
                taken.Audio.spatialBlend = 1f;
                taken.Audio.minDistance = 0.8f;
                taken.Audio.maxDistance = 12f;
            }

            SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] Monitor button takeover ({label}): {GetPath(trigger.transform)}.");
            return taken;
        }

        private static void Release(ref TakenOverButton button)
        {
            if (button == null)
                return;

            InteractTrigger trigger = button.Trigger;
            if (trigger != null)
            {
                trigger.onInteract = button.OriginalOnInteract;
                trigger.hoverTip = button.OriginalHoverTip;
                trigger.disabledHoverTip = button.OriginalDisabledHoverTip;
                trigger.interactable = button.OriginalInteractable;
            }

            button = null;
        }

        private static bool RestoreVanillaPressIfUnpurchased(TakenOverButton button, PlayerControllerB player)
        {
            if (CCTVTerminalUnlockable.IsPurchased())
                return false;

            // Entitlement may have changed since Tick. Hand this press back to
            // the unchanged vanilla event rather than running a stale takeover.
            InteractEvent original = button?.OriginalOnInteract;
            Shutdown();
            original?.Invoke(player);
            return true;
        }

        private static BezelButtonActions ResolveActions()
        {
            var state = new BezelButtonState(
                purchased: CCTVTerminalUnlockable.IsPurchased(),
                operatorSeated: CCTVMonitorFeedSync.HasOperator || MonitorFocus.IsFocused,
                claimInFlight: CCTVMonitorFeedSync.IsClaimPending || MonitorFocus.IsEntryPoseSettleActive,
                monitorMode: CCTVMonitorFeedSync.MonitorMode,
                landed: CCTVMonitorFeedSync.IsShipLandedForCctv(),
                accessButtonLive: CCTVAccessButton.IsAvailable,
                giOwnsForeignScreen: CCTVVanillaMonitorDisplay.IsGeneralImprovementsMonitorWallActive() &&
                    !CCTVVanillaMonitorDisplay.TargetsGeneralImprovementsMapScreen());
            return CctvBezelButtonPolicy.Resolve(in state);
        }

        private static void RefreshRedButtonState(BezelButtonAction action)
        {
            if (_redButton == null || _redButton.Trigger == null)
                return;

            InteractTrigger trigger = _redButton.Trigger;
            switch (action)
            {
                case BezelButtonAction.GiPower:
                    trigger.interactable = _redButton.OriginalInteractable;
                    trigger.hoverTip = _redButton.OriginalHoverTip;
                    trigger.disabledHoverTip = _redButton.OriginalDisabledHoverTip;
                    break;
                case BezelButtonAction.SwitchToCctv:
                    trigger.interactable = true;
                    trigger.hoverTip = _switchFeedHoverTip;
                    trigger.disabledHoverTip = string.Empty;
                    break;
                case BezelButtonAction.PowerOff:
                    trigger.interactable = true;
                    trigger.hoverTip = _switchOffHoverTip;
                    trigger.disabledHoverTip = string.Empty;
                    break;
                case BezelButtonAction.PowerOn:
                    trigger.interactable = true;
                    trigger.hoverTip = _switchOnHoverTip;
                    trigger.disabledHoverTip = string.Empty;
                    break;
                case BezelButtonAction.EnterCctv:
                    trigger.interactable = true;
                    trigger.hoverTip = _entryHoverTip;
                    trigger.disabledHoverTip = string.Empty;
                    break;
                default:
                    trigger.interactable = false;
                    trigger.disabledHoverTip = string.Empty;
                    break;
            }
        }

        private static void RefreshGreyButtonState(BezelButtonAction action)
        {
            if (_greyButton == null || _greyButton.Trigger == null)
                return;

            InteractTrigger trigger = _greyButton.Trigger;
            trigger.interactable = action == BezelButtonAction.CycleRadar;
            trigger.hoverTip = _greyHoverTip;
            trigger.disabledHoverTip = string.Empty;
        }

        private static void OnRedPressed(PlayerControllerB player)
        {
            if (RestoreVanillaPressIfUnpurchased(_redButton, player))
                return;

            PlayerControllerB local = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (local == null || (player != null && player != local))
                return;

            // Re-resolve at contact: the claim, access clone or GI ownership can
            // change between the throttled hover refresh and this press.
            switch (ResolveActions().Red)
            {
                case BezelButtonAction.EnterCctv:
                    RequestEntry(local);
                    break;
                case BezelButtonAction.GiPower:
                    _redButton?.OriginalOnInteract?.Invoke(local);
                    break;
                case BezelButtonAction.SwitchToCctv:
                case BezelButtonAction.PowerOff:
                case BezelButtonAction.PowerOn:
                    PlayPressSfx(_redButton);
                    CCTVMonitorFeedSync.RequestMonitorCycle(local);
                    break;
            }
        }

        /// <summary>
        /// Shared CCTV entry flow (claim request -> canonical pose settle -> EnterFocus). Called by the
        /// bezel button fallback and by the external access button, which is the
        /// primary entry interaction whenever it is alive.
        /// </summary>
        internal static void RequestEntry(PlayerControllerB player)
        {
            PlayerControllerB local = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (local == null)
                return;
            if (player != null && player != local)
                return;

            if (!CCTVMonitorFeedSync.IsEntryAvailable(out string reason))
            {
                if (!string.IsNullOrEmpty(reason))
                    HUDManager.Instance?.DisplayTip("CCTV", reason, isWarning: false);
                return;
            }

            // No click here: the press SFX plays at the enter animation's press
            // contact (MonitorFocus.CompleteStationFeedFlip -> PlayRedButtonPressSfx).
            CCTVMonitorFeedSync.RequestEntry(
                local,
                onConfirmed: () => BeginEntry(local),
                onDenied: message =>
                {
                    if (!string.IsNullOrEmpty(message))
                        HUDManager.Instance?.DisplayTip("CCTV", message, isWarning: true);
                });
        }

        private static void BeginEntry(PlayerControllerB player)
        {
            if (QuadMonitor.MonitorRoot == null || QuadMonitor.QuadRTs == null)
                QuadMonitor.Spawn();

            // MonitorFocus reruns the complete entry preflight before taking
            // ownership of the special-animation flags. It also releases the
            // confirmed feed claim if preflight or the settle later aborts.
            MonitorFocus.BeginEntryPoseSettle(player);
        }

        private static void OnGreyPressed(PlayerControllerB player)
        {
            if (RestoreVanillaPressIfUnpurchased(_greyButton, player))
                return;

            PlayerControllerB local = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (local == null)
                return;
            if (player != null && player != local)
                return;

            if (ResolveActions().Grey != BezelButtonAction.CycleRadar)
                return;

            StartOfRound sor = StartOfRound.Instance;
            if (sor == null || sor.mapScreen == null)
                return;

            PlayPressSfx(_greyButton);
            sor.mapScreen.SwitchRadarTargetForward(true);
        }

        /// <summary>Red button click, fired by MonitorFocus at the enter animation's press contact.</summary>
        internal static void PlayRedButtonPressSfx()
        {
            PlayPressSfx(_redButton);
        }

        private static void PlayPressSfx(TakenOverButton button)
        {
            try
            {
                AudioClip clip = CCTVOperatorStation.GetButtonPressClip();
                if (button?.Audio != null && clip != null)
                    button.Audio.PlayOneShot(clip, PressSfxVolume);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Monitor button press sfx failed: {ex.Message}");
            }
        }

        private static string GetPath(Transform transform)
        {
            if (transform == null) return "<null>";
            string path = transform.name;
            Transform current = transform.parent;
            while (current != null)
            {
                path = current.name + "/" + path;
                current = current.parent;
            }
            return path;
        }
    }
}
