using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using GameNetcodeStuff;
using TMPro;
using UnityEngine;
using UnityEngine.Events;
using UnityEngine.EventSystems;
using UnityEngine.InputSystem;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Bindings;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCompany.Facility.Security;
using Y4NGZCompany.Facility.Stash;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// #1741 J: the physical mainframe's terminal. It shows the ship terminal's own screen - the live
    /// <see cref="Terminal.terminalUIScreen"/> subtree is cloned onto the mainframe's world-space
    /// canvas, its listeners silenced so nothing reaches <c>Terminal.OnSubmit</c> - and drives it with
    /// <see cref="MainframeTerminalFlow"/>. The clone reads the ship terminal once and never writes to
    /// it. When the ship terminal cannot be read, a stand-in is built from the 3270 font and the
    /// vanilla green, and that is logged once.
    /// </summary>
    internal sealed class MainframeTerminalPages : IMainframeTerminalPort
    {
        // The ship terminal canvas's own size (SampleSceneRelay: Canvas 640x480).
        internal const float VirtualWidth = 640f;
        internal const float VirtualHeight = 480f;

        private const float RefreshSeconds = 0.2f;
        private const float LockerCountSeconds = 2f;
        private const int TypewriterFrames = 30;
        private const int ScrollSettleFrames = 5;

        // Vanilla Terminal.screenText values (SampleSceneRelay), used by the stand-in only.
        private static readonly Color VanillaGreen = new Color(3f / 255f, 231f / 255f, 21f / 255f, 1f);
        private static readonly Color VanillaCaret = new Color(0f, 0.737f, 0.059f, 1f);
        private static readonly Color VanillaSelection = new Color(0f, 0.453f, 0.036f, 0.537f);
        private static readonly Color ScreenBlack = new Color(0.003f, 0.010f, 0.004f, 0.98f);

        // The vanilla text box inside the ship terminal's screen face, MainContainer/BlackCover
        // (SampleSceneRelay: 507x429.4 canvas units): the Text column starts 24.5 in from the face's left
        // and ends 48.6 short of its right (the scrollbar gutter included); the first line sits 8.8 under
        // the face's top and the viewport ends 10.8 above its bottom. The 640x480 screen is the mainframe
        // glass, i.e. the face, so the same fractions inset the text on it.
        private const float TextInsetLeft = 0.0483f * VirtualWidth;
        private const float TextInsetRight = 0.0959f * VirtualWidth;
        private const float TextInsetTop = 0.0205f * VirtualHeight;
        private const float TextInsetBottom = 0.0252f * VirtualHeight;
        // The vanilla scrollbar spans 0.939..0.979 of the BlackCover face's width: its right edge sits
        // this far in from the screen's right (-13.4, so x ~607..627 at its 20 width).
        private const float ScrollbarOffsetX = -(1f - 0.979f) * VirtualWidth;
        // Vanilla Text fontSize 15.6 (3270-Regular SDF: 17.0 units a line) shows 24 lines in the 409.8
        // units from the Text top to the viewport bottom; the mainframe size keeps those 24 lines in the
        // inset screen height (17.44).
        private const float VanillaFontSize = 15.6f;
        private const float VanillaVisibleTextHeight = 409.8f;
        private const float MainframeFontSize =
            VanillaFontSize * (VirtualHeight - TextInsetTop - TextInsetBottom) / VanillaVisibleTextHeight;

        private static readonly Dictionary<Type, FieldInfo[]> EventFieldCache = new Dictionary<Type, FieldInfo[]>();
        private static readonly int ActionCount = Enum.GetValues(typeof(MainframeAction)).Length;
        private static bool _presentationLogged;
        private static bool _eventSystemWarned;
        private static MainframeTerminalPages _activeSession;

        private readonly MainframeSupport _mainframe;
        private readonly MainframeAudio _audio;
        private readonly Action<string> _exitSession;
        private readonly Action<int, float> _keystroke;
        private readonly MainframeTerminalFlow _flow;
        private readonly MainframeActionState[] _states;
        private readonly MainframeActionDifficulty[] _difficulties;

        private RectTransform _root;
        private RectTransform _screen;
        private TMP_InputField _field;
        private TMP_Text _text;
        private Scrollbar _scrollbar;
        private MainframeCameraFeedViewer _cameraViewer;

        private string _body = string.Empty;
        private string _typed = string.Empty;
        private bool _writing;
        private int _renderedVersion = -1;
        private int _typewriterFrames;
        private int _scrollFrames;
        private float _nextRefresh;
        private float _nextLockerCount;
        private int _lockersSealed;
        private int _lockersTotal;
        // The vanilla Interact action the locked and menu pages name; kept once found.
        private InputAction _interactAction;
        private int _finger;

        private bool _session;
        private MainframeTerminalPage? _lastSoundedPage;
        private Camera _camera;
        private CursorLockMode _savedLockState;
        private bool _savedCursorVisible;
        private Vector2 _lastPointer;
        private MainframeTerminalInputState _input;
        private bool _speaking;
        private string _pendingExit;
        private bool _layoutVerifiedActive;

        internal MainframeTerminalPages(
            RectTransform canvas,
            MainframeSupport mainframe,
            MainframeAudio audio,
            Action<string> exitSession,
            Action<int, float> keystroke)
        {
            _mainframe = mainframe;
            _audio = audio;
            _exitSession = exitSession;
            _keystroke = keystroke;
            _flow = new MainframeTerminalFlow(this);
            _states = new MainframeActionState[ActionCount];
            _difficulties = new MainframeActionDifficulty[ActionCount];

            BuildRoot(canvas);
            if (!TryClonePresentation(out string reason))
                BuildStandIn(reason);
            _cameraViewer = new MainframeCameraFeedViewer(_screen);

            if (_mainframe != null)
            {
                _mainframe.ActionBegan += OnActionBegan;
                _mainframe.ActionAttempt += OnActionAttempt;
                _mainframe.BracketUsed += OnBracketUsed;
                _mainframe.ActionCompleted += OnActionCompleted;
                _mainframe.LockoutChanged += OnLockoutChanged;
            }

            Render(force: true);
        }

        internal MainframeTerminalPage Page => _flow.Page;

        /// <summary>True when the ship terminal's own screen was cloned; false for the stand-in.</summary>
        internal bool IsClone { get; private set; }

        internal void Dispose()
        {
            if (_mainframe != null)
            {
                _mainframe.ActionBegan -= OnActionBegan;
                _mainframe.ActionAttempt -= OnActionAttempt;
                _mainframe.BracketUsed -= OnBracketUsed;
                _mainframe.ActionCompleted -= OnActionCompleted;
                _mainframe.LockoutChanged -= OnLockoutChanged;
            }

            EndSession();
            _cameraViewer?.Dispose();
            _cameraViewer = null;
            if (_root != null)
                UnityEngine.Object.Destroy(_root.gameObject);
            _root = null;
        }

        /// <summary>Fits the 640x480 terminal screen inside the mainframe glass, centred, aspect kept.</summary>
        internal void Fit(Vector2 canvasSize)
        {
            if (_screen == null)
                return;

            float scale = Mathf.Min(canvasSize.x / VirtualWidth, canvasSize.y / VirtualHeight);
            _screen.localScale = new Vector3(scale, scale, 1f);
        }

        internal void BeginSession(Camera camera)
        {
            if (_session)
                return;

            _session = true;
            _activeSession = this;
            _pendingExit = null;
            _camera = camera;
            _typed = string.Empty;
            _lastSoundedPage = null;
            _savedLockState = Cursor.lockState;
            _savedCursorVisible = Cursor.visible;
            _flow.BeginSession(Time.unscaledTime, IsHacked(), IsLockedOut());
            _audio?.StartIdle();
            Render(force: true);
            Focus();
        }

        internal void EndSession()
        {
            if (!_session)
                return;

            _session = false;
            if (ReferenceEquals(_activeSession, this))
                _activeSession = null;
            _camera = null;
            _input.PointerTalk = false;
            SetSpeaking(false);
            _cameraViewer?.Deactivate();
            _flow.EndSession();
            _typed = string.Empty;
            _lastSoundedPage = null;
            if (_field != null)
            {
                if (_field.isFocused)
                    _field.DeactivateInputField();
                EventSystem eventSystem = EventSystem.current;
                if (eventSystem != null && eventSystem.currentSelectedGameObject == _field.gameObject)
                    eventSystem.SetSelectedGameObject(null);
            }

            RestoreCursorOnExit();
            _audio?.StopIdle();
            _audio?.PlayPowerOff();
            Render(force: true);
        }

        private void RestoreCursorOnExit()
        {
            PlayerControllerB localPlayer = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            bool menuOwnsCursor = StartOfRound.Instance == null
                || localPlayer == null
                || (localPlayer.quickMenuManager != null && localPlayer.quickMenuManager.isMenuOpen)
                || localPlayer.inTerminalMenu
                || localPlayer.isTypingChat
                || localPlayer.inSpecialMenu;
            if (menuOwnsCursor)
            {
                // Preserve an active menu's unlocked cursor; only replay saved state if it was unlocked.
                if (_savedLockState == CursorLockMode.None && _savedCursorVisible)
                {
                    Cursor.lockState = CursorLockMode.None;
                    Cursor.visible = true;
                }
                return;
            }

            Cursor.lockState = CursorLockMode.Locked;
            Cursor.visible = false;
        }

        internal void Tick()
        {
            if (_field == null)
                return;

            EnsureLayoutWhenActive();
            float now = Time.unscaledTime;
            _flow.Tick(now, IsHacked(), IsLockedOut());
            if (_cameraViewer != null && (_flow.Page == MainframeTerminalPage.Cameras || _session))
            {
                _cameraViewer.RefreshCameras(_flow);
                _cameraViewer.SyncSelectionInfo(_flow.CameraIndex);
            }
            if (_session)
                PollSession();

            Render(force: false);
            _cameraViewer?.Tick(
                _flow.Page == MainframeTerminalPage.Cameras,
                _flow.CameraIndex,
                _flow.CameraRevision,
                now);
            AdvanceTypewriter();
            SettleScroll();

            // LOGOUT asks to leave from inside the command handler; the session ends here, after
            // this frame's input is done with the page.
            if (_pendingExit != null)
            {
                string reason = _pendingExit;
                _pendingExit = null;
                if (_session)
                    _exitSession?.Invoke(reason);
            }
        }

        // ---- IMainframeTerminalPort -------------------------------------------------------

        MainframeActionState IMainframeTerminalPort.GetActionState(MainframeAction kind) =>
            _mainframe != null
                ? _mainframe.GetActionState(kind)
                : new MainframeActionState(MainframeActionAvailability.Unavailable, 0f, "OFFLINE");

        void IMainframeTerminalPort.RequestBeginAction(MainframeAction kind) => _mainframe?.RequestBeginAction(kind);

        void IMainframeTerminalPort.SubmitActionWord(MainframeAction kind, uint token, string word) =>
            _mainframe?.SubmitActionWord(kind, token, word);

        void IMainframeTerminalPort.UseBracket(MainframeAction kind, uint token, int bracketIndex) =>
            _mainframe?.UseBracket(kind, token, bracketIndex);

        void IMainframeTerminalPort.CancelAction(MainframeAction kind, uint token) => _mainframe?.CancelAction(kind, token);

        void IMainframeTerminalPort.ExitSession(string reason) => _pendingExit = string.IsNullOrEmpty(reason) ? "logout" : reason;

        // ---- Mainframe events -------------------------------------------------------------

        private void OnActionBegan(MainframeAction kind, uint token, int seed, MainframeActionDifficulty difficulty)
        {
            MainframePasswordBoard board;
            try
            {
                board = MainframePasswordBoard.Generate(seed, difficulty);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogError($"[LethalCCTV][MainframeTerminal] Could not build the {kind} board: {ex.Message}");
                return;
            }
            _flow.OnActionBegan(kind, token, board, difficulty, _mainframe.IsLocalActionSession(token));
            bool playedActionCue = false;
            if (_session && _audio != null)
            {
                _audio.PlayHackStart();
                playedActionCue = true;
            }
            Render(force: true, suppressTransitionSound: playedActionCue);
        }

        private void OnActionAttempt(MainframeAction kind, uint token, int attemptsLeft, int likeness, string word)
        {
            _flow.OnActionAttempt(kind, token, attemptsLeft, likeness, word);
            bool playedActionCue = false;
            if (_session && _audio != null)
            {
                _audio.PlayHackFail();
                playedActionCue = true;
            }
            Render(force: true, suppressTransitionSound: playedActionCue);
        }

        private void OnBracketUsed(MainframeAction kind, uint token, int bracketIndex, MainframeBracketEffect effect, int attemptsLeft)
        {
            _flow.OnBracketUsed(kind, token, bracketIndex, effect, attemptsLeft);
            bool playedActionCue = false;
            if (_session && _audio != null)
            {
                _audio.PlayHackProgress();
                playedActionCue = true;
            }
            Render(force: true, suppressTransitionSound: playedActionCue);
        }

        private void OnActionCompleted(MainframeAction kind, uint token, bool success, string resultText)
        {
            bool wasLive = _flow.Game != null && _flow.Game.Kind == kind && _flow.Game.Token == token;
            _flow.OnActionCompleted(kind, token, success, resultText, Time.unscaledTime);
            bool playedActionCue = false;
            if (wasLive && _session && _audio != null)
            {
                if (success)
                    _audio.PlayHackSuccess();
                else
                    _audio.PlayLockedOut();
                playedActionCue = true;
            }

            Render(force: true, suppressTransitionSound: playedActionCue);
        }

        private void OnLockoutChanged(float secondsRemaining)
        {
            _flow.OnLockoutChanged(secondsRemaining);
            Render(force: true);
        }

        // ---- Session input ----------------------------------------------------------------

        private void PollSession()
        {
            if (Cursor.lockState != CursorLockMode.None)
                Cursor.lockState = CursorLockMode.None;
            if (!Cursor.visible)
                Cursor.visible = true;

            Focus();
            if (_field.isFocused && _field.stringPosition != _field.text.Length)
                _field.MoveTextEnd(false);

            Keyboard keyboard = Keyboard.current;
            if (keyboard != null || _flow.Page == MainframeTerminalPage.Cameras)
            {
                int delta = 0;
                if (_flow.Page == MainframeTerminalPage.Cameras && _cameraViewer != null)
                {
                    delta = _cameraViewer.PollHorizontalCycleDelta(keyboard);
                }

                if (delta == 0 && keyboard != null)
                {
                    if (keyboard.upArrowKey.wasPressedThisFrame || keyboard.leftArrowKey.wasPressedThisFrame)
                        delta = -1;
                    else if (keyboard.downArrowKey.wasPressedThisFrame || keyboard.rightArrowKey.wasPressedThisFrame)
                        delta = 1;
                }

                if (delta != 0)
                {
                    _flow.MoveSelection(delta);
                    _cameraViewer?.SyncSelectionInfo(_flow.CameraIndex);
                    _keystroke?.Invoke(delta < 0 ? 2 : 3, 0.82f);
                    _audio?.PlayNavigate();
                    Render(force: true);
                }

                // The field reports Enter through onEndEdit while it has focus. Without focus (no
                // EventSystem, or the frame focus came back) the key is read here instead.
                if (keyboard != null
                    && !_field.isFocused
                    && (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame))
                    SubmitTyped();
            }

            PollPointer();
            PollIntercom();
        }

        private void Focus()
        {
            if (_field.isFocused)
                return;

            EventSystem eventSystem = EventSystem.current;
            if (eventSystem == null)
            {
                if (!_eventSystemWarned)
                {
                    _eventSystemWarned = true;
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV][MainframeTerminal] No active EventSystem; typing is unavailable, arrows, Enter and the mouse still work.");
                }
                return;
            }

            if (eventSystem.currentSelectedGameObject != _field.gameObject)
                eventSystem.SetSelectedGameObject(_field.gameObject);
            _field.ActivateInputField();
        }

        private char ValidateInput(string text, int charIndex, char addedChar)
        {
            if (!_session)
                return '\0';

            char upper = char.ToUpperInvariant(addedChar);
            if (!MainframeTerminalCommands.IsAllowed(_flow.Page, upper))
                return '\0';
            if (charIndex < _body.Length + MainframeTerminalScreens.Prompt.Length)
                return '\0';
            if (_typed.Length >= MainframeTerminalCommands.MaxInputLength)
                return '\0';
            return upper;
        }

        /// <summary>
        /// The field holds page + prompt + what was typed, as the ship terminal does. Any edit that is
        /// not at the prompt (a backspace into the page, a selection deleted) is put back.
        /// </summary>
        private void OnFieldChanged(string value)
        {
            if (_writing)
                return;

            string prefix = _body + MainframeTerminalScreens.Prompt;
            string typed = value != null && value.StartsWith(prefix, StringComparison.Ordinal)
                ? value.Substring(prefix.Length)
                : _typed;
            string clean = CleanTyped(typed, _flow.Page);
            bool changed = !string.Equals(clean, _typed, StringComparison.Ordinal);
            string previous = _typed;
            _typed = clean;
            if (!string.Equals(value, prefix + clean, StringComparison.Ordinal))
                WriteField();

            if (changed)
            {
                _finger = (_finger + 1) % 5;
                _keystroke?.Invoke(_finger, 0.9f);
                if (MainframeAudioPolicy.ShouldStrikeTyping(_session, previous, clean))
                    _audio?.PlayTyping();
            }
        }

        /// <summary>Enter submits. Escape and a lost focus do not: Escape is the session's exit, and
        /// focus is taken back on the next frame.</summary>
        private void OnFieldEndEdit(string value)
        {
            if (!_session)
                return;

            Keyboard keyboard = Keyboard.current;
            if (_field.wasCanceled || keyboard == null || keyboard.escapeKey.wasPressedThisFrame)
                return;

            if (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame)
                SubmitTyped();
        }

        private void SubmitTyped()
        {
            // TMP's end-edit and the unfocused fallback can observe the same Enter frame.
            if (!_input.TryConsumeEnter(Time.frameCount))
                return;

            string typed = _typed;
            _typed = string.Empty;
            _keystroke?.Invoke(5, 1.3f);
            _flow.Submit(typed, Time.unscaledTime);
            bool playedActionCue = false;
            if (_session && _flow.Page != MainframeTerminalPage.Game && _audio != null)
            {
                _audio.PlaySelect();
                playedActionCue = true;
            }
            Render(force: true, suppressTransitionSound: playedActionCue);
            WriteField();
        }

        private void PollPointer()
        {
            Mouse mouse = Mouse.current;
            if (mouse == null || _camera == null || _text == null)
            {
                _input.PointerTalk = false;
                return;
            }

            Vector2 pointer = mouse.position.ReadValue();
            bool moved = (pointer - _lastPointer).sqrMagnitude > 0.25f;
            bool pressed = mouse.leftButton.wasPressedThisFrame;
            bool held = mouse.leftButton.isPressed;
            if (!_input.ShouldPollPointer(moved, pressed, held))
                return;

            _lastPointer = pointer;
            string link = LinkUnderPointer(pointer);
            _input.PointerTalk = held && link == MainframeTerminalFlow.TalkLinkId && _flow.Page == MainframeTerminalPage.Intercom;

            if (pressed && link != null)
            {
                _keystroke?.Invoke(5, 1.1f);
                _flow.ActivateLink(link, Time.unscaledTime);
                Render(force: true);
            }
            else if (moved && link != null && _flow.SelectLink(link))
            {
                Render(force: true);
            }
        }

        /// <summary>
        /// The gameplay camera draws into the HUD's render texture, which fills the window, so the
        /// pointer's place in the window is its place in the camera's viewport. TMP then finds the
        /// link under that point in the camera's own pixels.
        /// </summary>
        private string LinkUnderPointer(Vector2 pointer)
        {
            if (Screen.width <= 0 || Screen.height <= 0)
                return null;

            Vector3 viewport = new Vector3(pointer.x / Screen.width, pointer.y / Screen.height, 0f);
            if (viewport.x < 0f || viewport.x > 1f || viewport.y < 0f || viewport.y > 1f)
                return null;

            Vector3 cameraPoint = _camera.ViewportToScreenPoint(viewport);
            int index = TMP_TextUtilities.FindIntersectingLink(_text, cameraPoint, _camera);
            if (index < 0 || _text.textInfo == null || index >= _text.textInfo.linkCount)
                return null;

            return _text.textInfo.linkInfo[index].GetLinkID();
        }

        /// <summary>The global key-up re-reads the keyboard source of this terminal; a canceled
        /// callback with the key still down (action disabled or re-armed) must not end the hold.</summary>
        internal static bool TryReleaseIntercomKey()
        {
            MainframeTerminalPages active = _activeSession;
            if (active == null || !active._session)
                return false;

            bool onPage = active._flow.Page == MainframeTerminalPage.Intercom;
            active.SetSpeaking(active._input.IsSpeaking(onPage, IsTalkKeyHeld(onPage)));
            return true;
        }

        /// <summary>#577 intercom: one held level per poll - the push-to-talk key, or a held click on
        /// the PA status link, while the INTERCOM page shows. SetSpeaking turns level changes into
        /// one start and one stop. Leaving the page releases both sources.</summary>
        private void PollIntercom()
        {
            bool onPage = _flow.Page == MainframeTerminalPage.Intercom;
            SetSpeaking(_input.IsSpeaking(onPage, IsTalkKeyHeld(onPage)));
        }

        /// <summary>The rebindable action while it reports pressed, else a keyboard key bound to it
        /// still physically down, so an action transiently disabled while the key stays down does
        /// not read as a release, and a rebound key replaces V.</summary>
        private static bool IsTalkKeyHeld(bool onPage)
        {
            if (!onPage)
                return false;
            return MonitorFocus.IsWalkiePushToTalkHeld() || MonitorFocus.IsWalkiePushToTalkKeyDown();
        }

        private void SetSpeaking(bool speaking)
        {
            if (_speaking == speaking)
                return;

            _speaking = speaking;
            CCTVWalkieTalkieBridge.SetLocalSpeaking(speaking, CctvVoiceRoute.PublicAddress);
            SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV][MainframeTerminal] INTERCOM speaking={speaking}.");
            Render(force: true);
        }

        // ---- Rendering --------------------------------------------------------------------

        private void Render(bool force, bool suppressTransitionSound = false)
        {
            if (_field == null)
                return;

            float now = Time.unscaledTime;
            bool pageChanged = _flow.PageVersion != _renderedVersion;
            if (!force && !pageChanged && now < _nextRefresh)
                return;

            _nextRefresh = now + RefreshSeconds;
            string body = MainframeTerminalScreens.Build(_flow, BuildSnapshot(now));
            if (pageChanged)
            {
                _renderedVersion = _flow.PageVersion;
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][MainframeTerminal] page={_flow.Page} session={_session} hacked={_flow.Hacked}.");
                _typed = string.Empty;
                StartTypewriter();
                if (_session && _audio != null && MainframeAudioPolicy.ShouldPlayTransition(_lastSoundedPage, _flow.Page, suppressTransitionSound))
                    _audio.PlayScreenTransition();
                if (_session)
                    _lastSoundedPage = _flow.Page;
            }
            else if (string.Equals(body, _body, StringComparison.Ordinal))
            {
                return;
            }

            _body = body;
            WriteField();
        }

        private void WriteField()
        {
            _writing = true;
            try
            {
                _field.SetTextWithoutNotify(_body + MainframeTerminalScreens.Prompt + _typed);
            }
            finally
            {
                _writing = false;
            }

            if (_field.isFocused)
                _field.MoveTextEnd(false);
            _scrollFrames = ScrollSettleFrames;
        }

        // The ship terminal's reveal (Terminal.loadTextAnimation): two more lines a frame for 30
        // frames, then everything.
        private void StartTypewriter()
        {
            _text.maxVisibleLines = 0;
            _typewriterFrames = TypewriterFrames;
        }

        private void AdvanceTypewriter()
        {
            if (_typewriterFrames <= 0)
                return;

            _typewriterFrames--;
            _text.maxVisibleLines = _typewriterFrames == 0 ? 100 : _text.maxVisibleLines + 2;
        }

        // The ship terminal keeps its prompt in view by pinning the scrollbar to the bottom for a
        // few frames after a write (Terminal.forceScrollbarDown).
        private void SettleScroll()
        {
            if (_scrollFrames <= 0 || _scrollbar == null)
                return;

            _scrollFrames--;
            _scrollbar.value = 0f;
        }

        private MainframeTerminalSnapshot BuildSnapshot(float now)
        {
            if (now >= _nextLockerCount)
            {
                _nextLockerCount = now + LockerCountSeconds;
                CountLockers();
            }

            for (int i = 0; i < ActionCount; i++)
            {
                var kind = (MainframeAction)i;
                _states[i] = ((IMainframeTerminalPort)this).GetActionState(kind);
                _difficulties[i] = _mainframe != null ? _mainframe.GetDifficulty(kind) : MainframeActionDifficulty.Hard;
            }

            _cameraViewer?.SyncSelectionInfo(_flow.CameraIndex);
            SecurityProfile profile = CctvSecurityState.Current;
            return new MainframeTerminalSnapshot
            {
                MoonName = StartOfRound.Instance != null && StartOfRound.Instance.currentLevel != null
                    ? StartOfRound.Instance.currentLevel.PlanetName
                    : null,
                InteractKey = BindingLabel.Of(_interactAction ??= BindingLabel.Vanilla("Interact")),
                TalkKey = BindingLabel.Of(MonitorFocus.GetFocusAction(MonitorFocus.FocusAction.WalkiePushToTalk)),
                SecurityKnown = profile.Known,
                SecurityActive = profile.Active,
                SecurityShutdown = profile.Shutdown,
                SecurityOff = profile.SecurityOff,
                HeatTier = profile.HeatTier,
                CapTier = profile.CapTier,
                LockersSealed = _lockersSealed,
                LockersTotal = _lockersTotal,
                LockoutSeconds = _mainframe != null ? _mainframe.LockoutRemaining : 0f,
                PaLive = Y4NGZCompany.Facility.Cameras.CctvIntercomPa.IsLocalTransmitting,
                PaSpeakers = Y4NGZCompany.Facility.Cameras.CctvIntercomPa.SpeakerCount,
                CameraCount = _cameraViewer != null ? _cameraViewer.CameraCount : _flow.CameraCount,
                CameraIndex = _flow.CameraIndex,
                CameraLabel = _cameraViewer != null ? _cameraViewer.CurrentCameraLabel : string.Empty,
                CameraRoom = _cameraViewer != null ? _cameraViewer.CurrentCameraRoom : string.Empty,
                CameraSignalLost = _cameraViewer != null && _cameraViewer.CurrentCameraSignalLost,
                Actions = _states,
                Difficulties = _difficulties,
                Codes = _mainframe != null ? _mainframe.StashCodes : null
            };
        }

        private void CountLockers()
        {
            // Reuse CctvTargetRegistry.Stashes instead of scanning the entire scene every 2 s.
            CctvTargetRegistry.Stashes.Prune();
            int count = CctvTargetRegistry.Stashes.Count;
            _lockersTotal = count;
            _lockersSealed = 0;
            for (int i = 0; i < count; i++)
            {
                CompanyStashController stash = CctvTargetRegistry.Stashes[i];
                if (stash != null && !stash.IsUnlocked)
                    _lockersSealed++;
            }
        }

        private bool IsHacked() => _mainframe != null && _mainframe.IsHacked;

        private bool IsLockedOut() => _mainframe != null && _mainframe.IsLockedOut;

        private static string CleanTyped(string typed, MainframeTerminalPage page)
        {
            if (string.IsNullOrEmpty(typed))
                return string.Empty;

            var sb = new StringBuilder(Math.Min(typed.Length, MainframeTerminalCommands.MaxInputLength));
            foreach (char c in typed)
            {
                char upper = char.ToUpperInvariant(c);
                if (!MainframeTerminalCommands.IsAllowed(page, upper))
                    continue;
                sb.Append(upper);
                if (sb.Length == MainframeTerminalCommands.MaxInputLength)
                    break;
            }

            return sb.ToString();
        }

        // ---- Presentation -----------------------------------------------------------------

        private void BuildRoot(RectTransform canvas)
        {
            if (canvas != null)
            {
                if (!canvas.gameObject.activeSelf)
                    canvas.gameObject.SetActive(true);
                if (canvas.sizeDelta.x <= 0f || canvas.sizeDelta.y <= 0f)
                    canvas.sizeDelta = new Vector2(VirtualWidth, VirtualHeight);
            }

            var root = new GameObject("MainframeTerminal", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            _root = root.GetComponent<RectTransform>();
            _root.SetParent(canvas, false);
            _root.anchorMin = Vector2.zero;
            _root.anchorMax = Vector2.one;
            _root.offsetMin = Vector2.zero;
            _root.offsetMax = Vector2.zero;
            Image back = root.GetComponent<Image>();
            back.color = ScreenBlack;
            back.raycastTarget = false;
            root.SetActive(true);
        }

        private bool TryClonePresentation(out string reason)
        {
            reason = null;
            Terminal terminal = UnityEngine.Object.FindObjectOfType<Terminal>();
            if (terminal == null)
            {
                reason = "no ship Terminal in the scene";
                return false;
            }

            Canvas source = terminal.terminalUIScreen;
            TMP_InputField sourceField = terminal.screenText;
            if (source == null || sourceField == null)
            {
                reason = "Terminal.terminalUIScreen or Terminal.screenText is missing";
                return false;
            }

            string fieldPath = RelativePath(source.transform, sourceField.transform);
            if (fieldPath == null)
            {
                reason = "Terminal.screenText is not under Terminal.terminalUIScreen";
                return false;
            }

            string scrollbarPath = terminal.scrollBarVertical != null
                ? RelativePath(source.transform, terminal.scrollBarVertical.transform)
                : null;

            // Cloned under an inactive holder, so no cloned component wakes before it is stripped.
            var holder = new GameObject("MainframeTerminalCloneHolder", typeof(RectTransform));
            holder.SetActive(false);
            holder.transform.SetParent(_root, false);
            GameObject clone = null;
            try
            {
                clone = UnityEngine.Object.Instantiate(source.gameObject, holder.transform, false);
                clone.name = "MainframeTerminalScreen";
                Transform fieldTransform = fieldPath.Length == 0 ? clone.transform : clone.transform.Find(fieldPath);
                TMP_InputField field = fieldTransform != null ? fieldTransform.GetComponent<TMP_InputField>() : null;
                if (field == null || field.textComponent == null || field.textViewport == null)
                {
                    reason = "the cloned screen has no input field with a text area at '" + fieldPath + "'";
                    UnityEngine.Object.Destroy(clone);
                    return false;
                }

                Transform scrollbarTransform = scrollbarPath != null ? clone.transform.Find(scrollbarPath) : null;
                string stripped = StripComponents(clone);
                int silenced = SilenceEvents(clone);
                string hidden = IsolateFieldBranch(clone.transform, fieldTransform, scrollbarTransform);
                int groupsShown = ShowTextWay(clone.transform, field.textComponent.transform);

                clone.transform.SetParent(_root, false);
                _screen = (RectTransform)clone.transform;
                _screen.gameObject.SetActive(true);
                PlaceScreen(_screen);
                _scrollbar = scrollbarTransform != null ? scrollbarTransform.GetComponent<Scrollbar>() : null;
                ConfigureField(field);
                NormaliseTerminalLayout(_screen, field, scrollbarTransform as RectTransform, fromShipTerminal: true);
                _layoutVerifiedActive = _screen.gameObject.activeInHierarchy;
                IsClone = true;

                if (!_presentationLogged)
                {
                    _presentationLogged = true;
                    SurveillanceBootstrap.Log?.LogInfo(
                        "[LethalCCTV][MainframeTerminal] Cloned the ship terminal screen " +
                        $"'{RelativePath(terminal.transform.root, source.transform) ?? source.name}': field='{fieldPath}', " +
                        $"scrollbar='{scrollbarPath ?? "<none>"}', hidden=[{hidden}], stripped=[{stripped}], " +
                        $"silenced persistent listeners={silenced}, groups shown={groupsShown}, font='{(_text.font != null ? _text.font.name : "<none>")}'.");
                }

                return true;
            }
            catch (Exception ex)
            {
                reason = "clone failed: " + ex.Message;
                if (clone != null)
                    UnityEngine.Object.Destroy(clone);
                _screen = null;
                _field = null;
                _text = null;
                _scrollbar = null;
                return false;
            }
            finally
            {
                UnityEngine.Object.Destroy(holder);
            }
        }

        /// <summary>The stand-in screen: the ship terminal's field shape, built from the 3270 font and the
        /// vanilla colours, laid out by the same <see cref="NormaliseTerminalLayout"/> as the clone.</summary>
        private void BuildStandIn(string reason)
        {
            var screen = new GameObject("MainframeTerminalScreen", typeof(RectTransform));
            screen.SetActive(false);
            _screen = screen.GetComponent<RectTransform>();
            _screen.SetParent(_root, false);
            PlaceScreen(_screen);

            var fieldObject = new GameObject("InputField (TMP)", typeof(RectTransform));
            RectTransform fieldRect = fieldObject.GetComponent<RectTransform>();
            fieldRect.SetParent(_screen, false);

            var areaObject = new GameObject("Text Area", typeof(RectTransform), typeof(RectMask2D));
            RectTransform areaRect = areaObject.GetComponent<RectTransform>();
            areaRect.SetParent(fieldRect, false);

            var textObject = new GameObject("Text", typeof(RectTransform), typeof(CanvasRenderer), typeof(TextMeshProUGUI));
            textObject.transform.SetParent(areaRect, false);
            TextMeshProUGUI text = textObject.GetComponent<TextMeshProUGUI>();
            if (CctvVanillaFont.TryGetSdf3270("mainframe-terminal", out TMP_FontAsset font))
                text.font = font;
            text.color = VanillaGreen;
            text.alignment = TextAlignmentOptions.BottomLeft;
            text.raycastTarget = false;

            TMP_InputField field = fieldObject.AddComponent<TMP_InputField>();
            field.textViewport = areaRect;
            field.textComponent = text;
            field.customCaretColor = true;
            field.caretColor = VanillaCaret;
            field.caretWidth = 2;
            field.caretBlinkRate = 4f;
            field.selectionColor = VanillaSelection;
            ConfigureField(field);
            screen.SetActive(true);
            NormaliseTerminalLayout(_screen, field, null, fromShipTerminal: false);
            _layoutVerifiedActive = _screen.gameObject.activeInHierarchy;
            IsClone = false;

            if (!_presentationLogged)
            {
                _presentationLogged = true;
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][MainframeTerminal] Ship terminal screen unavailable ({reason}); built a stand-in from " +
                    $"'{(text.font != null ? text.font.name : "TMP default")}' and #03E715.");
            }
        }

        private static void PlaceScreen(RectTransform screen)
        {
            screen.anchorMin = new Vector2(0.5f, 0.5f);
            screen.anchorMax = new Vector2(0.5f, 0.5f);
            screen.pivot = new Vector2(0.5f, 0.5f);
            screen.sizeDelta = new Vector2(VirtualWidth, VirtualHeight);
            screen.anchoredPosition3D = Vector3.zero;
            screen.localRotation = Quaternion.identity;
            screen.localScale = Vector3.one;
        }

        private void EnsureLayoutWhenActive()
        {
            if (_layoutVerifiedActive || _screen == null || _field == null || !_screen.gameObject.activeInHierarchy)
                return;

            _layoutVerifiedActive = true;
            NormaliseTerminalLayout(
                _screen,
                _field,
                _scrollbar != null ? _scrollbar.transform as RectTransform : null,
                fromShipTerminal: IsClone,
                logLayout: false);
            Render(force: true);
        }

        /// <summary>Lays the terminal text (and the clone's scrollbar) out on the 640x480 screen from the
        /// vanilla proportions alone, for the clone and the stand-in alike: no rect, scale, font size or
        /// spacing the live ship terminal carried (another mod's included) survives. Logs the inherited
        /// and the new layout once per screen.</summary>
        private static void NormaliseTerminalLayout(
            RectTransform root,
            TMP_InputField field,
            RectTransform scrollbar,
            bool fromShipTerminal,
            bool logLayout = true)
        {
            if (!root.gameObject.activeSelf)
                root.gameObject.SetActive(true);
            if (root.sizeDelta.x <= 0f || root.sizeDelta.y <= 0f)
                PlaceScreen(root);

            TMP_Text text = field.textComponent;
            RectTransform fieldRect = (RectTransform)field.transform;
            RectTransform viewport = (RectTransform)fieldRect.parent;
            RectTransform area = field.textViewport;
            if (!fieldRect.gameObject.activeSelf)
                fieldRect.gameObject.SetActive(true);
            if (area != null && !area.gameObject.activeSelf)
                area.gameObject.SetActive(true);
            if (text != null && !text.gameObject.activeSelf)
                text.gameObject.SetActive(true);

            string inherited = logLayout && fromShipTerminal ? DescribeTerminalLayout(root, field) : "none";

            // MainContainer, Scroll View and the Viewport cover the whole screen; the ScrollRect still
            // narrows the Viewport by its scrollbar while the text overflows.
            for (Transform node = viewport; node != null && node != root; node = node.parent)
            {
                if (!node.gameObject.activeSelf)
                    node.gameObject.SetActive(true);
                var rect = (RectTransform)node;
                Reset(rect, Vector2.zero, Vector2.one, node == viewport ? new Vector2(0f, 1f) : new Vector2(0.5f, 0.5f));
                rect.sizeDelta = Vector2.zero;
            }

            // The vanilla scrollbar rect, moved in to the vanilla face position on the screen.
            if (scrollbar != null)
            {
                if (!scrollbar.gameObject.activeSelf)
                    scrollbar.gameObject.SetActive(true);
                Reset(scrollbar, new Vector2(1f, 0f), Vector2.one, Vector2.one);
                scrollbar.sizeDelta = new Vector2(20f, -17f);
                scrollbar.anchoredPosition = new Vector2(ScrollbarOffsetX, 0f);
            }

            // #2125: flush stretched rects before reading RectTransform.rect on a screen cloned from an
            // unopened (inactive) ship terminal, and fall back to known 640x480 virtual dimensions if an
            // ancestor is not active in hierarchy yet so the field/viewport never collapses to 0x0 black.
            if (root.gameObject.activeInHierarchy)
            {
                Canvas.ForceUpdateCanvases();
                LayoutRebuilder.ForceRebuildLayoutImmediate(root);
            }

            SpanWidthFromTop(fieldRect, new Vector2(0f, 1f), VirtualHeight);
            Reset(area, Vector2.zero, Vector2.one, new Vector2(0.5f, 0.5f));
            area.offsetMin = new Vector2(TextInsetLeft, TextInsetBottom);
            area.offsetMax = new Vector2(-TextInsetRight, -TextInsetTop);

            if (root.gameObject.activeInHierarchy)
                LayoutRebuilder.ForceRebuildLayoutImmediate(fieldRect);

            SpanWidthFromTop(
                text.rectTransform,
                new Vector2(0.5f, 1f),
                Mathf.Max(1f, VirtualHeight - TextInsetTop - TextInsetBottom));

            text.enableAutoSizing = false;
            text.fontStyle = FontStyles.Normal;
            // Vanilla is Left/Top; the stand-in keeps its own BottomLeft.
            if (fromShipTerminal)
                text.alignment = TextAlignmentOptions.TopLeft;
            text.lineSpacing = 0f;
            text.characterSpacing = 0f;
            text.wordSpacing = 0f;
            text.paragraphSpacing = 0f;
            text.fontSize = MainframeFontSize;
            // Vanilla's margin is zero; a ship-terminal session restyle must not come along.
            text.margin = Vector4.zero;

            if (root.gameObject.activeInHierarchy)
                LayoutRebuilder.ForceRebuildLayoutImmediate(root);

            if (logLayout)
            {
                Rect rootRect = root.rect;
                float rootW = rootRect.width > 0.5f ? rootRect.width : VirtualWidth;
                float rootH = rootRect.height > 0.5f ? rootRect.height : VirtualHeight;
                SurveillanceBootstrap.Log?.LogInfo(FormattableString.Invariant(
                    $"[LethalCCTV][MainframeTerminal] Terminal layout (root units): source={(fromShipTerminal ? "clone" : "stand-in")} ") +
                    FormattableString.Invariant($"root={rootW:0}x{rootH:0} inherited {inherited} -> {DescribeTerminalLayout(root, field)}"));
            }

            static void Reset(RectTransform rect, Vector2 anchorMin, Vector2 anchorMax, Vector2 pivot)
            {
                rect.localRotation = Quaternion.identity;
                rect.localScale = Vector3.one;
                rect.anchorMin = anchorMin;
                rect.anchorMax = anchorMax;
                rect.pivot = pivot;
                rect.anchoredPosition3D = Vector3.zero;
            }

            // Full parent width from the parent's top. A ContentSizeFitter (the clone's field and Text)
            // gets the vanilla fit and sets the height to the text on the next layout pass; until then it
            // is the parent's height, the box the log reports. Without one (the stand-in) the rect fills
            // its parent.
            static void SpanWidthFromTop(RectTransform rect, Vector2 pivot, float fallbackParentHeight)
            {
                ContentSizeFitter fitter = rect.GetComponent<ContentSizeFitter>();
                bool fitted = fitter != null;
                if (fitted)
                {
                    fitter.enabled = true;
                    fitter.horizontalFit = ContentSizeFitter.FitMode.Unconstrained;
                    fitter.verticalFit = ContentSizeFitter.FitMode.PreferredSize;
                }

                Reset(rect, fitted ? new Vector2(0f, 1f) : Vector2.zero, Vector2.one, pivot);
                float parentHeight = rect.parent is RectTransform parentRect ? parentRect.rect.height : 0f;
                if (parentHeight <= 0.5f)
                    parentHeight = fallbackParentHeight;
                rect.sizeDelta = new Vector2(0f, fitted ? parentHeight : 0f);
            }
        }

        /// <summary>The field's layout in screen units, origin at the screen's top-left, y down: font size,
        /// the content box (the field's parent: the scroll viewport, or the stand-in's screen), the Text
        /// box, and the lines (Text top to content bottom, as the vanilla 24 are counted) and columns the
        /// font fits in it.</summary>
        private static string DescribeTerminalLayout(RectTransform root, TMP_InputField field)
        {
            TMP_Text text = field.textComponent;
            Rect content = InRoot(root, (RectTransform)field.transform.parent);
            Rect box = InRoot(root, text.rectTransform);
            float lines = float.NaN;
            float cols = float.NaN;
            TMP_FontAsset font = text.font;
            if (font != null && font.faceInfo.pointSize > 0)
            {
                var face = font.faceInfo;
                float scale = text.fontSize / face.pointSize * face.scale;
                lines = Mathf.Floor((content.yMax - box.yMin) / (face.lineHeight * scale));
                if (font.characterLookupTable.TryGetValue('A', out TMP_Character glyph) && glyph.glyph != null)
                    cols = Mathf.Floor(box.width / (glyph.glyph.metrics.horizontalAdvance * scale));
            }

            return FormattableString.Invariant(
                $"font={text.fontSize:0.00} autosize={text.enableAutoSizing} content={content.x:0.0},{content.y:0.0},{content.width:0.0},{content.height:0.0} ") +
                FormattableString.Invariant(
                    $"text={box.x:0.0},{box.y:0.0},{box.width:0.0},{box.height:0.0} lines~={lines:0} cols~={cols:0}");

            static Rect InRoot(RectTransform root, RectTransform rect)
            {
                var corners = new Vector3[4];
                rect.GetWorldCorners(corners);
                Vector3 min = root.InverseTransformPoint(corners[0]);
                Vector3 max = root.InverseTransformPoint(corners[2]);
                Rect frame = root.rect;
                return new Rect(min.x - frame.xMin, frame.yMax - max.y, max.x - min.x, max.y - min.y);
            }
        }

        private void ConfigureField(TMP_InputField field)
        {
            _field = field;
            _text = field.textComponent;

            field.onEndEdit = new TMP_InputField.SubmitEvent();
            field.onSubmit = new TMP_InputField.SubmitEvent();
            field.onValueChanged = new TMP_InputField.OnChangeEvent();
            field.onSelect = new TMP_InputField.SelectionEvent();
            field.onDeselect = new TMP_InputField.SelectionEvent();
            field.onValidateInput = ValidateInput;
            field.onValueChanged.AddListener(OnFieldChanged);
            field.onEndEdit.AddListener(OnFieldEndEdit);

            field.lineType = TMP_InputField.LineType.SingleLine;
            field.characterLimit = 0;
            field.readOnly = false;
            field.interactable = true;
            field.richText = true;
            field.isRichTextEditingAllowed = false;
            field.restoreOriginalTextOnEscape = false;
            field.onFocusSelectAll = false;

            // Set by Terminal.BeginUsingTerminal on the ship; the scene value is off.
            _text.enableWordWrapping = true;
            _text.richText = true;
            // The board's filler includes '\', which TMP would otherwise read as an escape.
            _text.parseCtrlCharacters = false;
        }

        /// <summary>Removes everything that is not plain UI: animators, the video player, audio,
        /// the nested canvas and its raycaster, and any component another mod added.</summary>
        private static string StripComponents(GameObject root)
        {
            var removed = new SortedDictionary<string, int>(StringComparer.Ordinal);
            // Two passes in reverse order: pass 0 strips dependants (e.g. CanvasScaler, GraphicRaycaster)
            // while deferring Canvas so Unity never logs "Can't remove Canvas because ... depends on it";
            // pass 1 strips Canvas and any remaining deferred base components.
            for (int pass = 0; pass < 2; pass++)
            {
                Component[] components = root.GetComponentsInChildren<Component>(true);
                for (int i = components.Length - 1; i >= 0; i--)
                {
                    Component component = components[i];
                    if (component == null || IsPlainUi(component))
                        continue;
                    if (pass == 0 && component is Canvas)
                        continue;

                    string name = component.GetType().Name;
                    try
                    {
                        UnityEngine.Object.DestroyImmediate(component);
                        if (component == null)
                        {
                            removed.TryGetValue(name, out int count);
                            removed[name] = count + 1;
                        }
                    }
                    catch (Exception)
                    {
                        // Still required by something removed in the second pass.
                    }
                }
            }

            var sb = new StringBuilder();
            foreach (KeyValuePair<string, int> entry in removed)
            {
                if (sb.Length > 0)
                    sb.Append(", ");
                sb.Append(entry.Key);
                if (entry.Value > 1)
                    sb.Append(" x").Append(entry.Value);
            }

            return sb.ToString();
        }

        private static bool IsPlainUi(Component component) =>
            component is Transform
            || component is CanvasRenderer
            || component is Graphic
            || component is TMP_InputField
            || component is Mask
            || component is RectMask2D
            || component is CanvasGroup
            || component is ContentSizeFitter
            || component is LayoutElement
            || component is ScrollRect
            || component is Scrollbar;

        /// <summary>Turns off every persistent listener the scene wired (the ship field's
        /// onEndEdit -> Terminal.OnSubmit and onValueChanged -> Terminal.TextChanged among them) and
        /// drops runtime listeners, on every UnityEvent of every cloned component.</summary>
        internal static int SilenceEvents(GameObject root)
        {
            int silenced = 0;
            foreach (MonoBehaviour behaviour in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (behaviour == null)
                    continue;

                foreach (FieldInfo field in EventFieldsOf(behaviour.GetType()))
                {
                    if (!(field.GetValue(behaviour) is UnityEventBase unityEvent))
                        continue;

                    int persistent = unityEvent.GetPersistentEventCount();
                    for (int i = 0; i < persistent; i++)
                        unityEvent.SetPersistentListenerState(i, UnityEventCallState.Off);
                    silenced += persistent;
                    unityEvent.RemoveAllListeners();
                }
            }

            return silenced;
        }

        private static FieldInfo[] EventFieldsOf(Type type)
        {
            if (EventFieldCache.TryGetValue(type, out FieldInfo[] cached))
                return cached;

            var fields = new List<FieldInfo>();
            for (Type current = type; current != null && current != typeof(MonoBehaviour); current = current.BaseType)
            {
                foreach (FieldInfo field in current.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
                {
                    if (typeof(UnityEventBase).IsAssignableFrom(field.FieldType))
                        fields.Add(field);
                }
            }

            cached = fields.ToArray();
            EventFieldCache[type] = cached;
            return cached;
        }

        /// <summary>Leaves only the way to the text field and its scrollbar showing. That way is
        /// switched on, the cloned screen included: vanilla keeps the ship terminal's canvas off
        /// unless the local player is typing at it (Terminal.Start and Terminal.QuitTerminal,
        /// through waitUntilFrameEndToSetActive), and a copy left off shows a black glass and never
        /// builds its text. Every other branch is hidden: the credits readout and its highlight
        /// boxes, the picture container, the broadcast-code animation and the cover. Returns the
        /// hidden names.</summary>
        private static string IsolateFieldBranch(Transform root, Transform field, Transform scrollbar)
        {
            var hidden = new StringBuilder();
            for (Transform keep = field; keep != null && keep != root; keep = keep.parent)
            {
                keep.gameObject.SetActive(true);
                Transform parent = keep.parent;
                if (parent == null)
                    break;

                for (int i = 0; i < parent.childCount; i++)
                {
                    Transform sibling = parent.GetChild(i);
                    if (sibling == keep || (scrollbar != null && (sibling == scrollbar || scrollbar.IsChildOf(sibling))))
                        continue;
                    if (!sibling.gameObject.activeSelf)
                        continue;

                    sibling.gameObject.SetActive(false);
                    if (hidden.Length > 0)
                        hidden.Append(", ");
                    hidden.Append(sibling.name);
                }
            }

            root.gameObject.SetActive(true);
            TMP_InputField input = field != null ? field.GetComponent<TMP_InputField>() : null;
            if (input != null)
            {
                if (input.textViewport != null)
                    input.textViewport.gameObject.SetActive(true);
                if (input.textComponent != null)
                    input.textComponent.gameObject.SetActive(true);
            }
            for (Transform sbNode = scrollbar; sbNode != null && sbNode != root; sbNode = sbNode.parent)
                sbNode.gameObject.SetActive(true);
            return hidden.ToString();
        }

        /// <summary>Makes every CanvasGroup from the text up to the copy's root opaque and interactable,
        /// and returns how many it changed. A ship-terminal session can leave a group on the text's way
        /// transparent or locked, and the copy would keep it. The scrollbar's own group is left alone.</summary>
        private static int ShowTextWay(Transform root, Transform text)
        {
            int changed = 0;
            for (Transform node = text; node != null; node = node.parent)
            {
                foreach (CanvasGroup group in node.GetComponents<CanvasGroup>())
                {
                    if (group.alpha != 1f || !group.interactable)
                        changed++;
                    group.alpha = 1f;
                    group.interactable = true;
                }

                if (node == root)
                    break;
            }

            return changed;
        }

        private static string RelativePath(Transform root, Transform target)
        {
            if (root == null || target == null)
                return null;
            if (target == root)
                return string.Empty;

            var parts = new List<string>();
            for (Transform current = target; current != null; current = current.parent)
            {
                if (current == root)
                {
                    parts.Reverse();
                    return string.Join("/", parts);
                }

                parts.Add(current.name);
            }

            return null;
        }
    }
}
