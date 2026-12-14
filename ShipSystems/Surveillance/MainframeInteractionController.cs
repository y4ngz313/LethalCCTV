using System;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Bindings;

using Y4NGZCompany.Facility.Mainframe;
namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal sealed class MainframeInteractionController : MonoBehaviour
    {
        private const float InteractRange = 4.0f;
        private const float StandRange = 2.45f;
        private const float AimDot = 0.76f;
        // Vanilla writes its interact prompts action-first with the key last. The key is the
        // player's bound Interact key: this controller assigns player.cursorTip.text directly and
        // writes a HUD control-tip line, and neither surface gets the game's "[LMB]" substitution,
        // which only happens when the game copies an InteractTrigger's hoverTip. Both surfaces
        // share one string, and activation below reads the same Interact action.
        private const string HackAction = "Hack mainframe";
        private const string UseAction = "Use mainframe";
        private const string LockoutPrompt = "MAINFRAME LOCKOUT";
        private const string InUsePrompt = "MAINFRAME IN USE";
        private const float ClaimTimeoutSeconds = 1.0f;

        private MainframeSupport _mainframe;
        private MainframeScreenController _screen;
        private Transform _screenCenter;
        private Transform _playerRootAnchor;
        private InputAction _interactAction;
        private bool _interactMissingLogged;
        private bool _tipActive;
        private bool _cursorActive;
        private bool _canUseThisFrame;
        private string _capturedTipText;
        private string _activePrompt;
        // The prompt CurrentPrompt last composed and the verb and key token it was composed from.
        private string _prompt;
        private string _promptVerb;
        private string _promptToken;
        // #716 E7: the exact string last written to the cursor tip. HideHoverCursor only clears
        // the tip when it still holds our text, so it has to compare against what was actually
        // written - not against a freshly built prompt, which can differ once the interact key
        // is rebound, and not against the control tip's field, which HideHoverTip nulls first.
        private string _activeCursorPrompt;
        private PlayerControllerB _lastPlayer;
        private MainframeInteractionSession _session;
        private bool _missingAnchorLogged;
        private MainframeClientClaimTracker _claimTracker;
        private PlayerControllerB _claimPlayer;
        private MainframeSupport _subscribedMainframe;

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

            if (_session != null && _session.IsActive)
            {
                ClearPromptState();
                _session.Tick();
                _canUseThisFrame = false;
                return;
            }

            PlayerControllerB player = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (player == null)
            {
                ClearPromptState();
                return;
            }

            _lastPlayer = player;
            bool canUse = EnsureInitialized() && IsLookingAtMainframe(player);
            _canUseThisFrame = canUse;

            if (canUse)
            {
                ShowHoverTip(CurrentPrompt());
                if (IsInteractPressed())
                {
                    HideHoverTip();
                    HideHoverCursor(player);
                    Activate(player);
                    _canUseThisFrame = false;
                }
            }
            else
            {
                ClearPromptState();
            }
        }

        private void LateUpdate()
        {
            if (_session != null && _session.IsActive)
            {
                _session.LateTick();
                _canUseThisFrame = false;
                return;
            }

            if (_canUseThisFrame && _lastPlayer != null)
                ShowHoverCursor(_lastPlayer, CurrentPrompt());
            _canUseThisFrame = false;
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

            if (_session == null && _mainframe != null && _screen != null)
                _session = new MainframeInteractionSession(this, transform, _mainframe, _screen);

            bool ready = _mainframe != null && _screen != null && _screenCenter != null && _playerRootAnchor != null;
            if (!ready && !_missingAnchorLogged)
            {
                _missingAnchorLogged = true;
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV][MainframeInteract] Missing MainframeSupport, MainframeScreenController, MainframeScreenCenter, or MainframePlayerRootAnchor; physical mainframe interaction disabled.");
            }

            return ready;
        }

        private bool IsLookingAtMainframe(PlayerControllerB player)
        {
            Camera camera = player != null ? player.gameplayCamera : null;
            if (camera == null || _screenCenter == null || _playerRootAnchor == null)
                return false;

            if (!IsPlayerOnInteractionSide(player))
                return false;

            Vector3 toStand = player.transform.position - _playerRootAnchor.position;
            toStand.y = 0f;
            if (toStand.sqrMagnitude > StandRange * StandRange)
                return false;

            Vector3 toScreen = _screenCenter.position - camera.transform.position;
            float distance = toScreen.magnitude;
            if (distance <= 0.05f || distance > InteractRange)
                return false;

            return Vector3.Dot(camera.transform.forward, toScreen / distance) >= AimDot;
        }

        private bool IsPlayerOnInteractionSide(PlayerControllerB player)
        {
            if (player == null)
                return false;

            // FixtureFootprint.Mainframe front is root-local -Z; the double-sided canvas made back-side interaction possible.
            Vector3 toPlayer = player.transform.position - transform.position;
            toPlayer.y = 0f;
            Vector3 front = -transform.forward;
            front.y = 0f;
            if (front.sqrMagnitude <= 0.0001f)
                return true;

            return Vector3.Dot(toPlayer, front.normalized) >= -0.15f;
        }

        /// <summary>
        /// The prompt both the cursor tip and the HUD control-tip line show, recomposed only when the
        /// verb or the bound key's token changes; the lockout notice names no key.
        /// </summary>
        private string CurrentPrompt()
        {
            if (_mainframe != null && _mainframe.IsLockedOut)
                return LockoutPrompt;
            if (_mainframe != null && _mainframe.IsOccupiedByOther(_lastPlayer))
                return InUsePrompt;

            string verb = _mainframe != null && _mainframe.IsHacked ? UseAction : HackAction;
            string token = BindingLabel.Token(_interactAction);
            if (!ReferenceEquals(verb, _promptVerb) || !ReferenceEquals(token, _promptToken))
            {
                _promptVerb = verb;
                _promptToken = token;
                _prompt = verb + " : " + token;
            }
            return _prompt;
        }

        private void Activate(PlayerControllerB player)
        {
            if (_mainframe == null || _screen == null)
                return;

            if (!IsPlayerOnInteractionSide(player))
                return;

            LogInteractionDiagnosticBurst(player, "session-start");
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

            if (player == null || player.isPlayerDead || !player.isPlayerControlled ||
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
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV][MainframeInteract] Vanilla 'Interact' InputAction not resolvable; the mainframe cannot be opened until it is.");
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
                $"[MainframeDiag.Interact] phase={phase} root='{GetHierarchyPath(transform)}' prompt='{CurrentPrompt()}' " +
                $"hacked={(_mainframe != null && _mainframe.IsHacked)} lockedOut={(_mainframe != null && _mainframe.IsLockedOut)} " +
                $"resolvedYaw={resolvedYaw} rootYaw={transform.eulerAngles.y:0.0} anchorYaw={(_playerRootAnchor != null ? _playerRootAnchor.eulerAngles.y : -1f):0.0} " +
                $"playerYaw={(player != null ? player.transform.eulerAngles.y : -1f):0.0} cameraYaw={(cameraTransform != null ? cameraTransform.eulerAngles.y : -1f):0.0} " +
                $"standDistance={standDistance:0.00} screenDistance={screenDistance:0.00} aimDot={aimDot:0.000} canUseThisFrame={_canUseThisFrame}.");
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

        private void ShowHoverTip(string prompt)
        {
            HUDManager hud = HUDManager.Instance;
            if (hud == null || hud.controlTipLines == null || hud.controlTipLines.Length == 0 || hud.controlTipLines[0] == null)
                return;

            if (!_tipActive)
            {
                _capturedTipText = hud.controlTipLines[0].text;
                _tipActive = true;
            }

            // Written only when the row differs, which also re-applies the prompt after another writer replaced it.
            if (!string.Equals(hud.controlTipLines[0].text, prompt, StringComparison.Ordinal))
                hud.controlTipLines[0].text = prompt;
            _activePrompt = prompt;
        }

        private void HideHoverTip()
        {
            HUDManager hud = HUDManager.Instance;
            if (hud != null && hud.controlTipLines != null && hud.controlTipLines.Length > 0 && hud.controlTipLines[0] != null)
                hud.controlTipLines[0].text = _capturedTipText ?? string.Empty;

            _capturedTipText = null;
            _activePrompt = null;
            _tipActive = false;
        }

        private void ShowHoverCursor(PlayerControllerB player, string prompt)
        {
            if (player == null)
                return;

            if (player.cursorIcon != null && player.grabItemIcon != null)
            {
                player.cursorIcon.sprite = player.grabItemIcon;
                player.cursorIcon.enabled = true;
            }
            if (player.cursorTip != null)
            {
                if (!string.Equals(player.cursorTip.text, prompt, StringComparison.Ordinal))
                    player.cursorTip.text = prompt;
            }
            _cursorActive = true;
            _activeCursorPrompt = prompt;
        }

        private void HideHoverCursor(PlayerControllerB player)
        {
            if (!_cursorActive)
                return;

            if (player != null)
            {
                if (player.cursorTip != null && string.Equals(player.cursorTip.text, _activeCursorPrompt, StringComparison.Ordinal))
                    player.cursorTip.text = string.Empty;
                if (player.cursorIcon != null && player.cursorIcon.sprite == player.grabItemIcon)
                    player.cursorIcon.enabled = false;
            }

            _activeCursorPrompt = null;
            _cursorActive = false;
        }

        private void ClearPromptState()
        {
            if (_tipActive)
                HideHoverTip();
            if (_cursorActive)
                HideHoverCursor(_lastPlayer);
        }

        private void OnDisable()
        {
            ClearPromptState();
            CancelPendingClaim(releaseServerClaim: true);
            DetachMainframeEvents();
            StopActiveSession("controller-disabled");
        }

        private void OnDestroy()
        {
            ClearPromptState();
            CancelPendingClaim(releaseServerClaim: true);
            DetachMainframeEvents();
            StopActiveSession("controller-destroyed");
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
