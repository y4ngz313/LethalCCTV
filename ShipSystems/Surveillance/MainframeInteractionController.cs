using System;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCore.Bindings;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal sealed class MainframeInteractionController : MonoBehaviour
    {
        internal const string TriggerObjectName = "MainframeInteractTrigger";

        private const int InteractLayerFallback = 9;
        private const float ClaimTimeoutSeconds = 1.0f;
        private static readonly Vector3 TriggerLocalPosition = new Vector3(0f, 1.40f, -0.10f);
        private static readonly Vector3 TriggerColliderSize = new Vector3(0.92f, 1.75f, 0.90f);

        private MainframeSupport _mainframe;
        private MainframeScreenController _screen;
        private Transform _screenCenter;
        private Transform _playerRootAnchor;
        private InteractTrigger _trigger;
        private InteractTrigger _subscribedTrigger;
        private Collider _triggerCollider;
        private bool _terminalIconProbeAttempted;
        private InputAction _interactAction;
        private bool _interactMissingLogged;
        // Cached hover tip and the action/token pair it was composed from (zero per-frame allocations).
        private string _prompt;
        private string _promptVerb;
        private string _promptToken;
        private PlayerControllerB _lastPlayer;
        private MainframeInteractionSession _session;
        private bool _missingAnchorLogged;
        private MainframeClientClaimTracker _claimTracker;
        private PlayerControllerB _claimPlayer;
        private MainframeSupport _subscribedMainframe;

        /// <summary>
        /// Attaches or reconfigures the physical mainframe's child <see cref="InteractTrigger"/> on the
        /// registered prefab (before NGO spawn) or as a runtime fallback in non-prefab/unit spawns.
        /// Never called for the non-physical alarm owner prefab.
        /// </summary>
        internal static InteractTrigger EnsureInteractTriggerChild(GameObject root)
        {
            return EnsureInteractTriggerChild(root, out _);
        }

        internal static InteractTrigger EnsureInteractTriggerChild(GameObject root, out BoxCollider triggerCollider)
        {
            triggerCollider = null;
            if (root == null)
                return null;

            Transform existing = root.transform.Find(TriggerObjectName);
            GameObject triggerObject = existing != null ? existing.gameObject : new GameObject(TriggerObjectName);
            triggerObject.transform.SetParent(root.transform, false);
            triggerObject.transform.localPosition = TriggerLocalPosition;
            triggerObject.transform.localRotation = Quaternion.identity;
            triggerObject.transform.localScale = Vector3.one;
            triggerObject.layer = ResolveLayer("InteractableObject", InteractLayerFallback);
            SetTagSafe(triggerObject, "InteractTrigger");

            BoxCollider collider = triggerObject.GetComponent<BoxCollider>();
            if (collider == null)
                collider = triggerObject.AddComponent<BoxCollider>();
            collider.isTrigger = true;
            collider.center = Vector3.zero;
            collider.size = TriggerColliderSize;
            triggerCollider = collider;

            InteractTrigger trigger = triggerObject.GetComponent<InteractTrigger>();
            if (trigger == null)
                trigger = triggerObject.AddComponent<InteractTrigger>();
            ConfigureTrigger(trigger);
            return trigger;
        }

        private static void ConfigureTrigger(InteractTrigger trigger)
        {
            if (trigger == null)
                return;

            trigger.oneHandedItemAllowed = true;
            trigger.twoHandedItemAllowed = true;
            trigger.holdInteraction = false;
            trigger.timeToHold = 0.1f;
            trigger.timeToHoldSpeedMultiplier = 1f;
            trigger.interactCooldown = true;
            trigger.cooldownTime = 0.18f;
            trigger.disableTriggerMesh = true;
            trigger.specialCharacterAnimation = false;
            trigger.touchTrigger = false;
            trigger.isLadder = false;
            // Vanilla SetHoverTipAndCurrentInteractTrigger dereferences both tip strings unconditionally.
            trigger.hoverTip ??= string.Empty;
            trigger.disabledHoverTip ??= string.Empty;
            trigger.holdTip ??= string.Empty;

            if (trigger.onInteract == null)
                trigger.onInteract = new InteractEvent();
            if (trigger.onInteractEarly == null)
                trigger.onInteractEarly = new InteractEvent();
            if (trigger.onStopInteract == null)
                trigger.onStopInteract = new InteractEvent();
            if (trigger.onCancelAnimation == null)
                trigger.onCancelAnimation = new InteractEvent();
            if (trigger.onInteractEarlyOtherClients == null)
                trigger.onInteractEarlyOtherClients = new InteractEvent();
            if (trigger.holdingInteractEvent == null)
                trigger.holdingInteractEvent = new InteractEventFloat();
        }

        private void OnEnable()
        {
            ResolveInteractAction();
            EnsureInitialized();
        }

        private void Update()
        {
            if (_claimTracker.TickTimeout(Time.unscaledTime, out bool releaseOnTimeout))
            {
                _claimPlayer = null;
                if (releaseOnTimeout)
                    _mainframe?.ReleaseOperatorClaim();
            }

            PlayerControllerB player = ResolveLocalPlayer();
            if (player != null)
                _lastPlayer = player;

            if (_session != null && _session.IsActive)
            {
                DisableTrigger(player ?? _lastPlayer);
                _session.Tick();
                return;
            }

            bool initialized = EnsureInitialized();
            MainframeInteractPromptState state = MainframeInteractPromptPolicy.Resolve(
                sessionActive: false,
                initialized: initialized,
                canPlayerStartSession: player != null && MainframeInteractionSession.CanPlayerStartSession(player),
                onInteractionSide: player != null && IsPlayerOnInteractionSide(player),
                isLockedOut: _mainframe != null && _mainframe.IsLockedOut,
                isOccupiedByOther: _mainframe != null && player != null && _mainframe.IsOccupiedByOther(player),
                isHacked: _mainframe != null && _mainframe.IsHacked);

            if (!state.TriggerEnabled || _trigger == null)
            {
                DisableTrigger(player ?? _lastPlayer);
                return;
            }

            EnsureTriggerIcons(player);
            if (_triggerCollider != null && !_triggerCollider.enabled)
                _triggerCollider.enabled = true;

            _trigger.interactable = state.Interactable;
            if (state.Interactable)
            {
                string hoverTip = ComposeHoverTip(state.HoverAction);
                if (!ReferenceEquals(_trigger.hoverTip, hoverTip))
                    _trigger.hoverTip = hoverTip;
                if (_trigger.disabledHoverTip == null || _trigger.disabledHoverTip.Length != 0)
                    _trigger.disabledHoverTip = string.Empty;
            }
            else
            {
                if (!ReferenceEquals(_trigger.disabledHoverTip, state.DisabledHoverTip))
                    _trigger.disabledHoverTip = state.DisabledHoverTip;

                if (IsHoveringThisDisabledTrigger(player) && IsInteractPressed())
                    PlayUnavailableFeedback(player);
            }
        }

        private void LateUpdate()
        {
            if (_session != null && _session.IsActive)
                _session.LateTick();
        }

        private bool EnsureInitialized()
        {
            if (_mainframe == null)
                _mainframe = GetComponent<MainframeSupport>() ?? GetComponentInParent<MainframeSupport>();
            AttachMainframeEvents(_mainframe);
            if (_screen == null)
                _screen = GetComponent<MainframeScreenController>() ?? GetComponentInChildren<MainframeScreenController>(true);
            if (_screenCenter == null)
                _screenCenter = FindDeepChild(transform, "MainframeScreenCenter");
            if (_playerRootAnchor == null)
                _playerRootAnchor = FindDeepChild(transform, "MainframePlayerRootAnchor");

            if (_mainframe != null && _mainframe.IsPhysicalMainframe)
                EnsureTrigger();

            if (_session == null && _mainframe != null && _screen != null)
                _session = new MainframeInteractionSession(this, transform, _mainframe, _screen);

            bool ready = _mainframe != null
                && _screen != null
                && _screenCenter != null
                && _playerRootAnchor != null
                && _trigger != null;
            if (!ready && !_missingAnchorLogged)
            {
                _missingAnchorLogged = true;
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV][MainframeInteract] Missing MainframeSupport, MainframeScreenController, MainframeScreenCenter, MainframePlayerRootAnchor, or MainframeInteractTrigger; physical mainframe interaction disabled.");
            }

            return ready;
        }

        private void ResolveExistingTrigger()
        {
            if (_trigger != null && _triggerCollider != null)
                return;

            Transform existing = transform.Find(TriggerObjectName);
            if (existing == null)
                return;

            if (_trigger == null)
                _trigger = existing.GetComponent<InteractTrigger>();
            if (_triggerCollider == null)
                _triggerCollider = existing.GetComponent<BoxCollider>() ?? existing.GetComponent<Collider>();
        }

        private void EnsureTrigger()
        {
            ResolveExistingTrigger();
            if (_trigger == null || _triggerCollider == null)
            {
                _trigger = EnsureInteractTriggerChild(gameObject, out BoxCollider box);
                _triggerCollider = box;
            }
            else
            {
                ConfigureTrigger(_trigger);
            }

            AttachTriggerEvents(_trigger);
        }

        private void EnsureTriggerIcons(PlayerControllerB player)
        {
            if (_trigger == null || (_trigger.hoverIcon != null && _trigger.disabledHoverIcon != null))
                return;

            Sprite terminalHover = null;
            Sprite terminalDisabled = null;
            if (!_terminalIconProbeAttempted)
            {
                Terminal terminal = UnityEngine.Object.FindObjectOfType<Terminal>();
                if (terminal != null || StartOfRound.Instance != null)
                    _terminalIconProbeAttempted = true;
                if (terminal != null)
                {
                    InteractTrigger terminalTrigger = terminal.GetComponent<InteractTrigger>()
                        ?? terminal.GetComponentInChildren<InteractTrigger>(true);
                    if (terminalTrigger != null)
                    {
                        terminalHover = terminalTrigger.hoverIcon;
                        terminalDisabled = terminalTrigger.disabledHoverIcon;
                    }
                }
            }

            Sprite fallbackIcon = player != null ? player.grabItemIcon : null;
            if (_trigger.hoverIcon == null)
                _trigger.hoverIcon = terminalHover ?? fallbackIcon;
            if (_trigger.disabledHoverIcon == null)
                _trigger.disabledHoverIcon = terminalDisabled ?? _trigger.hoverIcon ?? fallbackIcon;
        }

        private void DisableTrigger(PlayerControllerB player)
        {
            ResolveExistingTrigger();
            if (_triggerCollider != null && _triggerCollider.enabled)
                _triggerCollider.enabled = false;
            if (_trigger == null)
                return;

            _trigger.interactable = false;
            if (player != null && player.hoveringOverTrigger == _trigger)
            {
                bool showingUnrelatedPickup = player.cursorIcon != null
                    && player.cursorIcon.enabled
                    && player.grabItemIcon != null
                    && player.cursorIcon.sprite == player.grabItemIcon
                    && _trigger.hoverIcon != player.grabItemIcon
                    && _trigger.disabledHoverIcon != player.grabItemIcon;

                player.hoveringOverTrigger = null;
                if (!showingUnrelatedPickup)
                {
                    if (player.cursorIcon != null)
                        player.cursorIcon.enabled = false;
                    if (player.cursorTip != null)
                        player.cursorTip.text = string.Empty;
                    if (HUDManager.Instance != null)
                        HUDManager.Instance.holdFillAmount = 0f;
                }
            }
        }

        private bool IsHoveringThisDisabledTrigger(PlayerControllerB player)
        {
            if (_trigger == null || _trigger.interactable || player == null || player.hoveringOverTrigger != _trigger)
                return false;

            if (player.cursorIcon != null
                && player.cursorIcon.enabled
                && player.grabItemIcon != null
                && player.cursorIcon.sprite == player.grabItemIcon
                && _trigger.disabledHoverIcon != player.grabItemIcon)
            {
                return false;
            }

            return true;
        }

        private void OnTriggerInteract(PlayerControllerB player)
        {
            PlayerControllerB local = ResolveLocalPlayer();
            if (player == null)
                player = local;
            else if (local != null && player != local)
                return;

            if (player == null)
                return;

            Activate(player);
        }

        private bool IsPlayerOnInteractionSide(PlayerControllerB player)
        {
            if (player == null)
                return false;

            // FixtureFootprint.Mainframe front is root-local -Z; prevent interacting from behind the cabinet.
            Vector3 toPlayer = player.transform.position - transform.position;
            toPlayer.y = 0f;
            Vector3 front = -transform.forward;
            front.y = 0f;
            if (front.sqrMagnitude <= 0.0001f)
                return true;

            return Vector3.Dot(toPlayer, front.normalized) >= -0.15f;
        }

        /// <summary>
        /// Composes the active hover tip with the player's bound Interact key token, reallocating
        /// only when the action verb or the bound key token changes.
        /// </summary>
        private string ComposeHoverTip(string action)
        {
            ResolveInteractAction();
            string token = BindingLabel.Token(_interactAction);
            if (!ReferenceEquals(action, _promptVerb) || !ReferenceEquals(token, _promptToken))
            {
                _promptVerb = action;
                _promptToken = token;
                _prompt = MainframeInteractPromptPolicy.FormatHoverTip(action, token);
            }
            return _prompt;
        }

        private string CurrentDiagnosticPrompt(PlayerControllerB player)
        {
            if (_mainframe != null && _mainframe.IsLockedOut)
                return MainframeInteractPromptPolicy.LockoutPrompt;
            if (_mainframe != null && _mainframe.IsOccupiedByOther(player))
                return MainframeInteractPromptPolicy.InUsePrompt;

            string action = _mainframe != null && _mainframe.IsHacked
                ? MainframeInteractPromptPolicy.UseAction
                : MainframeInteractPromptPolicy.HackAction;
            return ComposeHoverTip(action);
        }

        private void PlayUnavailableFeedback(PlayerControllerB player)
        {
            if (_mainframe == null)
                return;

            if (_mainframe.IsLockedOut)
            {
                HUDManager.Instance?.DisplayTip("MAINFRAME", $"Trace lockout {_mainframe.LockoutRemaining:0}s.", isWarning: true);
                MainframeAudio.Current?.PlayLockedOut();
                return;
            }

            if (_mainframe.IsOccupiedByOther(player))
            {
                HUDManager.Instance?.DisplayTip("MAINFRAME", "Terminal in use.", isWarning: true);
                MainframeAudio.Current?.PlayLockedOut();
            }
        }

        private void Activate(PlayerControllerB player)
        {
            if (_mainframe == null || _screen == null)
                return;

            if (!MainframeInteractionSession.CanPlayerStartSession(player))
                return;

            if (!IsPlayerOnInteractionSide(player))
                return;

            LogInteractionDiagnosticBurst(player, "session-start");
            if (_mainframe.IsLockedOut || _mainframe.IsOccupiedByOther(player))
            {
                PlayUnavailableFeedback(player);
                return;
            }

            if ((_session != null && _session.IsActive) || _claimTracker.IsClaimPending)
                return;

            if (!EnsureInitialized() || _session == null)
                return;

            bool networked = _mainframe.IsSpawned &&
                NetworkManager.Singleton != null &&
                NetworkManager.Singleton.IsListening;
            if (!networked)
            {
                if (!_session.Begin(player))
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV][MainframeInteract] Mainframe interaction session refused to start.");
                return;
            }

            _claimPlayer = player;
            _claimTracker.BeginClaim((int)player.playerClientId, Time.unscaledTime, ClaimTimeoutSeconds);
            _mainframe.RequestOperatorClaim();
        }

        private void OnOperatorClaimResolved(bool granted, int operatorPlayerId)
        {
            PlayerControllerB player = _claimPlayer ?? ResolveLocalPlayer();
            _claimPlayer = null;
            int localPlayerId = player != null ? (int)player.playerClientId : -1;
            bool hasActiveSession = _session != null && _session.IsActive;

            _claimTracker.ResolveClaimResult(
                granted,
                operatorPlayerId,
                localPlayerId,
                hasActiveSession,
                out bool shouldStartSession,
                out bool shouldSendRelease);

            if (shouldSendRelease)
            {
                _mainframe?.ReleaseOperatorClaim();
                return;
            }

            if (!granted)
            {
                HUDManager.Instance?.DisplayTip("MAINFRAME", "Terminal in use.", isWarning: true);
                MainframeAudio.Current?.PlayLockedOut();
                return;
            }

            if (!shouldStartSession)
                return;

            if (!MainframeInteractionSession.CanPlayerStartSession(player) ||
                _mainframe == null || _mainframe.IsLockedOut)
            {
                _mainframe?.ReleaseOperatorClaim();
                return;
            }

            if (!_session.Begin(player))
            {
                _mainframe.ReleaseOperatorClaim();
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV][MainframeInteract] Mainframe interaction session refused to start after claim.");
            }
        }

        private void OnMainframeOperatorChanged(int newOperatorId)
        {
            PlayerControllerB local = ResolveLocalPlayer();
            int localPlayerId = local != null ? (int)local.playerClientId : -1;
            bool hasActiveSession = _session != null && _session.IsActive;
            _claimTracker.ResolveReplicatedOperatorChange(
                newOperatorId,
                localPlayerId,
                hasActiveSession,
                out bool shouldSendRelease);
            if (shouldSendRelease)
                _mainframe?.ReleaseOperatorClaim();
        }

        private static PlayerControllerB ResolveLocalPlayer()
        {
            return GameNetworkManager.Instance != null ? GameNetworkManager.Instance.localPlayerController : null;
        }

        private void AttachTriggerEvents(InteractTrigger target)
        {
            if (ReferenceEquals(_subscribedTrigger, target))
                return;

            DetachTriggerEvents();
            if (target == null)
                return;

            if (target.onInteract == null)
                target.onInteract = new InteractEvent();
            target.onInteract.RemoveListener(OnTriggerInteract);
            target.onInteract.AddListener(OnTriggerInteract);
            _subscribedTrigger = target;
        }

        private void DetachTriggerEvents()
        {
            if (_subscribedTrigger == null)
                return;

            if (_subscribedTrigger.onInteract != null)
                _subscribedTrigger.onInteract.RemoveListener(OnTriggerInteract);
            _subscribedTrigger = null;
        }

        private void AttachMainframeEvents(MainframeSupport target)
        {
            if (ReferenceEquals(_subscribedMainframe, target))
                return;

            DetachMainframeEvents();
            if (target == null)
                return;

            target.OperatorClaimResolved += OnOperatorClaimResolved;
            target.OperatorChanged += OnMainframeOperatorChanged;
            _subscribedMainframe = target;
        }

        private void DetachMainframeEvents()
        {
            if (_subscribedMainframe == null)
                return;

            _subscribedMainframe.OperatorClaimResolved -= OnOperatorClaimResolved;
            _subscribedMainframe.OperatorChanged -= OnMainframeOperatorChanged;
            _subscribedMainframe = null;
        }

        private void CancelPendingClaim(bool releaseServerClaim)
        {
            _claimPlayer = null;
            if (_claimTracker.Cancel(out bool hadPending) && hadPending && releaseServerClaim)
                _mainframe?.ReleaseOperatorClaim();
        }

        // InputSystem.actions is the one asset for the whole session, so the action is kept once found.
        private void ResolveInteractAction()
        {
            if (_interactAction != null)
                return;

            _interactAction = BindingLabel.Vanilla("Interact");
            if (_interactAction == null && !_interactMissingLogged)
            {
                _interactMissingLogged = true;
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV][MainframeInteract] Vanilla 'Interact' InputAction not resolvable; the mainframe key token defaults to unbound until it is.");
            }
        }

        private bool IsInteractPressed()
        {
            ResolveInteractAction();
            return _interactAction != null && _interactAction.WasPressedThisFrame();
        }

        private void StopActiveSession(string reason)
        {
            if (_session != null && _session.IsActive)
                _session.Stop(reason);
        }

        private short ResolveMainframeYaw()
        {
            float yaw = _playerRootAnchor != null
                ? _playerRootAnchor.eulerAngles.y
                : transform.eulerAngles.y;
            return (short)Mathf.RoundToInt(Mathf.Repeat(yaw, 360f));
        }

        private void LogInteractionDiagnosticBurst(PlayerControllerB player, string phase)
        {
            Camera camera = player != null ? player.gameplayCamera : null;
            Transform cameraTransform = camera != null ? camera.transform : null;
            Vector3 toStand = Vector3.zero;
            Vector3 toScreen = Vector3.zero;
            float standDistance = -1f;
            float screenDistance = -1f;
            float aimDot = -1f;

            if (player != null && _playerRootAnchor != null)
            {
                toStand = player.transform.position - _playerRootAnchor.position;
                toStand.y = 0f;
                standDistance = toStand.magnitude;
            }

            if (cameraTransform != null && _screenCenter != null)
            {
                toScreen = _screenCenter.position - cameraTransform.position;
                screenDistance = toScreen.magnitude;
                if (screenDistance > 0.05f)
                    aimDot = Vector3.Dot(cameraTransform.forward, toScreen / screenDistance);
            }

            short resolvedYaw = ResolveMainframeYaw();
            SurveillanceBootstrap.Log?.LogInfo(
                $"[MainframeDiag.Interact] phase={phase} root='{GetHierarchyPath(transform)}' prompt='{CurrentDiagnosticPrompt(player)}' " +
                $"hacked={(_mainframe != null && _mainframe.IsHacked)} lockedOut={(_mainframe != null && _mainframe.IsLockedOut)} " +
                $"resolvedYaw={resolvedYaw} rootYaw={transform.eulerAngles.y:0.0} anchorYaw={(_playerRootAnchor != null ? _playerRootAnchor.eulerAngles.y : -1f):0.0} " +
                $"playerYaw={(player != null ? player.transform.eulerAngles.y : -1f):0.0} cameraYaw={(cameraTransform != null ? cameraTransform.eulerAngles.y : -1f):0.0} " +
                $"standDistance={standDistance:0.00} screenDistance={screenDistance:0.00} aimDot={aimDot:0.000} " +
                $"triggerEnabled={(_triggerCollider != null && _triggerCollider.enabled)} triggerInteractable={(_trigger != null && _trigger.interactable)}.");
            SurveillanceBootstrap.Log?.LogInfo(
                $"[MainframeDiag.Interact] anchors phase={phase} screen={FormatTransform(_screenCenter)} playerRoot={FormatTransform(_playerRootAnchor)} " +
                $"camera={FormatTransform(cameraTransform)} player={FormatTransform(player != null ? player.transform : null)}.");
            SurveillanceBootstrap.Log?.LogInfo(
                $"[MainframeDiag.Interact] vectors phase={phase} rootForward={FormatVector(transform.forward)} anchorForward={FormatVector(_playerRootAnchor != null ? _playerRootAnchor.forward : Vector3.zero)} " +
                $"cameraForward={FormatVector(cameraTransform != null ? cameraTransform.forward : Vector3.zero)} toStand={FormatVector(toStand)} toScreen={FormatVector(toScreen)}.");
        }

        private static string FormatTransform(Transform target)
        {
            if (target == null)
                return "<null>";

            return $"'{GetHierarchyPath(target)}' pos={FormatVector(target.position)} rot={FormatVector(target.eulerAngles)} forward={FormatVector(target.forward)}";
        }

        private static string FormatVector(Vector3 vector)
        {
            return $"({vector.x:0.###},{vector.y:0.###},{vector.z:0.###})";
        }

        private void OnDisable()
        {
            DisableTrigger(ResolveLocalPlayer() ?? _lastPlayer);
            CancelPendingClaim(releaseServerClaim: true);
            DetachTriggerEvents();
            DetachMainframeEvents();
            StopActiveSession("controller-disabled");
        }

        private void OnDestroy()
        {
            DisableTrigger(ResolveLocalPlayer() ?? _lastPlayer);
            CancelPendingClaim(releaseServerClaim: true);
            DetachTriggerEvents();
            DetachMainframeEvents();
            StopActiveSession("controller-destroyed");
        }

        private static int ResolveLayer(string name, int fallback)
        {
            int layer = LayerMask.NameToLayer(name);
            return layer >= 0 ? layer : fallback;
        }

        private static void SetTagSafe(GameObject obj, string tag)
        {
            try
            {
                obj.tag = tag;
            }
            catch
            {
                obj.tag = "Untagged";
            }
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

        private static string GetHierarchyPath(Transform target)
        {
            if (target == null)
                return "<null>";

            var names = new System.Collections.Generic.Stack<string>();
            Transform current = target;
            while (current != null)
            {
                names.Push(current.name);
                current = current.parent;
            }

            return string.Join("/", names.ToArray());
        }
    }
}
