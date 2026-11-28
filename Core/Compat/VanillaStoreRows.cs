using System;
using System.Text;

namespace Y4NGZCompany.Core.Compat
{
    /// <summary>
    /// #1904: LethalCCTV's two rows in the vanilla STORE page's SHIP UPGRADES block, applied to the
    /// text the terminal already shows. OpenBodyCams' Bodycam row goes while its buy entry is
    /// removed, and an owned CCTV Terminal reads <see cref="OwnedStatus"/> instead of its price.
    /// Pure text so the terminal regression links it unchanged.
    /// </summary>
    internal static class VanillaStoreRows
    {
        internal const string OwnedStatus = "INSTALLED";

        private const string StoreHeading = "SHIP UPGRADES";
        private const string Separator = "//";
        private const string PricePrefix = "Price:";
        // CCTVTerminalUnlockable.UnlockableName; that file needs game types this one must not.
        private const string CctvTerminalName = "CCTV Terminal";
        private const string BodycamKey = "bodycam";
        private const string BodycamsKey = "bodycams";
        private static readonly string CctvTerminalKey = NameKey(CctvTerminalName);

        /// <summary>
        /// The store text with the Bodycam row removed (<paramref name="hideBodycam"/>) and the CCTV
        /// Terminal's price replaced by <see cref="OwnedStatus"/> (<paramref name="cctvTerminalOwned"/>).
        /// Every other byte is kept; any other page, or nothing to change, returns <paramref name="text"/> itself.
        /// </summary>
        internal static string Apply(string text, bool hideBodycam, bool cctvTerminalOwned)
        {
            if (string.IsNullOrEmpty(text) || (!hideBodycam && !cctvTerminalOwned) || !HasStoreHeading(text))
                return text;

            StringBuilder result = null;
            int copied = 0;
            for (int start = 0; start < text.Length;)
            {
                int newline = text.IndexOf('\n', start);
                int next = newline < 0 ? text.Length : newline + 1;
                int end = newline < 0 ? text.Length : (newline > start && text[newline - 1] == '\r' ? newline - 1 : newline);
                if (TryReadRow(text, start, end, out int separator, out int statusStart))
                {
                    if (hideBodycam && (KeyEquals(text, start, separator, BodycamKey) || KeyEquals(text, start, separator, BodycamsKey)))
                    {
                        result = result ?? new StringBuilder(text.Length);
                        result.Append(text, copied, start - copied);
                        copied = next;
                    }
                    else if (cctvTerminalOwned && KeyEquals(text, start, separator, CctvTerminalKey)
                        && StartsWith(text, statusStart, end, PricePrefix))
                    {
                        result = result ?? new StringBuilder(text.Length);
                        result.Append(text, copied, statusStart - copied).Append(OwnedStatus);
                        copied = end;
                    }
                }
                start = next;
            }

            if (result == null)
                return text;
            result.Append(text, copied, text.Length - copied);
            return result.ToString();
        }

        private static bool HasStoreHeading(string text)
        {
            for (int start = 0; start < text.Length;)
            {
                int newline = text.IndexOf('\n', start);
                int end = newline < 0 ? text.Length : newline;
                if (StartsWith(text, SkipSpace(text, start, end), end, StoreHeading))
                    return true;
                start = end + 1;
            }
            return false;
        }

        /// <summary>
        /// A row: a line with <c>//</c>. Its name is everything before the first one; the key drops
        /// the indent, the <c>*</c> bullet and the spacing. Its status starts at the first non-space after it.
        /// </summary>
        private static bool TryReadRow(string text, int start, int end, out int separator, out int statusStart)
        {
            separator = text.IndexOf(Separator, start, end - start, StringComparison.Ordinal);
            statusStart = separator < 0 ? end : SkipSpace(text, separator + Separator.Length, end);
            return separator >= 0;
        }

        private static int SkipSpace(string text, int index, int end)
        {
            while (index < end && char.IsWhiteSpace(text[index]))
                index++;
            return index;
        }

        private static bool StartsWith(string text, int index, int end, string prefix)
        {
            return end - index >= prefix.Length
                && string.Compare(text, index, prefix, 0, prefix.Length, StringComparison.OrdinalIgnoreCase) == 0;
        }

        /// <summary>Whether the name's letters and digits, lowercased, are exactly <paramref name="key"/>.</summary>
        private static bool KeyEquals(string text, int start, int end, string key)
        {
            int matched = 0;
            for (int i = start; i < end; i++)
            {
                char c = text[i];
                if (!char.IsLetterOrDigit(c))
                    continue;
                if (matched == key.Length || char.ToLowerInvariant(c) != key[matched])
                    return false;
                matched++;
            }
            return matched == key.Length;
        }

        private static string NameKey(string name)
        {
            var key = new StringBuilder(name.Length);
            foreach (char c in name)
            {
                if (char.IsLetterOrDigit(c))
                    key.Append(char.ToLowerInvariant(c));
            }
            return key.ToString();
        }
    }
}
