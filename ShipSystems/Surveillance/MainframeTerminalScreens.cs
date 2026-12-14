using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using Y4NGZCompany.Facility.Mainframe;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>A clickable entry on the password board: a word or a bracket pair.</summary>
    internal readonly struct MainframeTerminalTarget
    {
        internal readonly bool IsBracket;
        internal readonly int Index;
        internal readonly int Row;
        internal readonly int Start;
        internal readonly int Length;
        internal readonly string LinkId;

        internal MainframeTerminalTarget(bool isBracket, int index, int row, int start, int length)
        {
            IsBracket = isBracket;
            Index = index;
            Row = row;
            Start = start;
            Length = length;
            LinkId = (isBracket ? "b" : "w") + index.ToString(CultureInfo.InvariantCulture);
        }
    }

    /// <summary>Where each word and bracket sits on the board's dump rows, in reading order. The
    /// generator can place a bracket pair inside an earlier pair's filler; only the outer pair is
    /// printed and offered, so a row never prints wider than its twelve symbols.</summary>
    internal sealed class MainframeTerminalBoardLayout
    {
        private readonly MainframePasswordBoard _board;
        private readonly List<MainframeTerminalTarget>[] _rows;

        private MainframeTerminalBoardLayout(MainframePasswordBoard board, List<MainframeTerminalTarget> targets, List<MainframeTerminalTarget>[] rows)
        {
            _board = board;
            Targets = targets;
            _rows = rows;
        }

        /// <summary>Every word and bracket, left column top to bottom, then the right column.</summary>
        internal IReadOnlyList<MainframeTerminalTarget> Targets { get; }

        internal IReadOnlyList<MainframeTerminalTarget> RowTargets(int row) => _rows[row];

        internal string BracketText(int index)
        {
            BracketPair pair = _board.Brackets[index];
            return _board.Rows[pair.Row].Substring(pair.Start, pair.End - pair.Start + 1);
        }

        internal static MainframeTerminalBoardLayout Build(MainframePasswordBoard board)
        {
            int rowCount = board.Rows.Count;
            var rows = new List<MainframeTerminalTarget>[rowCount];
            for (int i = 0; i < rowCount; i++)
                rows[i] = new List<MainframeTerminalTarget>(2);

            foreach (MainframeWordSpan span in board.WordSpans)
                rows[span.Row].Add(new MainframeTerminalTarget(false, span.WordIndex, span.Row, span.Column, board.WordLength));

            for (int i = 0; i < board.Brackets.Count; i++)
            {
                BracketPair pair = board.Brackets[i];
                rows[pair.Row].Add(new MainframeTerminalTarget(true, i, pair.Row, pair.Start, pair.End - pair.Start + 1));
            }

            var targets = new List<MainframeTerminalTarget>();
            for (int i = 0; i < rowCount; i++)
            {
                List<MainframeTerminalTarget> row = rows[i];
                row.Sort((a, b) => a.Start.CompareTo(b.Start));
                int end = 0;
                for (int t = 0; t < row.Count; t++)
                {
                    if (row[t].Start < end)
                    {
                        row.RemoveAt(t--);
                        continue;
                    }

                    end = row[t].Start + row[t].Length;
                }

                targets.AddRange(row);
            }

            return new MainframeTerminalBoardLayout(board, targets, rows);
        }
    }

    /// <summary>What the pages print about the facility; filled on the Unity side, plain data here.</summary>
    internal struct MainframeTerminalSnapshot
    {
        internal string MoonName;
        internal string InteractKey;
        internal string TalkKey;
        internal bool SecurityKnown;
        internal bool SecurityActive;
        internal bool SecurityShutdown;
        internal bool SecurityOff;
        internal int HeatTier;
        internal int CapTier;
        internal int LockersSealed;
        internal int LockersTotal;
        internal float LockoutSeconds;
        internal bool PaLive;
        internal int PaSpeakers;
        internal int CameraCount;
        internal int CameraIndex;
        internal string CameraLabel;
        internal string CameraRoom;
        internal bool CameraSignalLost;
        internal MainframeActionState[] Actions;
        internal MainframeActionDifficulty[] Difficulties;
        internal IReadOnlyList<StashCodeEntry> Codes;
    }

    /// <summary>
    /// The terminal's page text (#1741 J). Laid out for the ship terminal's own text box: about 51
    /// columns of 3270 at its native size, 48 used so nothing wraps. The password board is printed
    /// at <see cref="BoardSizePercent"/> so its two dump columns and the log fit the same width.
    /// Unity-free; the screen hands the string to the cloned terminal text.
    /// </summary>
    internal static class MainframeTerminalScreens
    {
        internal const int Width = 48;
        internal const int BoardSizePercent = 86;
        internal const string Prompt = "\n\n>";

        private const string Rule = "------------------------------------------------";
        private const string SelectionMark = "#03E7155C";
        private const string SelectedText = "#D8FFD8";
        private const string WarningText = "#EBD14D";
        private const string Vendor = "HALDEN ELECTRONICS";
        private const string SystemName = "FACILITY MAINFRAME v2.1";

        internal static string Build(MainframeTerminalFlow flow, in MainframeTerminalSnapshot snapshot)
        {
            var sb = new StringBuilder(1536);
            sb.Append('\n');
            switch (flow.Page)
            {
                case MainframeTerminalPage.Boot:
                    AppendBoot(sb, snapshot);
                    break;
                case MainframeTerminalPage.Locked:
                    AppendLocked(sb, flow, snapshot);
                    break;
                case MainframeTerminalPage.Game:
                    AppendGame(sb, flow);
                    break;
                case MainframeTerminalPage.Menu:
                    AppendMenu(sb, flow, snapshot);
                    break;
                case MainframeTerminalPage.Result:
                    AppendResult(sb, flow);
                    break;
                case MainframeTerminalPage.Lockout:
                    AppendLockout(sb, flow, snapshot);
                    break;
                case MainframeTerminalPage.Codes:
                    AppendCodes(sb, snapshot);
                    break;
                case MainframeTerminalPage.Intercom:
                    AppendIntercom(sb, snapshot);
                    break;
                case MainframeTerminalPage.Cameras:
                    AppendCameras(sb, flow, snapshot);
                    break;
                case MainframeTerminalPage.Help:
                    AppendHelp(sb, flow.HelpReturnPage);
                    break;
            }

            if (!string.IsNullOrEmpty(flow.Notice))
                sb.Append("\n ").Append(Clip(flow.Notice, Width - 1));

            return sb.ToString();
        }

        /// <summary>The menu label for an action's server state: AVAILABLE, USED, COOLDOWN 42s or LOCKED.</summary>
        internal static string StatusLabel(MainframeActionState state)
        {
            switch (state.Availability)
            {
                case MainframeActionAvailability.Available:
                    return "AVAILABLE";
                case MainframeActionAvailability.Used:
                    return "USED";
                case MainframeActionAvailability.Cooldown:
                    return "COOLDOWN " + Seconds(state.SecondsRemaining) + "s";
                default:
                    return "LOCKED";
            }
        }

        internal static string DescribeUnavailable(MainframeAction action, MainframeActionState state)
        {
            string label = MainframeTerminalMenu.ActionLabel(action);
            switch (state.Availability)
            {
                case MainframeActionAvailability.Used:
                    return label + ": ALREADY USED THIS ROUND";
                case MainframeActionAvailability.Cooldown:
                    return label + ": COOLING DOWN, " + Seconds(state.SecondsRemaining) + "s";
                case MainframeActionAvailability.LoginRequired:
                    return label + ": LOG IN FIRST";
                case MainframeActionAvailability.LockedOut:
                    return label + ": TERMINAL LOCKED";
                default:
                    return label + ": " + (string.IsNullOrEmpty(state.Detail) ? "UNAVAILABLE" : state.Detail.ToUpperInvariant());
            }
        }

        internal static string DifficultyTag(MainframeActionDifficulty difficulty)
        {
            switch (difficulty)
            {
                case MainframeActionDifficulty.Easy:
                    return "EASY";
                case MainframeActionDifficulty.Medium:
                    return "MED";
                default:
                    return "HARD";
            }
        }

        internal static string SecurityWord(in MainframeTerminalSnapshot snapshot)
        {
            if (!snapshot.SecurityKnown)
                return "UNKNOWN";
            if (snapshot.SecurityShutdown)
                return "SHUTDOWN";
            if (snapshot.SecurityOff)
                return "OFF";
            return snapshot.SecurityActive ? "ACTIVE" : "INACTIVE";
        }

        private static void AppendBanner(StringBuilder sb, in MainframeTerminalSnapshot snapshot)
        {
            sb.Append(' ').Append(Vendor).Append('\n');
            sb.Append(' ').Append(SystemName).Append('\n');
            sb.Append("     Courtesy of the Company\n");
            if (!string.IsNullOrEmpty(snapshot.MoonName))
                sb.Append(" SITE: ").Append(Clip(snapshot.MoonName.ToUpperInvariant(), Width - 7)).Append('\n');
        }

        private static void AppendBoot(StringBuilder sb, in MainframeTerminalSnapshot snapshot)
        {
            AppendBanner(sb, snapshot);
            sb.Append('\n');
            AppendLeader(sb, "MEMORY CHECK", "OK");
            AppendLeader(sb, "SECURITY LINK", "OK");
            AppendLeader(sb, "OPERATOR CONSOLE", "READY");
        }

        private static void AppendLocked(StringBuilder sb, MainframeTerminalFlow flow, in MainframeTerminalSnapshot snapshot)
        {
            AppendBanner(sb, snapshot);
            sb.Append('\n');
            AppendStatusBlock(sb, snapshot, "LOCKED");
            sb.Append('\n');
            if (flow.SessionActive)
            {
                sb.Append(' ');
                AppendLink(sb, MainframeTerminalFlow.LoginLinkId, "[ LOG IN ]", selected: true);
                sb.Append("\n\n TYPE LOGIN OR PRESS ENTER. HELP FOR COMMANDS.");
            }
            else
            {
                sb.Append(" PRESS <noparse>[").Append(KeyName(snapshot.InteractKey)).Append("]</noparse> TO LOG IN");
            }
        }

        private static void AppendStatusBlock(StringBuilder sb, in MainframeTerminalSnapshot snapshot, string access)
        {
            AppendLeader(sb, "FACILITY SECURITY", SecurityWord(snapshot));
            AppendLeader(sb, "STORAGE LOCKERS", LockersWord(snapshot));
            AppendLeader(sb, "ACCESS", access);
        }

        private static void AppendMenu(StringBuilder sb, MainframeTerminalFlow flow, in MainframeTerminalSnapshot snapshot)
        {
            sb.Append(" FACILITY MAINFRAME OS\n");
            sb.Append(" ACCESS GRANTED - USER: COMPANY\n");
            sb.Append(' ').Append(Rule, 0, Width - 2).Append('\n');
            for (int row = 1; row <= MainframeTerminalMenu.RowCount; row++)
            {
                string line = MenuLine(row, snapshot);
                sb.Append(' ');
                bool selected = flow.SessionActive && flow.MenuRow == row;
                // The INTERCOM row carries the bound key name, printed as typed.
                AppendLink(sb, "r" + row.ToString(CultureInfo.InvariantCulture), line, selected,
                    noParse: row == MainframeTerminalMenu.IntercomRow);
                sb.Append('\n');
            }

            sb.Append(' ').Append(Rule, 0, Width - 2).Append('\n');
            sb.Append(' ').Append(Footer(snapshot)).Append('\n');
            if (!flow.SessionActive)
                sb.Append("\n PRESS <noparse>[").Append(KeyName(snapshot.InteractKey)).Append("]</noparse> TO USE");
            else if (MainframeTerminalMenu.TryGetAction(flow.MenuRow, out MainframeAction selectedAction))
            {
                MainframeActionState state = ActionState(snapshot, selectedAction);
                if (state.Availability != MainframeActionAvailability.Available
                    && state.Availability != MainframeActionAvailability.Cooldown
                    && !string.IsNullOrEmpty(state.Detail))
                    sb.Append("\n ").Append(Clip(state.Detail.ToUpperInvariant(), Width - 1));
            }
        }

        /// <summary>One OS row: number, label, the action's difficulty and its server state. INTERCOM
        /// carries the talk hint from the difficulty column, or right after its label when a long
        /// key name would not fit there.</summary>
        internal static string MenuLine(int row, in MainframeTerminalSnapshot snapshot)
        {
            string number = row.ToString(CultureInfo.InvariantCulture);
            string label = MainframeTerminalMenu.Label(row);
            if (row == MainframeTerminalMenu.IntercomRow)
            {
                string head = number + "  " + label;
                string line = head.PadRight(25) + TalkHint(snapshot);
                if (line.Length > Width - 2)
                    line = head + "  " + TalkHint(snapshot);
                return Clip(line, Width - 2).PadRight(Width - 2);
            }
            if (!MainframeTerminalMenu.TryGetAction(row, out MainframeAction action))
                return (number + "  " + label).PadRight(Width - 2);

            string status = StatusLabel(ActionState(snapshot, action));
            string tag = DifficultyTag(DifficultyOf(snapshot, action)).PadRight(4);
            return number + "  " + label.PadRight(20) + "  " + tag + "  " + status.PadRight(Width - 32);
        }

        internal static string Footer(in MainframeTerminalSnapshot snapshot)
        {
            string heat = snapshot.SecurityKnown
                ? snapshot.HeatTier.ToString(CultureInfo.InvariantCulture) + "/" + snapshot.CapTier.ToString(CultureInfo.InvariantCulture)
                : "-";
            return Clip("SECURITY: " + SecurityWord(snapshot) + "  HEAT: " + heat + "  LOCKERS: " + LockersWord(snapshot), Width - 1);
        }

        private static void AppendGame(StringBuilder sb, MainframeTerminalFlow flow)
        {
            MainframeTerminalGame game = flow.Game;
            if (game == null)
                return;

            sb.Append("<size=").Append(BoardSizePercent).Append("%>");
            sb.Append(" FACILITY MAINFRAME - ").Append(Vendor).Append('\n');
            if (game.Kind == MainframeAction.Login)
                sb.Append(" ENTER PASSWORD NOW\n");
            else
                sb.Append(' ').Append(MainframeTerminalMenu.ActionLabel(game.Kind))
                    .Append(" - ").Append(DifficultyTag(game.Difficulty)).Append(" - ENTER PASSWORD\n");

            sb.Append(' ').Append(game.AttemptsLeft.ToString(CultureInfo.InvariantCulture)).Append(" ATTEMPT(S) LEFT:");
            for (int i = 0; i < game.AttemptsLeft; i++)
                sb.Append(" \u2588");
            sb.Append("\n\n");

            MainframeTerminalTarget selected = game.Owned && flow.SessionActive ? game.SelectedTarget : default;
            int rowsPerColumn = MainframePasswordBoard.RowsPerColumn;
            int logStart = rowsPerColumn - game.Log.Count;
            for (int line = 0; line < rowsPerColumn; line++)
            {
                AppendBoardRow(sb, game, line, selected);
                sb.Append(' ');
                AppendBoardRow(sb, game, line + rowsPerColumn, selected);
                if (line >= logStart)
                    sb.Append("  ").Append(game.Log[line - logStart]);
                sb.Append('\n');
            }

            sb.Append("</size>");
        }

        /// <summary>
        /// One dump row: its address, then the twelve symbols with each live word and bracket wrapped in
        /// a link the pointer can hit. Removed duds and used brackets print as dots. Brackets are
        /// wrapped in noparse because the board's &lt;&gt; pair is also rich-text syntax.
        /// </summary>
        internal static void AppendBoardRow(StringBuilder sb, MainframeTerminalGame game, int row, MainframeTerminalTarget selected)
        {
            MainframePasswordBoard board = game.Board;
            string symbols = board.Rows[row];
            sb.Append(board.RowAddresses[row]).Append(' ');
            int column = 0;
            foreach (MainframeTerminalTarget target in game.Layout.RowTargets(row))
            {
                if (target.Start > column)
                    sb.Append(symbols, column, target.Start - column);

                bool live = target.IsBracket ? game.IsBracketLive(target.Index) : game.IsWordLive(target.Index);
                if (!live)
                {
                    sb.Append('.', target.Length);
                }
                else
                {
                    string text = symbols.Substring(target.Start, target.Length);
                    bool isSelected = selected.LinkId != null && string.Equals(selected.LinkId, target.LinkId, StringComparison.Ordinal);
                    AppendLink(sb, target.LinkId, text, isSelected, noParse: target.IsBracket);
                }

                column = target.Start + target.Length;
            }

            if (column < symbols.Length)
                sb.Append(symbols, column, symbols.Length - column);
        }

        private static void AppendResult(StringBuilder sb, MainframeTerminalFlow flow)
        {
            sb.Append(" FACILITY MAINFRAME OS\n");
            sb.Append(' ').Append(MainframeTerminalMenu.ActionLabel(flow.ResultAction))
                .Append(flow.ResultSuccess ? " - COMPLETE" : " - FAILED").Append('\n');
            sb.Append(' ').Append(Rule, 0, Width - 2).Append("\n\n");
            AppendWrapped(sb, string.IsNullOrEmpty(flow.ResultText)
                ? (flow.ResultSuccess ? "DONE." : "ACCESS DENIED.")
                : flow.ResultText.ToUpperInvariant());
            if (flow.SessionActive)
                sb.Append("\n ENTER TO CONTINUE.");
        }

        private static void AppendLockout(StringBuilder sb, MainframeTerminalFlow flow, in MainframeTerminalSnapshot snapshot)
        {
            sb.Append(" FACILITY MAINFRAME - ").Append(Vendor).Append("\n\n");
            sb.Append(" <color=").Append(WarningText).Append(">!!! TERMINAL LOCKED !!!</color>\n\n");
            if (!string.IsNullOrEmpty(flow.LockoutText))
                AppendWrapped(sb, flow.LockoutText.ToUpperInvariant());
            sb.Append(" INTRUSION REPORTED TO FACILITY SECURITY.\n\n");
            sb.Append(" RETRY IN ").Append(Seconds(snapshot.LockoutSeconds)).Append("s");
        }

        private static void AppendCodes(StringBuilder sb, in MainframeTerminalSnapshot snapshot)
        {
            sb.Append(" FACILITY MAINFRAME OS\n");
            sb.Append(" LOCKER CODES\n");
            sb.Append(' ').Append(Rule, 0, Width - 2).Append('\n');
            IReadOnlyList<StashCodeEntry> codes = snapshot.Codes;
            if (codes == null || codes.Count == 0)
            {
                sb.Append(" NO LOCKERS ON THIS SITE.\n");
            }
            else
            {
                for (int i = 0; i < codes.Count; i++)
                {
                    StashCodeEntry entry = codes[i];
                    string name = "LOCKER " + entry.Index.ToString(CultureInfo.InvariantCulture);
                    AppendLeader(sb, name, (entry.Code ?? "----") + (entry.Unlocked ? "  OPEN  " : "  SEALED"));
                }
            }

            sb.Append(' ').Append(Rule, 0, Width - 2).Append('\n');
            sb.Append(" ENTER THE CODE AT THE LOCKER KEYPAD.\n ");
            AppendLink(sb, MainframeTerminalFlow.BackLinkId, "[ BACK ]", selected: true);
        }

        private static void AppendIntercom(StringBuilder sb, in MainframeTerminalSnapshot snapshot)
        {
            sb.Append(" FACILITY MAINFRAME OS\n");
            sb.Append(" INTERCOM\n");
            sb.Append(' ').Append(Rule, 0, Width - 2).Append("\n\n ");
            AppendLink(sb, MainframeTerminalFlow.TalkLinkId, PaStatusLine(snapshot.PaLive, snapshot.PaSpeakers), selected: snapshot.PaLive);
            sb.Append("\n <noparse>").Append(TalkHint(snapshot)).Append("</noparse>\n\n ");
            AppendLink(sb, MainframeTerminalFlow.BackLinkId, "[ BACK ]", selected: true);
        }

        /// <summary>The push-to-talk key as bound, such as <c>HOLD [V] TO TALK</c>.</summary>
        internal static string TalkHint(in MainframeTerminalSnapshot snapshot) =>
            "HOLD [" + KeyName(snapshot.TalkKey) + "] TO TALK";

        private static void AppendCameras(StringBuilder sb, MainframeTerminalFlow flow, in MainframeTerminalSnapshot snapshot)
        {
            int count = snapshot.CameraCount > 0 ? snapshot.CameraCount : flow.CameraCount;
            int index = MainframeCameraFeedModel.ClampIndex(
                snapshot.CameraCount > 0 ? snapshot.CameraIndex : flow.CameraIndex,
                count);

            sb.Append(" FACILITY MAINFRAME OS - CAMERAS\n");
            if (count <= 0)
            {
                sb.Append(" FEED STATUS: OFFLINE\n");
                sb.Append(' ').Append(Rule, 0, Width - 2).Append("\n\n ");
                sb.Append(MainframeCameraFeedModel.EmptyStateText).Append("\n\n ");
                sb.Append(Rule, 0, Width - 2).Append("\n ");
                AppendLink(sb, MainframeTerminalFlow.BackLinkId, "[ BACK ]", selected: true);
                return;
            }

            string header = MainframeCameraFeedModel.FormatCameraHeaderLine(
                snapshot.CameraLabel,
                snapshot.CameraRoom,
                index,
                count,
                snapshot.CameraSignalLost,
                Width - 2);
            sb.Append(' ').Append(header).Append('\n');
            sb.Append(' ').Append(Rule, 0, Width - 2).Append('\n');

            if (snapshot.CameraSignalLost)
            {
                sb.Append("\n\n\n\n\n\n\n         ")
                  .Append(MainframeCameraFeedModel.SignalLostText)
                  .Append("\n\n\n\n\n\n\n\n");
            }
            else
            {
                // 15 blank lines frame the 380x285 (512x384 4:3) RawImage viewport inside the 24-line terminal.
                sb.Append("\n\n\n\n\n\n\n\n\n\n\n\n\n\n\n");
            }

            sb.Append(' ').Append(Rule, 0, Width - 2).Append("\n ");
            AppendLink(sb, MainframeTerminalFlow.CameraPrevLinkId, "[ < PREV ]", selected: false);
            sb.Append("     ");
            AppendLink(sb, MainframeTerminalFlow.CameraNextLinkId, "[ NEXT > ]", selected: false);
            sb.Append("     ");
            AppendLink(sb, MainframeTerminalFlow.BackLinkId, "[ BACK ]", selected: true);
            sb.Append("\n LEFT/RIGHT OR A/D: CYCLE   ENTER: MENU");
        }

        /// <summary>The INTERCOM status line, also the pointer-held talk link: PA state, then the
        /// number of camera speakers the operator reaches.</summary>
        internal static string PaStatusLine(bool paLive, int speakerCount)
        {
            int count = Math.Max(0, speakerCount);
            return (paLive ? "PA: LIVE" : "PA: IDLE") + "  "
                + count.ToString(CultureInfo.InvariantCulture) + (count == 1 ? " SPEAKER" : " SPEAKERS");
        }

        private static void AppendHelp(StringBuilder sb, MainframeTerminalPage returnPage)
        {
            sb.Append(" FACILITY MAINFRAME - HELP\n");
            sb.Append(' ').Append(Rule, 0, Width - 2).Append('\n');
            switch (returnPage)
            {
                case MainframeTerminalPage.Locked:
                    sb.Append(" LOGIN      START THE LOGIN PASSWORD GAME\n");
                    break;
                case MainframeTerminalPage.Game:
                    sb.Append(" WORD       TRY A WORD FROM THE SCREEN\n");
                    sb.Append(" 0xF4A0     USE A () [] {} <> CODE ON THAT ROW\n");
                    sb.Append(" BACK       ABANDON THIS PASSWORD\n");
                    sb.Append("\n LIKENESS = LETTERS RIGHT IN THE RIGHT PLACE.\n");
                    sb.Append(" A CODE REMOVES A DUD OR RESETS ATTEMPTS.\n");
                    break;
                default:
                    sb.Append(" 1-9        RUN A MENU ROW, OR TYPE ITS NAME\n");
                    sb.Append(" BACK       RETURN TO THE MENU\n");
                    break;
            }

            sb.Append(" LOGOUT     LEAVE THE TERMINAL\n");
            sb.Append(" ARROWS     MOVE    ENTER  SELECT    ESC  LEAVE\n");
            sb.Append("\n ENTER TO RETURN.");
        }

        private static void AppendLink(StringBuilder sb, string linkId, string text, bool selected, bool noParse = false)
        {
            sb.Append("<link=\"").Append(linkId).Append("\">");
            if (selected)
                sb.Append("<mark=").Append(SelectionMark).Append("><color=").Append(SelectedText).Append('>');
            if (noParse)
                sb.Append("<noparse>").Append(text).Append("</noparse>");
            else
                sb.Append(text);
            if (selected)
                sb.Append("</color></mark>");
            sb.Append("</link>");
        }

        private static void AppendLeader(StringBuilder sb, string label, string value)
        {
            int dots = Math.Max(2, Width - 4 - label.Length - value.Length);
            sb.Append(' ').Append(label).Append(' ').Append('.', dots).Append(' ').Append(value).Append('\n');
        }

        private static void AppendWrapped(StringBuilder sb, string text)
        {
            int limit = Width - 2;
            foreach (string paragraph in text.Split('\n'))
            {
                int lineLength = 0;
                sb.Append(' ');
                foreach (string word in paragraph.Split(' '))
                {
                    if (word.Length == 0)
                        continue;

                    string piece = Clip(word, limit);
                    if (lineLength > 0 && lineLength + 1 + piece.Length > limit)
                    {
                        sb.Append("\n ");
                        lineLength = 0;
                    }
                    else if (lineLength > 0)
                    {
                        sb.Append(' ');
                        lineLength++;
                    }

                    sb.Append(piece);
                    lineLength += piece.Length;
                }

                sb.Append('\n');
            }
        }

        private static string LockersWord(in MainframeTerminalSnapshot snapshot)
        {
            if (snapshot.LockersTotal <= 0)
                return "NONE";
            if (snapshot.LockersSealed <= 0)
                return "ALL OPEN";
            return snapshot.LockersSealed.ToString(CultureInfo.InvariantCulture) + " SEALED";
        }

        private static MainframeActionState ActionState(in MainframeTerminalSnapshot snapshot, MainframeAction action)
        {
            int index = (int)action;
            return snapshot.Actions != null && index < snapshot.Actions.Length
                ? snapshot.Actions[index]
                : new MainframeActionState(MainframeActionAvailability.Unavailable, 0f, null);
        }

        private static MainframeActionDifficulty DifficultyOf(in MainframeTerminalSnapshot snapshot, MainframeAction action)
        {
            int index = (int)action;
            return snapshot.Difficulties != null && index < snapshot.Difficulties.Length
                ? snapshot.Difficulties[index]
                : MainframeActionDifficulty.Hard;
        }

        // The bound Interact key as the page prints it; the key cell sits in noparse so a key name never reads as rich text.
        private static string KeyName(string key) => key?.ToUpperInvariant();

        private static string Seconds(float seconds) =>
            Math.Max(0, (int)Math.Ceiling(seconds)).ToString(CultureInfo.InvariantCulture);

        private static string Clip(string text, int width) =>
            text.Length <= width ? text : text.Substring(0, width);
    }
}
