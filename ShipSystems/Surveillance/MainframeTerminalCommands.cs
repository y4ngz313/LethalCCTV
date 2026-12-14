using System;
using System.Collections.Generic;
using System.Text;
using Y4NGZCompany.Facility.Mainframe;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal enum MainframeTerminalCommandKind
    {
        /// <summary>Enter on an empty prompt: act on the highlighted row or board entry.</summary>
        Activate,
        Login,
        Logout,
        Help,
        Back,
        Row,
        Word,
        Address,
        Unknown
    }

    internal readonly struct MainframeTerminalCommand
    {
        internal readonly MainframeTerminalCommandKind Kind;
        internal readonly int Row;
        internal readonly string Text;

        internal MainframeTerminalCommand(MainframeTerminalCommandKind kind, int row = 0, string text = null)
        {
            Kind = kind;
            Row = row;
            Text = text ?? string.Empty;
        }
    }

    /// <summary>The OS menu rows, in display order. Rows 1-5 are the server-run actions.</summary>
    internal static class MainframeTerminalMenu
    {
        internal const int RowCount = 9;
        internal const int LockerCodesRow = 6;
        internal const int LogOutRow = 7;
        internal const int IntercomRow = 8;
        internal const int CamerasRow = 9;

        private static readonly string[] Labels =
        {
            "OPEN STORAGE LOCKERS",
            "SECURITY OFF",
            "SCRAP SCAN",
            "ENTRANCE BEACON",
            "SPAWN SUPPRESSION",
            "LOCKER CODES",
            "LOG OUT",
            "INTERCOM",
            "CAMERAS"
        };

        private static readonly MainframeAction[] RowActions =
        {
            MainframeAction.OpenStashes,
            MainframeAction.SecurityOff,
            MainframeAction.ScrapScan,
            MainframeAction.EntranceBeacon,
            MainframeAction.SpawnSuppress
        };

        // Typed names. A command matches a row when it equals one of these words, or is a prefix
        // of one at least three letters long (the ship terminal's own shortest-prefix habit).
        private static readonly string[][] Keywords =
        {
            new[] { "OPEN", "LOCKERS", "STASHES", "STORAGE", "OPEN STORAGE LOCKERS", "OPEN LOCKERS", "OPEN STASHES" },
            new[] { "SECURITY", "SECURITY OFF" },
            new[] { "SCAN", "SCRAP", "SCRAP SCAN" },
            new[] { "BEACON", "ENTRANCE", "ENTRANCE BEACON" },
            new[] { "SPAWN", "SUPPRESS", "SUPPRESSION", "SPAWN SUPPRESSION" },
            new[] { "CODES", "CODE", "LOCKER CODES" },
            new[] { "LOGOUT", "LOG OUT" },
            new[] { "INTERCOM" },
            new[] { "CAMERAS", "CAMERA", "CAM", "CAMS", "CCTV", "FEEDS" }
        };

        internal static string Label(int row) =>
            row >= 1 && row <= RowCount ? Labels[row - 1] : string.Empty;

        internal static bool TryGetAction(int row, out MainframeAction action)
        {
            if (row >= 1 && row <= RowActions.Length)
            {
                action = RowActions[row - 1];
                return true;
            }

            action = MainframeAction.Login;
            return false;
        }

        internal static string ActionLabel(MainframeAction action)
        {
            for (int i = 0; i < RowActions.Length; i++)
            {
                if (RowActions[i] == action)
                    return Labels[i];
            }

            return "LOG IN";
        }

        internal static int MatchRow(string command)
        {
            if (string.IsNullOrEmpty(command))
                return 0;

            if (int.TryParse(command, out int number))
                return number >= 1 && number <= RowCount ? number : 0;

            for (int row = 0; row < Keywords.Length; row++)
            {
                foreach (string keyword in Keywords[row])
                {
                    if (string.Equals(keyword, command, StringComparison.Ordinal))
                        return row + 1;
                }
            }

            if (command.Length < 3)
                return 0;

            for (int row = 0; row < Keywords.Length; row++)
            {
                foreach (string keyword in Keywords[row])
                {
                    if (keyword.StartsWith(command, StringComparison.Ordinal))
                        return row + 1;
                }
            }

            return 0;
        }
    }

    internal static class MainframeTerminalCommands
    {
        internal const int MaxInputLength = 20;

        /// <summary>
        /// Upper-cases, trims and collapses inner spaces. Anything that is not a letter, a digit
        /// or a space is dropped, so the prompt never carries rich-text markup.
        /// </summary>
        internal static string Normalize(string raw)
        {
            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            var sb = new StringBuilder(raw.Length);
            bool pendingSpace = false;
            foreach (char c in raw)
            {
                if (c == ' ' || c == '\t')
                {
                    pendingSpace = sb.Length > 0;
                    continue;
                }

                char upper = char.ToUpperInvariant(c);
                if (!IsAllowed(upper))
                    continue;

                if (pendingSpace)
                    sb.Append(' ');
                pendingSpace = false;
                sb.Append(upper);
            }

            return sb.ToString();
        }

        /// <summary>The characters a player can type at the prompt.</summary>
        internal static bool IsAllowed(char upper) =>
            (upper >= 'A' && upper <= 'Z') || (upper >= '0' && upper <= '9') || upper == ' ';

        /// <summary>The INTERCOM and CAMERAS prompts take no characters (V is the push-to-talk key on INTERCOM;
        /// A/D cycle facility feeds on CAMERAS); every other page types as <see cref="IsAllowed(char)"/> says.</summary>
        internal static bool IsAllowed(MainframeTerminalPage page, char upper) =>
            page != MainframeTerminalPage.Intercom
            && page != MainframeTerminalPage.Cameras
            && IsAllowed(upper);

        internal static MainframeTerminalCommand Parse(
            string raw,
            MainframeTerminalPage page,
            bool rowsEnabled,
            IReadOnlyList<string> boardWords)
        {
            string text = Normalize(raw);
            if (text.Length == 0)
                return new MainframeTerminalCommand(MainframeTerminalCommandKind.Activate);

            // A board word always wins over a command of the same spelling.
            if (page == MainframeTerminalPage.Game && Contains(boardWords, text))
                return new MainframeTerminalCommand(MainframeTerminalCommandKind.Word, text: text);

            switch (text)
            {
                case "HELP":
                    return new MainframeTerminalCommand(MainframeTerminalCommandKind.Help);
                case "LOGOUT":
                case "LOG OUT":
                case "EXIT":
                case "QUIT":
                    return new MainframeTerminalCommand(MainframeTerminalCommandKind.Logout);
                case "BACK":
                case "CANCEL":
                case "RETURN":
                    return new MainframeTerminalCommand(MainframeTerminalCommandKind.Back);
                case "LOGIN":
                case "LOG IN":
                case "LOGON":
                    return new MainframeTerminalCommand(MainframeTerminalCommandKind.Login);
            }

            if (page == MainframeTerminalPage.Game)
            {
                if (TryParseAddress(text, out string address))
                    return new MainframeTerminalCommand(MainframeTerminalCommandKind.Address, text: address);
                if (IsLetters(text))
                    return new MainframeTerminalCommand(MainframeTerminalCommandKind.Word, text: text);
                return new MainframeTerminalCommand(MainframeTerminalCommandKind.Unknown, text: text);
            }

            if (rowsEnabled)
            {
                int row = MainframeTerminalMenu.MatchRow(text);
                if (row == MainframeTerminalMenu.LogOutRow)
                    return new MainframeTerminalCommand(MainframeTerminalCommandKind.Logout);
                if (row != 0)
                    return new MainframeTerminalCommand(MainframeTerminalCommandKind.Row, row);
            }

            return new MainframeTerminalCommand(MainframeTerminalCommandKind.Unknown, text: text);
        }

        /// <summary>A dump-row address: four hex digits, with or without the 0x the board prints.</summary>
        internal static bool TryParseAddress(string text, out string address)
        {
            address = null;
            if (string.IsNullOrEmpty(text))
                return false;

            string digits = text.StartsWith("0X", StringComparison.Ordinal) ? text.Substring(2) : text;
            if (digits.Length != 4)
                return false;

            foreach (char c in digits)
            {
                bool hex = (c >= '0' && c <= '9') || (c >= 'A' && c <= 'F');
                if (!hex)
                    return false;
            }

            address = "0x" + digits;
            return true;
        }

        internal static bool SameAddress(string a, string b)
        {
            return TryParseAddress(Normalize(a), out string left)
                && TryParseAddress(Normalize(b), out string right)
                && string.Equals(left, right, StringComparison.Ordinal);
        }

        private static bool IsLetters(string text)
        {
            foreach (char c in text)
            {
                if (c < 'A' || c > 'Z')
                    return false;
            }

            return true;
        }

        private static bool Contains(IReadOnlyList<string> words, string text)
        {
            if (words == null)
                return false;

            for (int i = 0; i < words.Count; i++)
            {
                if (string.Equals(words[i], text, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }
    }
}
