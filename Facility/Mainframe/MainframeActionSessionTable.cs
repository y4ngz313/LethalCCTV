using System;

namespace Y4NGZCompany.Facility.Mainframe
{
    public enum MainframeSubmitOutcome { Ignored, Wrong, Success, Failed }

    public readonly struct MainframeSubmitResult
    {
        public readonly MainframeSubmitOutcome Outcome;
        public readonly int AttemptsLeft;
        public readonly int Likeness;
        /// <summary>The guess as the host compared it: trimmed and upper-case.</summary>
        public readonly string Word;

        public MainframeSubmitResult(MainframeSubmitOutcome outcome, int attemptsLeft, int likeness, string word)
        {
            Outcome = outcome;
            AttemptsLeft = attemptsLeft;
            Likeness = likeness;
            Word = word;
        }
    }

    public readonly struct MainframeBracketResult
    {
        public readonly bool Used;
        public readonly MainframeBracketEffect Effect;
        public readonly int AttemptsLeft;
        /// <summary>Word index a RemoveDud bracket removes; -1 for RestoreAttempts.</summary>
        public readonly int DudIndex;

        public MainframeBracketResult(bool used, MainframeBracketEffect effect, int attemptsLeft, int dudIndex)
        {
            Used = used;
            Effect = effect;
            AttemptsLeft = attemptsLeft;
            DudIndex = dudIndex;
        }
    }

    /// <summary>The replicated facts <see cref="MainframeActionSessionTable.ResolveState"/> reads.</summary>
    public readonly struct MainframeActionInputs
    {
        public readonly bool IsPhysical;
        public readonly float LockoutRemaining;
        public readonly bool IsHacked;
        public readonly int UsedMask;
        public readonly float ScrapScanCooldownRemaining;
        public readonly int LockedStashCount;
        public readonly bool SecurityOff;
        public readonly bool SessionLive;

        public MainframeActionInputs(bool isPhysical, float lockoutRemaining, bool isHacked, int usedMask,
            float scrapScanCooldownRemaining, int lockedStashCount, bool securityOff, bool sessionLive)
        {
            IsPhysical = isPhysical;
            LockoutRemaining = lockoutRemaining;
            IsHacked = isHacked;
            UsedMask = usedMask;
            ScrapScanCooldownRemaining = scrapScanCooldownRemaining;
            LockedStashCount = lockedStashCount;
            SecurityOff = securityOff;
            SessionLive = sessionLive;
        }
    }

    /// <summary>
    /// Host bookkeeping for the one live password-game session a mainframe allows (#1741): token,
    /// board seed, owner, attempts, used brackets and the word check against
    /// <see cref="MainframePasswordBoard"/>. Pure and UnityEngine-free; times are server seconds
    /// supplied by the caller.
    /// </summary>
    public sealed class MainframeActionSessionTable
    {
        public const int MaxAttempts = 4;
        public const float IdleTimeoutSeconds = 120f;
        public const string NoTerminalDetail = "NO TERMINAL";
        public const string InUseDetail = "IN USE";
        public const string NoLockedStashesDetail = "NO LOCKED STASHES";
        public const string UnknownActionDetail = "UNKNOWN ACTION";

        private const int MaxWordLength = 32;
        private const int MaxTrackedBrackets = 31;

        private readonly Random _rng;
        private MainframePasswordBoard _board;
        private int _usedBrackets;
        private uint _lastToken;

        public bool HasLiveSession { get; private set; }
        public MainframeAction Kind { get; private set; }
        public uint Token { get; private set; }
        public int Seed { get; private set; }
        public MainframeActionDifficulty Difficulty { get; private set; }
        public ulong OwnerClientId { get; private set; }
        public int AttemptsLeft { get; private set; }
        public float LastActivityAt { get; private set; }
        public MainframePasswordBoard Board => _board;

        public MainframeActionSessionTable(int seed)
        {
            _rng = new Random(seed);
        }

        /// <summary>Opens a session with a fresh token and board seed; false while one is live.</summary>
        public bool TryBegin(MainframeAction kind, MainframeActionDifficulty difficulty, ulong ownerClientId, float now)
        {
            if (HasLiveSession)
                return false;

            uint token;
            do
            {
                token = (uint)_rng.Next(1, int.MaxValue);
            }
            while (token == _lastToken);
            _lastToken = token;

            int seed = _rng.Next();
            _board = MainframePasswordBoard.Generate(seed, difficulty);
            _usedBrackets = 0;
            HasLiveSession = true;
            Kind = kind;
            Token = token;
            Seed = seed;
            Difficulty = difficulty;
            OwnerClientId = ownerClientId;
            AttemptsLeft = MaxAttempts;
            LastActivityAt = now;
            return true;
        }

        /// <summary>True when <paramref name="token"/> is the live session's and the sender owns it.</summary>
        public bool Matches(MainframeAction kind, uint token, ulong senderClientId)
        {
            return HasLiveSession && token != 0u && token == Token && kind == Kind && senderClientId == OwnerClientId;
        }

        /// <summary>
        /// Checks a guess (ordinal, upper-case). A wrong guess costs one attempt; the last one is
        /// <see cref="MainframeSubmitOutcome.Failed"/>. Success and failure close the session. A
        /// foreign or stale token, or an empty or oversized word, is ignored and costs nothing.
        /// </summary>
        public MainframeSubmitResult Submit(MainframeAction kind, uint token, ulong senderClientId, string word, float now)
        {
            if (!Matches(kind, token, senderClientId))
                return new MainframeSubmitResult(MainframeSubmitOutcome.Ignored, AttemptsLeft, 0, null);

            string guess = NormalizeWord(word);
            if (guess == null)
                return new MainframeSubmitResult(MainframeSubmitOutcome.Ignored, AttemptsLeft, 0, null);

            LastActivityAt = now;
            string answer = _board.Answer;
            int likeness = MainframePasswordBoard.Likeness(guess, answer);
            if (string.Equals(guess, answer, StringComparison.Ordinal))
            {
                int left = AttemptsLeft;
                Close();
                return new MainframeSubmitResult(MainframeSubmitOutcome.Success, left, likeness, guess);
            }

            AttemptsLeft--;
            if (AttemptsLeft > 0)
                return new MainframeSubmitResult(MainframeSubmitOutcome.Wrong, AttemptsLeft, likeness, guess);

            AttemptsLeft = 0;
            Close();
            return new MainframeSubmitResult(MainframeSubmitOutcome.Failed, 0, likeness, guess);
        }

        /// <summary>
        /// Spends bracket pair <paramref name="bracketIndex"/>: each index once per session.
        /// RemoveDud never removes the answer; RestoreAttempts sets attempts back to
        /// <see cref="MaxAttempts"/>.
        /// </summary>
        public MainframeBracketResult UseBracket(MainframeAction kind, uint token, ulong senderClientId, int bracketIndex, float now)
        {
            if (!Matches(kind, token, senderClientId) || bracketIndex < 0 ||
                bracketIndex >= _board.Brackets.Count || bracketIndex >= MaxTrackedBrackets)
                return new MainframeBracketResult(false, MainframeBracketEffect.RemoveDud, AttemptsLeft, -1);

            int bit = 1 << bracketIndex;
            if ((_usedBrackets & bit) != 0)
                return new MainframeBracketResult(false, MainframeBracketEffect.RemoveDud, AttemptsLeft, -1);

            BracketPair pair = _board.Brackets[bracketIndex];
            int dudIndex = -1;
            if (pair.Effect == MainframeBracketEffect.RemoveDud)
            {
                dudIndex = pair.DudIndex;
                if (dudIndex < 0 || dudIndex >= _board.Words.Count ||
                    string.Equals(_board.Words[dudIndex], _board.Answer, StringComparison.Ordinal))
                    return new MainframeBracketResult(false, pair.Effect, AttemptsLeft, -1);
            }

            _usedBrackets |= bit;
            LastActivityAt = now;
            if (pair.Effect == MainframeBracketEffect.RestoreAttempts)
                AttemptsLeft = MaxAttempts;
            return new MainframeBracketResult(true, pair.Effect, AttemptsLeft, dudIndex);
        }

        /// <summary>The owner leaves the game: closes the session; false for a foreign or stale token.</summary>
        public bool Cancel(MainframeAction kind, uint token, ulong senderClientId)
        {
            if (!Matches(kind, token, senderClientId))
                return false;

            Close();
            return true;
        }

        public bool IsIdle(float now) => HasLiveSession && now - LastActivityAt >= IdleTimeoutSeconds;

        public void Close()
        {
            HasLiveSession = false;
            Token = 0u;
            AttemptsLeft = 0;
            _board = null;
            _usedBrackets = 0;
        }

        public static bool IsKnown(MainframeAction kind) =>
            kind >= MainframeAction.Login && kind <= MainframeAction.SpawnSuppress;

        public static int UsedBit(MainframeAction kind) => 1 << (int)kind;

        /// <summary>
        /// The availability of <paramref name="kind"/>, first match wins: not physical, lockout;
        /// Login: hacked, live session; others: not hacked, used, Scrap Scan cooldown, no locked
        /// stash (Open Stashes), security already off (Security Off), live session.
        /// </summary>
        public static MainframeActionState ResolveState(MainframeAction kind, in MainframeActionInputs inputs)
        {
            if (!IsKnown(kind))
                return new MainframeActionState(MainframeActionAvailability.Unavailable, 0f, UnknownActionDetail);
            if (!inputs.IsPhysical)
                return new MainframeActionState(MainframeActionAvailability.Unavailable, 0f, NoTerminalDetail);
            if (inputs.LockoutRemaining > 0f)
                return new MainframeActionState(MainframeActionAvailability.LockedOut, inputs.LockoutRemaining, string.Empty);

            if (kind == MainframeAction.Login)
            {
                if (inputs.IsHacked)
                    return new MainframeActionState(MainframeActionAvailability.Used, 0f, string.Empty);
                if (inputs.SessionLive)
                    return new MainframeActionState(MainframeActionAvailability.Unavailable, 0f, InUseDetail);
                return new MainframeActionState(MainframeActionAvailability.Available, 0f, string.Empty);
            }

            if (!inputs.IsHacked)
                return new MainframeActionState(MainframeActionAvailability.LoginRequired, 0f, string.Empty);
            if ((inputs.UsedMask & UsedBit(kind)) != 0)
                return new MainframeActionState(MainframeActionAvailability.Used, 0f, string.Empty);
            if (kind == MainframeAction.ScrapScan && inputs.ScrapScanCooldownRemaining > 0f)
                return new MainframeActionState(MainframeActionAvailability.Cooldown, inputs.ScrapScanCooldownRemaining, string.Empty);
            if (kind == MainframeAction.OpenStashes && inputs.LockedStashCount <= 0)
                return new MainframeActionState(MainframeActionAvailability.Unavailable, 0f, NoLockedStashesDetail);
            if (kind == MainframeAction.SecurityOff && inputs.SecurityOff)
                return new MainframeActionState(MainframeActionAvailability.Used, 0f, string.Empty);
            if (inputs.SessionLive)
                return new MainframeActionState(MainframeActionAvailability.Unavailable, 0f, InUseDetail);
            return new MainframeActionState(MainframeActionAvailability.Available, 0f, string.Empty);
        }

        private static string NormalizeWord(string word)
        {
            if (string.IsNullOrWhiteSpace(word))
                return null;

            string trimmed = word.Trim();
            return trimmed.Length > MaxWordLength ? null : trimmed.ToUpperInvariant();
        }
    }
}
