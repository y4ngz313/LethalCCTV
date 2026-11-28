using System;
using System.Collections.Generic;
using System.IO;

namespace Y4NGZCompany.Facility.Mainframe
{
    public enum MainframeBracketEffect { RemoveDud, RestoreAttempts }

    public readonly struct BracketPair
    {
        public readonly int Start;
        public readonly int End;
        public readonly int Row;
        public readonly MainframeBracketEffect Effect;
        public readonly int DudIndex;

        public BracketPair(int start, int end, int row, MainframeBracketEffect effect, int dudIndex)
        {
            Start = start;
            End = end;
            Row = row;
            Effect = effect;
            DudIndex = dudIndex;
        }
    }

    public readonly struct MainframeWordSpan
    {
        public readonly int WordIndex;
        public readonly int Row;
        public readonly int Column;

        public MainframeWordSpan(int wordIndex, int row, int column)
        {
            WordIndex = wordIndex;
            Row = row;
            Column = column;
        }
    }

    public sealed class MainframePasswordBoard
    {
        public const int ColumnCount = 2, RowsPerColumn = 17, RowWidth = 12;

        private const string WordResourceName = "Y4NGZCompany.LethalCCTV.mainframe-words.txt";
        private const string FillerCharacters = "!\"#$%&'*+,-./:;=?@\\^_|~";
        private const string BracketCharacters = "()[]{}<>";
        private static readonly Lazy<List<string>[]> WordBuckets = new Lazy<List<string>[]>(LoadWordBuckets);

        public int WordLength { get; }
        public IReadOnlyList<string> Words { get; }
        public string Answer { get; }
        public IReadOnlyList<string> Rows { get; }
        public IReadOnlyList<string> RowAddresses { get; }
        public IReadOnlyList<BracketPair> Brackets { get; }
        public IReadOnlyList<MainframeWordSpan> WordSpans { get; }

        private MainframePasswordBoard(int wordLength, string[] words, string answer, string[] rows,
            string[] rowAddresses, List<BracketPair> brackets, MainframeWordSpan[] wordSpans)
        {
            WordLength = wordLength;
            Words = words;
            Answer = answer;
            Rows = rows;
            RowAddresses = rowAddresses;
            Brackets = brackets;
            WordSpans = wordSpans;
        }

        public static MainframePasswordBoard Generate(int seed, MainframeActionDifficulty d)
        {
            List<string>[] buckets = WordBuckets.Value;
            var rng = new System.Random(seed);
            int wordLength;
            int wordCount;
            switch (d)
            {
                case MainframeActionDifficulty.Easy:
                    wordLength = 5;
                    wordCount = 8;
                    break;
                case MainframeActionDifficulty.Medium:
                    wordLength = 6;
                    wordCount = 10;
                    break;
                case MainframeActionDifficulty.Hard:
                    wordLength = 7 + rng.Next(2);
                    wordCount = 12;
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(d));
            }

            List<string> bucket = buckets[wordLength - 5];
            string answer = bucket[rng.Next(bucket.Count)];
            var candidates = new List<string>(bucket.Count - 1);
            var similarCandidates = new List<string>();
            for (int i = 0; i < bucket.Count; i++)
            {
                string candidate = bucket[i];
                if (string.Equals(candidate, answer, StringComparison.Ordinal))
                    continue;
                candidates.Add(candidate);
                if (Likeness(candidate, answer) >= 1)
                    similarCandidates.Add(candidate);
            }

            var words = new string[wordCount];
            words[0] = answer;
            int nextWord = 1;
            int similarCount = wordCount / 2;
            while (nextWord <= similarCount && similarCandidates.Count > 0)
            {
                string dud = DrawWord(similarCandidates, rng);
                words[nextWord++] = dud;
                candidates.Remove(dud);
            }
            while (nextWord < wordCount)
                words[nextWord++] = DrawWord(candidates, rng);
            Shuffle(words, rng);

            const int rowCount = ColumnCount * RowsPerColumn;
            var dump = new char[rowCount * RowWidth];
            for (int i = 0; i < dump.Length; i++)
                dump[i] = FillerCharacters[rng.Next(FillerCharacters.Length)];

            var wordRows = new int[rowCount];
            for (int i = 0; i < wordRows.Length; i++)
                wordRows[i] = i;
            Shuffle(wordRows, rng);

            var wordSpans = new MainframeWordSpan[wordCount];
            for (int i = 0; i < words.Length; i++)
            {
                int row = wordRows[i];
                int column = rng.Next(0, RowWidth - wordLength + 1);
                words[i].CopyTo(0, dump, row * RowWidth + column, wordLength);
                wordSpans[i] = new MainframeWordSpan(i, row, column);
            }

            int bracketCount = d == MainframeActionDifficulty.Hard ? 3 : 4;
            bool restoreAttempts = d != MainframeActionDifficulty.Hard || rng.Next(2) == 0;
            var remainingDuds = new List<int>(wordCount - 1);
            for (int i = 0; i < words.Length; i++)
            {
                if (!string.Equals(words[i], answer, StringComparison.Ordinal))
                    remainingDuds.Add(i);
            }

            // Decide every effect before drawing any bracket placement.
            var bracketDuds = new int[bracketCount];
            for (int i = 0; i < bracketCount; i++)
            {
                if (i == 0 && restoreAttempts)
                {
                    bracketDuds[i] = -1;
                    continue;
                }
                int dud = rng.Next(remainingDuds.Count);
                bracketDuds[i] = remainingDuds[dud];
                remainingDuds.RemoveAt(dud);
            }

            var brackets = new List<BracketPair>(bracketCount);
            for (int i = 0; i < bracketCount; i++)
            {
                for (int attempt = 0; attempt < 64; attempt++)
                {
                    int row = rng.Next(rowCount);
                    int innerLength = rng.Next(0, 4);
                    int span = innerLength + 2;
                    int start = rng.Next(0, RowWidth - span + 1);
                    int offset = row * RowWidth + start;
                    if (!CanPlaceBracket(dump, offset, span))
                        continue;

                    int type = rng.Next(4) * 2;
                    dump[offset] = BracketCharacters[type];
                    dump[offset + span - 1] = BracketCharacters[type + 1];
                    MainframeBracketEffect effect = bracketDuds[i] < 0
                        ? MainframeBracketEffect.RestoreAttempts : MainframeBracketEffect.RemoveDud;
                    brackets.Add(new BracketPair(start, start + span - 1, row, effect, bracketDuds[i]));
                    break;
                }
            }

            var rows = new string[rowCount];
            var rowAddresses = new string[rowCount];
            int baseAddress = 0xF000 + rng.Next(0, 0xE0) * 0x10;
            for (int i = 0; i < rowCount; i++)
            {
                rows[i] = new string(dump, i * RowWidth, RowWidth);
                rowAddresses[i] = "0x" + (baseAddress + i * RowWidth).ToString("X4");
            }

            return new MainframePasswordBoard(wordLength, words, answer, rows, rowAddresses, brackets, wordSpans);
        }

        public static int Likeness(string guess, string answer)
        {
            if (string.IsNullOrEmpty(guess) || string.IsNullOrEmpty(answer))
                return 0;

            int matches = 0;
            int length = Math.Min(guess.Length, answer.Length);
            for (int i = 0; i < length; i++)
            {
                if (char.ToUpperInvariant(guess[i]) == char.ToUpperInvariant(answer[i]))
                    matches++;
            }
            return matches;
        }

        private static List<string>[] LoadWordBuckets()
        {
            var buckets = new List<string>[4];
            for (int i = 0; i < buckets.Length; i++)
                buckets[i] = new List<string>();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            using (Stream stream = typeof(MainframePasswordBoard).Assembly.GetManifestResourceStream(WordResourceName))
            {
                if (stream == null)
                    throw new InvalidOperationException("Missing embedded word list: " + WordResourceName);
                using (var reader = new StreamReader(stream))
                {
                    string line;
                    while ((line = reader.ReadLine()) != null)
                    {
                        string word = line.Trim();
                        if (word.Length == 0 || word[0] == '#')
                            continue;
                        word = word.ToUpperInvariant();
                        if (IsWord(word) && seen.Add(word))
                            buckets[word.Length - 5].Add(word);
                    }
                }
            }
            return buckets;
        }

        private static bool IsWord(string word)
        {
            if (word.Length < 5 || word.Length > 8)
                return false;
            for (int i = 0; i < word.Length; i++)
            {
                if (word[i] < 'A' || word[i] > 'Z')
                    return false;
            }
            return true;
        }

        private static string DrawWord(List<string> pool, System.Random rng)
        {
            int index = rng.Next(pool.Count);
            string word = pool[index];
            pool.RemoveAt(index);
            return word;
        }

        private static void Shuffle<T>(T[] values, System.Random rng)
        {
            for (int i = values.Length - 1; i > 0; i--)
            {
                int other = rng.Next(i + 1);
                T value = values[i];
                values[i] = values[other];
                values[other] = value;
            }
        }

        private static bool CanPlaceBracket(char[] dump, int offset, int span)
        {
            for (int i = offset; i < offset + span; i++)
            {
                char value = dump[i];
                if ((value >= 'A' && value <= 'Z') || BracketCharacters.IndexOf(value) >= 0)
                    return false;
            }
            return true;
        }
    }
}
