using System.Collections.Generic;
using Y4NGZCompany.Facility.Mainframe;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>The pages of the physical mainframe terminal (#1741 J).</summary>
    internal enum MainframeTerminalPage
    {
        Boot,
        Locked,
        Game,
        Menu,
        Result,
        Lockout,
        Codes,
        Intercom,
        Cameras,
        Help
    }

    /// <summary>
    /// What the terminal asks of the mainframe. <see cref="MainframeSupport"/> owns every outcome:
    /// the terminal only requests, and moves on when the server's events arrive.
    /// </summary>
    internal interface IMainframeTerminalPort
    {
        MainframeActionState GetActionState(MainframeAction kind);
        void RequestBeginAction(MainframeAction kind);
        void SubmitActionWord(MainframeAction kind, uint token, string word);
        void UseBracket(MainframeAction kind, uint token, int bracketIndex);
        void CancelAction(MainframeAction kind, uint token);
        void ExitSession(string reason);
    }

    /// <summary>One password game as this peer sees it: the board, and what the server has said so far.</summary>
    internal sealed class MainframeTerminalGame
    {
        internal const int MaxLogLines = 15;

        private readonly List<MainframeTerminalTarget> _targets = new List<MainframeTerminalTarget>();

        internal MainframeTerminalGame(
            MainframeAction kind,
            uint token,
            MainframePasswordBoard board,
            MainframeActionDifficulty difficulty,
            bool owned,
            int attempts)
        {
            Kind = kind;
            Token = token;
            Board = board;
            Layout = MainframeTerminalBoardLayout.Build(board);
            Difficulty = difficulty;
            Owned = owned;
            AttemptsLeft = attempts;
            RebuildTargets();
        }

        internal MainframeAction Kind { get; }
        internal uint Token { get; }
        internal MainframePasswordBoard Board { get; }
        internal MainframeTerminalBoardLayout Layout { get; }
        internal MainframeActionDifficulty Difficulty { get; }

        /// <summary>This peer asked for the game. Only the owner's guesses can count on the server.</summary>
        internal bool Owned { get; }

        internal int AttemptsLeft { get; set; }
        internal bool AwaitingReply { get; set; }
        internal HashSet<int> RemovedWords { get; } = new HashSet<int>();
        internal HashSet<int> UsedBrackets { get; } = new HashSet<int>();
        internal List<string> Log { get; } = new List<string>();
        internal int Selection { get; private set; }
        internal IReadOnlyList<MainframeTerminalTarget> Targets => _targets;

        internal bool IsWordLive(int index) =>
            index >= 0 && index < Board.Words.Count && !RemovedWords.Contains(index);

        internal bool IsBracketLive(int index) =>
            index >= 0 && index < Board.Brackets.Count && !UsedBrackets.Contains(index);

        internal int FindWord(string word)
        {
            for (int i = 0; i < Board.Words.Count; i++)
            {
                if (string.Equals(Board.Words[i], word, System.StringComparison.Ordinal))
                    return i;
            }

            return -1;
        }

        /// <summary>The first live bracket printed on the row with this address.</summary>
        internal int FindBracketAt(string address)
        {
            foreach (MainframeTerminalTarget target in Layout.Targets)
            {
                if (!target.IsBracket || !IsBracketLive(target.Index))
                    continue;

                if (target.Row >= 0 && target.Row < Board.RowAddresses.Count
                    && MainframeTerminalCommands.SameAddress(Board.RowAddresses[target.Row], address))
                    return target.Index;
            }

            return -1;
        }

        internal void AddLog(string line)
        {
            Log.Add(line);
            while (Log.Count > MaxLogLines)
                Log.RemoveAt(0);
        }

        internal MainframeTerminalTarget SelectedTarget =>
            _targets.Count == 0 ? default : _targets[Selection];

        internal void MoveSelection(int delta)
        {
            if (_targets.Count == 0)
                return;

            Selection = ((Selection + delta) % _targets.Count + _targets.Count) % _targets.Count;
        }

        internal bool Select(string linkId)
        {
            for (int i = 0; i < _targets.Count; i++)
            {
                if (string.Equals(_targets[i].LinkId, linkId, System.StringComparison.Ordinal))
                {
                    Selection = i;
                    return true;
                }
            }

            return false;
        }

        /// <summary>Live words and unused brackets in reading order; the selection stays on the
        /// same entry when it survives, else on the entry that took its place.</summary>
        internal void RebuildTargets()
        {
            string selected = _targets.Count > 0 ? _targets[Selection].LinkId : null;
            int previous = Selection;
            _targets.Clear();
            foreach (MainframeTerminalTarget target in Layout.Targets)
            {
                if (target.IsBracket ? IsBracketLive(target.Index) : IsWordLive(target.Index))
                    _targets.Add(target);
            }

            Selection = 0;
            if (_targets.Count == 0)
                return;

            if (selected != null && Select(selected))
                return;

            Selection = previous < _targets.Count ? previous : _targets.Count - 1;
        }
    }

    /// <summary>
    /// The terminal's page state machine. Unity-free: the screen feeds it typed commands, arrow and
    /// pointer selection, the clock and the mainframe's events; the regression harness drives the
    /// same calls. It never decides an outcome - a login or action only completes when the server
    /// says so through <see cref="OnActionCompleted"/>.
    /// </summary>
    internal sealed class MainframeTerminalFlow
    {
        internal const float BootSeconds = 1.6f;
        internal const float BeginTimeoutSeconds = 6f;
        internal const float ObserverResultSeconds = 6f;
        internal const int StartingAttempts = 4;

        internal const string LoginLinkId = "login";
        internal const string BackLinkId = "back";
        internal const string TalkLinkId = "talk";
        internal const string CameraPrevLinkId = "cam_prev";
        internal const string CameraNextLinkId = "cam_next";

        private readonly IMainframeTerminalPort _port;
        private float _bootUntil;
        private float _pendingSince;
        private float _resultUntil;
        private bool _hacked;
        private bool _lockedOut;
        private bool _abandonedBegin;

        internal MainframeTerminalFlow(IMainframeTerminalPort port)
        {
            _port = port;
            Page = MainframeTerminalPage.Locked;
            MenuRow = 1;
        }

        internal MainframeTerminalPage Page { get; private set; }

        /// <summary>Bumps on every page change; the screen replays the typewriter reveal on it.</summary>
        internal int PageVersion { get; private set; }

        internal MainframeTerminalPage HelpReturnPage { get; private set; }
        internal bool SessionActive { get; private set; }
        internal int MenuRow { get; private set; }
        internal string Notice { get; private set; }
        internal MainframeTerminalGame Game { get; private set; }
        internal bool PendingBegin { get; private set; }
        internal MainframeAction PendingAction { get; private set; }
        internal MainframeAction ResultAction { get; private set; }
        internal bool ResultSuccess { get; private set; }
        internal string ResultText { get; private set; }

        /// <summary>The failed game's text, shown on the lockout page that follows it.</summary>
        internal string LockoutText { get; private set; }
        internal bool Hacked => _hacked;
        internal bool LockedOut => _lockedOut;
        internal int CameraIndex { get; private set; }
        internal int CameraCount { get; private set; }
        internal int CameraRevision { get; private set; }

        internal void SetCameraCount(int count, int retainedIndex = -1)
        {
            CameraCount = count < 0 ? 0 : count;
            CameraIndex = MainframeCameraFeedModel.ClampIndex(retainedIndex >= 0 ? retainedIndex : CameraIndex, CameraCount);
        }

        internal bool CycleCamera(int delta)
        {
            if (!SessionActive || Page != MainframeTerminalPage.Cameras || delta == 0)
                return false;

            CameraIndex = MainframeCameraFeedModel.CycleIndex(CameraIndex, CameraCount, delta);
            CameraRevision++;
            Notice = null;
            return CameraCount > 0;
        }

        internal void BeginSession(float now, bool hacked, bool lockedOut)
        {
            _hacked = hacked;
            _lockedOut = lockedOut;
            SessionActive = true;
            PendingBegin = false;
            MenuRow = 1;
            CameraIndex = 0;
            CameraRevision = 0;

            // Another player's game is on the screen: show it, read-only, rather than a boot
            // banner that would hide what the terminal is doing.
            if (Game != null && !Game.Owned)
            {
                SetPage(MainframeTerminalPage.Game);
                Notice = "TERMINAL IN USE";
                return;
            }

            Game = null;
            SetPage(MainframeTerminalPage.Boot);
            _bootUntil = now + BootSeconds;
        }

        /// <summary>The local session ended (Escape, LOGOUT, an interrupt). A game this peer
        /// started is cancelled on the server; nothing else is decided here.</summary>
        internal void EndSession()
        {
            _abandonedBegin |= PendingBegin;
            if (Game != null && Game.Owned)
            {
                _port.CancelAction(Game.Kind, Game.Token);
                Game = null;
            }

            SessionActive = false;
            PendingBegin = false;
            ShowHome();
        }

        internal void Tick(float now, bool hacked, bool lockedOut)
        {
            bool wasHacked = _hacked;
            _hacked = hacked;
            _lockedOut = lockedOut;

            if (PendingBegin && now - _pendingSince > BeginTimeoutSeconds)
            {
                PendingBegin = false;
                Notice = "NO RESPONSE FROM MAINFRAME";
            }

            switch (Page)
            {
                case MainframeTerminalPage.Boot:
                    if (!SessionActive || now >= _bootUntil)
                        ShowHome();
                    return;
                case MainframeTerminalPage.Lockout:
                    if (!lockedOut)
                    {
                        LockoutText = null;
                        ShowHome();
                    }
                    return;
                case MainframeTerminalPage.Game:
                    if (lockedOut)
                        EnterLockout();
                    else if (Game == null)
                        ShowHome();
                    return;
                case MainframeTerminalPage.Result:
                    if (lockedOut)
                        EnterLockout();
                    else if (!SessionActive && now >= _resultUntil)
                        ShowHome();
                    return;
            }

            if (lockedOut)
            {
                EnterLockout();
                return;
            }

            // Someone else logged in, or the round reset the login: the home page follows.
            if (hacked != wasHacked)
            {
                if (Page == MainframeTerminalPage.Locked
                    || Page == MainframeTerminalPage.Menu
                    || Page == MainframeTerminalPage.Codes
                    || Page == MainframeTerminalPage.Intercom
                    || Page == MainframeTerminalPage.Cameras)
                    ShowHome();
            }
        }

        internal void Submit(string raw, float now)
        {
            if (!SessionActive)
                return;

            bool rowsEnabled = _hacked && (Page == MainframeTerminalPage.Menu
                                           || Page == MainframeTerminalPage.Codes
                                           || Page == MainframeTerminalPage.Intercom
                                           || Page == MainframeTerminalPage.Cameras
                                           || Page == MainframeTerminalPage.Result
                                           || (Page == MainframeTerminalPage.Help && HelpReturnPage == MainframeTerminalPage.Menu));
            IReadOnlyList<string> words = Page == MainframeTerminalPage.Game && Game != null ? Game.Board.Words : null;
            Handle(MainframeTerminalCommands.Parse(raw, Page, rowsEnabled, words), now);
        }

        internal void MoveSelection(int delta)
        {
            if (!SessionActive)
                return;

            if (Page == MainframeTerminalPage.Menu)
            {
                MenuRow = ((MenuRow - 1 + delta) % MainframeTerminalMenu.RowCount + MainframeTerminalMenu.RowCount)
                          % MainframeTerminalMenu.RowCount + 1;
                Notice = null;
            }
            else if (Page == MainframeTerminalPage.Game && Game != null && Game.Owned)
            {
                Game.MoveSelection(delta);
            }
            else if (Page == MainframeTerminalPage.Cameras)
            {
                CycleCamera(delta);
            }
        }

        /// <summary>Pointer hover: moves the highlight onto a printed row or board entry.</summary>
        internal bool SelectLink(string linkId)
        {
            if (!SessionActive || string.IsNullOrEmpty(linkId))
                return false;

            if (Page == MainframeTerminalPage.Menu && TryParseRowLink(linkId, out int row))
            {
                MenuRow = row;
                return true;
            }

            return Page == MainframeTerminalPage.Game && Game != null && Game.Owned && Game.Select(linkId);
        }

        /// <summary>Pointer click: selects the entry, then acts on it as Enter would.</summary>
        internal void ActivateLink(string linkId, float now)
        {
            if (!SessionActive || string.IsNullOrEmpty(linkId))
                return;

            if (linkId == BackLinkId)
            {
                Handle(new MainframeTerminalCommand(MainframeTerminalCommandKind.Back), now);
                return;
            }

            if (Page == MainframeTerminalPage.Cameras)
            {
                if (linkId == CameraPrevLinkId)
                {
                    CycleCamera(-1);
                    return;
                }
                if (linkId == CameraNextLinkId)
                {
                    CycleCamera(1);
                    return;
                }
            }

            if (linkId == LoginLinkId || SelectLink(linkId))
                Handle(new MainframeTerminalCommand(MainframeTerminalCommandKind.Activate), now);
        }

        internal void OnActionBegan(MainframeAction kind, uint token, MainframePasswordBoard board,
            MainframeActionDifficulty difficulty, bool isLocalSession)
        {
            if (board == null)
                return;

            // Escape can precede the server's begin broadcast. Release that owned token rather
            // than turning it into an observer game, even if the operator has already re-entered.
            if (isLocalSession && (!SessionActive || _abandonedBegin))
            {
                _abandonedBegin = false;
                PendingBegin = false;
                _port.CancelAction(kind, token);
                return;
            }

            bool owned = SessionActive && isLocalSession;
            if (owned)
                PendingBegin = false;

            Game = new MainframeTerminalGame(kind, token, board, difficulty, owned, StartingAttempts);
            SetPage(MainframeTerminalPage.Game);
            if (SessionActive && !owned)
                Notice = "TERMINAL IN USE";
        }

        internal void OnActionAttempt(MainframeAction kind, uint token, int attemptsLeft, int likeness, string word)
        {
            if (!IsLiveGame(kind, token))
                return;

            Game.AwaitingReply = false;
            Game.AttemptsLeft = attemptsLeft;
            Game.AddLog(">" + (word ?? string.Empty));
            Game.AddLog(">Entry denied.");
            Game.AddLog(">" + likeness + "/" + Game.Board.WordLength + " correct.");
        }

        internal void OnBracketUsed(MainframeAction kind, uint token, int bracketIndex, MainframeBracketEffect effect, int attemptsLeft)
        {
            if (!IsLiveGame(kind, token) || bracketIndex < 0 || bracketIndex >= Game.Board.Brackets.Count)
                return;

            Game.AwaitingReply = false;
            Game.UsedBrackets.Add(bracketIndex);
            Game.AddLog(">" + Game.Layout.BracketText(bracketIndex));
            if (effect == MainframeBracketEffect.RemoveDud)
            {
                Game.RemovedWords.Add(Game.Board.Brackets[bracketIndex].DudIndex);
                Game.AddLog(">Dud removed.");
            }
            else
            {
                Game.AttemptsLeft = attemptsLeft;
                Game.AddLog(">Tries reset.");
            }

            Game.RebuildTargets();
        }

        internal void OnActionCompleted(MainframeAction kind, uint token, bool success, string text, float now)
        {
            if (token == 0 && _abandonedBegin)
            {
                _abandonedBegin = false;
                return;
            }

            if (IsLiveGame(kind, token))
            {
                bool owned = Game.Owned;
                Game = null;
                if (success && kind == MainframeAction.Login)
                {
                    _hacked = true;
                    MenuRow = 1;
                    SetPage(MainframeTerminalPage.Menu);
                    Notice = owned ? "ACCESS GRANTED" : null;
                    return;
                }

                ResultAction = kind;
                ResultSuccess = success;
                ResultText = text ?? string.Empty;
                if (!success)
                    LockoutText = ResultText;
                _resultUntil = now + ObserverResultSeconds;
                SetPage(MainframeTerminalPage.Result);
                return;
            }

            // The server refused to start the game this peer asked for (OUT OF RANGE,
            // IN USE, COOLDOWN, ...). Shown as a failed result; it is not a lockout.
            if (token == 0 && PendingBegin && PendingAction == kind)
            {
                PendingBegin = false;
                // A foreign board can arrive before our refusal. Retire the request without
                // replacing that observer page or leaving an abandoned request on Escape.
                if (Game != null)
                    return;
                ResultAction = kind;
                ResultSuccess = false;
                ResultText = string.IsNullOrEmpty(text) ? "REQUEST REFUSED" : text;
                _resultUntil = now + ObserverResultSeconds;
                SetPage(MainframeTerminalPage.Result);
            }
        }

        internal void OnLockoutChanged(float secondsRemaining)
        {
            if (secondsRemaining > 0f)
            {
                _lockedOut = true;
                EnterLockout();
                return;
            }

            _lockedOut = false;
            LockoutText = null;
            if (Page == MainframeTerminalPage.Lockout)
                ShowHome();
        }

        private void Handle(MainframeTerminalCommand command, float now)
        {
            switch (command.Kind)
            {
                case MainframeTerminalCommandKind.Help:
                    if (Page != MainframeTerminalPage.Help && Page != MainframeTerminalPage.Boot)
                    {
                        HelpReturnPage = Page;
                        SetPage(MainframeTerminalPage.Help);
                    }
                    return;
                case MainframeTerminalCommandKind.Logout:
                    _port.ExitSession("logout");
                    return;
            }

            switch (Page)
            {
                case MainframeTerminalPage.Boot:
                    ShowHome();
                    return;
                case MainframeTerminalPage.Lockout:
                    Notice = "TERMINAL LOCKED";
                    return;
                case MainframeTerminalPage.Help:
                    SetPage(HelpReturnPage);
                    if (command.Kind != MainframeTerminalCommandKind.Activate && command.Kind != MainframeTerminalCommandKind.Back)
                        Handle(command, now);
                    return;
                case MainframeTerminalPage.Locked:
                    HandleLocked(command, now);
                    return;
                case MainframeTerminalPage.Menu:
                    HandleMenu(command, now);
                    return;
                case MainframeTerminalPage.Game:
                    HandleGame(command);
                    return;
                default:
                    HandleSubPage(command, now);
                    return;
            }
        }

        private void HandleLocked(MainframeTerminalCommand command, float now)
        {
            switch (command.Kind)
            {
                case MainframeTerminalCommandKind.Login:
                case MainframeTerminalCommandKind.Activate:
                    RequestBegin(MainframeAction.Login, now);
                    return;
                case MainframeTerminalCommandKind.Back:
                    return;
                default:
                    Notice = "ACCESS LOCKED. TYPE LOGIN";
                    return;
            }
        }

        private void HandleMenu(MainframeTerminalCommand command, float now)
        {
            switch (command.Kind)
            {
                case MainframeTerminalCommandKind.Activate:
                    ActivateRow(MenuRow, now);
                    return;
                case MainframeTerminalCommandKind.Row:
                    MenuRow = command.Row;
                    ActivateRow(command.Row, now);
                    return;
                case MainframeTerminalCommandKind.Login:
                    Notice = "ALREADY LOGGED IN";
                    return;
                case MainframeTerminalCommandKind.Back:
                    return;
                default:
                    Notice = "UNKNOWN COMMAND. TYPE HELP";
                    return;
            }
        }

        private void HandleSubPage(MainframeTerminalCommand command, float now)
        {
            switch (command.Kind)
            {
                case MainframeTerminalCommandKind.Activate:
                case MainframeTerminalCommandKind.Back:
                    ShowHome();
                    return;
                case MainframeTerminalCommandKind.Row:
                    MenuRow = command.Row;
                    SetPage(MainframeTerminalPage.Menu);
                    ActivateRow(command.Row, now);
                    return;
                default:
                    Notice = "UNKNOWN COMMAND. TYPE HELP";
                    return;
            }
        }

        private void HandleGame(MainframeTerminalCommand command)
        {
            if (Game == null)
            {
                ShowHome();
                return;
            }

            if (!Game.Owned)
            {
                Notice = "TERMINAL IN USE";
                return;
            }

            if (command.Kind == MainframeTerminalCommandKind.Back)
            {
                _port.CancelAction(Game.Kind, Game.Token);
                Game = null;
                ShowHome();
                return;
            }

            if (Game.AwaitingReply)
            {
                Notice = "PLEASE WAIT";
                return;
            }

            switch (command.Kind)
            {
                case MainframeTerminalCommandKind.Activate:
                    ActivateTarget(Game.SelectedTarget);
                    return;
                case MainframeTerminalCommandKind.Word:
                    GuessWord(command.Text);
                    return;
                case MainframeTerminalCommandKind.Address:
                    int bracket = Game.FindBracketAt(command.Text);
                    if (bracket < 0)
                    {
                        Notice = "NO CODE AT " + command.Text;
                        return;
                    }

                    UseBracket(bracket);
                    return;
                default:
                    Notice = "TYPE A WORD OR AN ADDRESS";
                    return;
            }
        }

        private void ActivateTarget(MainframeTerminalTarget target)
        {
            if (target.LinkId == null)
                return;

            if (target.IsBracket)
                UseBracket(target.Index);
            else
                GuessWord(Game.Board.Words[target.Index]);
        }

        private void GuessWord(string word)
        {
            int index = Game.FindWord(word);
            if (index < 0 || !Game.IsWordLive(index))
            {
                Notice = "NOT ON SCREEN: " + word;
                return;
            }

            Game.AwaitingReply = true;
            Notice = null;
            _port.SubmitActionWord(Game.Kind, Game.Token, word);
        }

        private void UseBracket(int bracketIndex)
        {
            Game.AwaitingReply = true;
            Notice = null;
            _port.UseBracket(Game.Kind, Game.Token, bracketIndex);
        }

        private void ActivateRow(int row, float now)
        {
            if (MainframeTerminalMenu.TryGetAction(row, out MainframeAction action))
            {
                MainframeActionState state = _port.GetActionState(action);
                if (state.Availability != MainframeActionAvailability.Available)
                {
                    Notice = MainframeTerminalScreens.DescribeUnavailable(action, state);
                    return;
                }

                RequestBegin(action, now);
                return;
            }

            switch (row)
            {
                case MainframeTerminalMenu.LockerCodesRow:
                    SetPage(MainframeTerminalPage.Codes);
                    return;
                case MainframeTerminalMenu.LogOutRow:
                    _port.ExitSession("logout");
                    return;
                case MainframeTerminalMenu.IntercomRow:
                    SetPage(MainframeTerminalPage.Intercom);
                    return;
                case MainframeTerminalMenu.CamerasRow:
                    CameraRevision++;
                    SetPage(MainframeTerminalPage.Cameras);
                    return;
            }
        }

        private void RequestBegin(MainframeAction kind, float now)
        {
            if (PendingBegin)
            {
                Notice = "PLEASE WAIT";
                return;
            }

            PendingBegin = true;
            PendingAction = kind;
            _pendingSince = now;
            Notice = "CONNECTING...";
            _port.RequestBeginAction(kind);
        }

        private bool IsLiveGame(MainframeAction kind, uint token) =>
            Game != null && Game.Kind == kind && Game.Token == token;

        private void EnterLockout()
        {
            Game = null;
            PendingBegin = false;
            if (Page != MainframeTerminalPage.Lockout)
                SetPage(MainframeTerminalPage.Lockout);
        }

        private void ShowHome()
        {
            if (_lockedOut)
                SetPage(MainframeTerminalPage.Lockout);
            else if (Game != null)
                SetPage(MainframeTerminalPage.Game);
            else
                SetPage(_hacked ? MainframeTerminalPage.Menu : MainframeTerminalPage.Locked);
        }

        private void SetPage(MainframeTerminalPage page)
        {
            Page = page;
            PageVersion++;
            Notice = null;
        }

        private static bool TryParseRowLink(string linkId, out int row)
        {
            row = 0;
            return linkId.Length > 1 && linkId[0] == 'r'
                   && int.TryParse(linkId.Substring(1), out row)
                   && row >= 1 && row <= MainframeTerminalMenu.RowCount;
        }
    }
}
