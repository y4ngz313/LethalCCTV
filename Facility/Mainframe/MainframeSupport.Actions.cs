using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using GameNetcodeStuff;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Security;
using Y4NGZCompany.Facility.Stash;

namespace Y4NGZCompany.Facility.Mainframe
{
    public enum MainframeAction { Login, OpenStashes, SecurityOff, ScrapScan, EntranceBeacon, SpawnSuppress }
    public enum MainframeActionDifficulty { Easy, Medium, Hard }
    public enum MainframeActionAvailability { Available, Used, Cooldown, LoginRequired, Unavailable, LockedOut }

    public readonly struct MainframeActionState
    {
        public readonly MainframeActionAvailability Availability;
        public readonly float SecondsRemaining;
        public readonly string Detail;

        public MainframeActionState(MainframeActionAvailability availability, float secondsRemaining, string detail)
        {
            Availability = availability;
            SecondsRemaining = secondsRemaining;
            Detail = detail;
        }
    }

    public readonly struct StashCodeEntry
    {
        public readonly int Index;
        public readonly string Code;
        public readonly bool Unlocked;

        public StashCodeEntry(int index, string code, bool unlocked)
        {
            Index = index;
            Code = code;
            Unlocked = unlocked;
        }
    }

    /// <summary>
    /// The mainframe's second-tier actions. The host owns the password-game sessions
    /// (<see cref="MainframeActionSessionTable"/>) and every result; every peer reads the network
    /// variables below and hears the broadcast events. Refusals answer only the sender.
    /// </summary>
    public sealed partial class MainframeSupport
    {
        private const string ActionLogPrefix = "[MoonContracts.CctvSecurity]";
        private const float LegacyHackRange = 4f + 1f;
        // Host cadence of the live session's owner range check in Update (4 Hz).
        private const float OwnerRangeCheckSeconds = 0.25f;
        private const int DifficultyBits = 2;
        private const int DifficultyMask = (1 << DifficultyBits) - 1;
        private const int DifficultiesWrittenFlag = 1 << 30;
        private const string AccessGrantedText = "ACCESS GRANTED";
        private const string LockedOutText = "LOCKED OUT";
        private const string TimedOutText = "TIMED OUT";
        private const string CancelledText = "CANCELLED";
        private const string OutOfRangeText = "OUT OF RANGE";

        private static readonly StashCodeEntry[] EmptyStashCodes = Array.Empty<StashCodeEntry>();

        private readonly NetworkVariable<int> _actionUsedMask = new NetworkVariable<int>(0,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<int> _actionDifficulties = new NetworkVariable<int>(0,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<bool> _actionSessionLive = new NetworkVariable<bool>(false,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        // "netObjectId:code,..." in stash spawn order, written at login.
        private readonly NetworkVariable<FixedString512Bytes> _stashCodeText = new NetworkVariable<FixedString512Bytes>(default,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<float> _scrapScanCooldownEndTime = new NetworkVariable<float>(0f,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<bool> _entranceBeaconOn = new NetworkVariable<bool>(false,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<int> _operatorPlayerId = new NetworkVariable<int>(-1,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        private MainframeActionSessionTable _sessions;
        private uint _localSessionToken;
        private float _ownerRangeCheckAt;
        private float _operatorRangeCheckAt;

        public int OperatorPlayerId => _operatorPlayerId.Value;
        public bool HasActiveOperator => IsValidOperatorOccupant(_operatorPlayerId.Value, out _);

        public bool IsOccupiedByOther(PlayerControllerB player)
        {
            if (!IsValidOperatorOccupant(_operatorPlayerId.Value, out _))
                return false;

            return player == null || _operatorPlayerId.Value != (int)player.playerClientId;
        }

        public event Action<bool, int> OperatorClaimResolved;
        public event Action<int> OperatorChanged;

        private readonly List<ulong> _stashCodeIds = new List<ulong>(8);
        private readonly List<string> _stashCodeValues = new List<string>(8);
        private readonly List<CompanyStashController> _stashCodeControllers = new List<CompanyStashController>(8);
        private readonly List<StashCodeEntry> _stashCodeEntries = new List<StashCodeEntry>(8);
        private string _parsedStashCodeText;

        public MainframeActionState GetActionState(MainframeAction kind)
        {
            float now = ServerTimeNow();
            var inputs = new MainframeActionInputs(
                IsPhysicalMainframe,
                LockoutRemaining,
                _isHacked.Value,
                _actionUsedMask.Value,
                Mathf.Max(0f, _scrapScanCooldownEndTime.Value - now),
                CompanyStashController.CountLockedSpawned(),
                CctvSecurityState.Current.SecurityOff,
                _actionSessionLive.Value);
            return MainframeActionSessionTable.ResolveState(kind, inputs);
        }

        public MainframeActionDifficulty GetDifficulty(MainframeAction kind)
        {
            int packed = _actionDifficulties.Value;
            if ((packed & DifficultiesWrittenFlag) == 0 || !MainframeActionSessionTable.IsKnown(kind))
                return DefaultDifficulty(kind);

            int value = (packed >> ((int)kind * DifficultyBits)) & DifficultyMask;
            return value <= (int)MainframeActionDifficulty.Hard ? (MainframeActionDifficulty)value : DefaultDifficulty(kind);
        }

        public IReadOnlyList<StashCodeEntry> StashCodes
        {
            get
            {
                if (!_isHacked.Value)
                    return EmptyStashCodes;

                RefreshParsedStashCodes();
                _stashCodeEntries.Clear();
                for (int i = 0; i < _stashCodeIds.Count; i++)
                {
                    CompanyStashController stash = ResolveStashCodeController(i);
                    _stashCodeEntries.Add(new StashCodeEntry(i + 1, _stashCodeValues[i], stash != null && stash.IsUnlocked));
                }

                return _stashCodeEntries;
            }
        }

        /// <summary>
        /// True on the peer whose player owns the session <paramref name="token"/> names: every peer
        /// hears every session's events, so a terminal UI filters on this.
        /// </summary>
        public bool IsLocalActionSession(uint token) => token != 0u && token == _localSessionToken;

        public void RequestBeginAction(MainframeAction kind)
        {
            if (IsSpawned)
                BeginActionServerRpc((int)kind);
        }

        public void SubmitActionWord(MainframeAction kind, uint token, string word)
        {
            if (IsSpawned)
                SubmitActionWordServerRpc((int)kind, token, word ?? string.Empty);
        }

        public void UseBracket(MainframeAction kind, uint token, int bracketIndex)
        {
            if (IsSpawned)
                UseBracketServerRpc((int)kind, token, bracketIndex);
        }

        public void CancelAction(MainframeAction kind, uint token)
        {
            if (IsSpawned)
                CancelActionServerRpc((int)kind, token);
        }

        public void RequestOperatorClaim()
        {
            if (IsSpawned)
                RequestOperatorClaimServerRpc();
        }

        public void ReleaseOperatorClaim()
        {
            if (IsSpawned)
                ReleaseOperatorClaimServerRpc();
        }

        internal void ResetRoundOperatorServer()
        {
            if (IsServer && _operatorPlayerId.Value != -1)
                _operatorPlayerId.Value = -1;
        }

        public event Action<MainframeAction, uint, int, MainframeActionDifficulty> ActionBegan;
        public event Action<MainframeAction, uint, int, int, string> ActionAttempt;
        public event Action<MainframeAction, uint, int, MainframeBracketEffect, int> BracketUsed;
        /// <summary>
        /// Every peer: a session ended or a begin was refused. Success texts: ACCESS GRANTED,
        /// STASHES OPENED n, SECURITY OFFLINE, TOTAL VALUE $n, BEACON ACTIVE, VENTS SEALED n MIN.
        /// A live session that fails: LOCKED OUT, TIMED OUT, CANCELLED, OUT OF RANGE. A refused
        /// begin (token 0, sent to the sender only): LOCKED OUT, ALREADY USED, COOLDOWN,
        /// LOGIN REQUIRED, IN USE, NO TERMINAL, NO LOCKED STASHES, UNKNOWN ACTION, UNAVAILABLE,
        /// OUT OF RANGE.
        /// </summary>
        public event Action<MainframeAction, uint, bool, string> ActionCompleted;
        public event Action<float> LockoutChanged;

        partial void OnActionsNetworkSpawn()
        {
            _lockoutEndTime.OnValueChanged += OnLockoutEndTimeChanged;
            _operatorPlayerId.OnValueChanged += OnOperatorPlayerIdChanged;
            if (!IsServer)
                return;

            _actionDifficulties.Value = PackConfiguredDifficulties();
            if (NetworkManager != null)
                NetworkManager.OnClientDisconnectCallback += OnActionClientDisconnected;
        }

        partial void OnActionsNetworkDespawn()
        {
            _lockoutEndTime.OnValueChanged -= OnLockoutEndTimeChanged;
            _operatorPlayerId.OnValueChanged -= OnOperatorPlayerIdChanged;
            if (NetworkManager != null)
                NetworkManager.OnClientDisconnectCallback -= OnActionClientDisconnected;
            if (IsServer)
                _operatorPlayerId.Value = -1;
            _sessions?.Close();
            _localSessionToken = 0u;
            MainframeActionEffects.ReleaseMainframe(this);
        }

        private void OnOperatorPlayerIdChanged(int previousValue, int newValue)
        {
            try { OperatorChanged?.Invoke(newValue); }
            catch (Exception ex) { LogListenerFailure(nameof(OperatorChanged), ex); }
        }

        private void Update()
        {
            if (!IsSpawned || !IsPhysicalMainframe)
                return;

            if (IsServer)
            {
                TickOperatorOccupantServer();
                if (_sessions != null && _sessions.HasLiveSession)
                    TickLiveSessionServer();
            }

            if (Active == this)
                MainframeActionEffects.TickPresentation(this, _entranceBeaconOn.Value);

            TickScanNode();
        }

        private void TickOperatorOccupantServer()
        {
            if (_operatorPlayerId.Value < 0)
                return;

            float now = Time.unscaledTime;
            if (now < _operatorRangeCheckAt)
                return;

            _operatorRangeCheckAt = now + OwnerRangeCheckSeconds;
            if (IsLockedOut || !IsValidOperatorOccupant(_operatorPlayerId.Value, out _))
                _operatorPlayerId.Value = -1;
        }

        [ServerRpc(RequireOwnership = false)]
        public void RequestOperatorClaimServerRpc(ServerRpcParams rpcParams = default)
        {
            if (!IsServer || !IsPhysicalMainframe)
                return;

            ulong sender = rpcParams.Receive.SenderClientId;
            PlayerControllerB candidate = FindPlayerBySender(sender);
            if (candidate == null || candidate.isPlayerDead || !candidate.isPlayerControlled ||
                IsLockedOut || Vector3.Distance(candidate.transform.position, transform.position) > LegacyHackRange)
            {
                OperatorClaimResultClientRpc(false, _operatorPlayerId.Value, TargetClient(sender));
                return;
            }

            int candidateId = (int)candidate.playerClientId;
            int currentId = _operatorPlayerId.Value;
            if (currentId >= 0 && currentId != candidateId)
            {
                if (IsValidOperatorOccupant(currentId, out _))
                {
                    OperatorClaimResultClientRpc(false, currentId, TargetClient(sender));
                    return;
                }
            }

            _operatorPlayerId.Value = candidateId;
            _operatorRangeCheckAt = Time.unscaledTime + OwnerRangeCheckSeconds;
            OperatorClaimResultClientRpc(true, candidateId, TargetClient(sender));
        }

        [ServerRpc(RequireOwnership = false)]
        public void ReleaseOperatorClaimServerRpc(ServerRpcParams rpcParams = default)
        {
            if (!IsServer)
                return;

            ulong sender = rpcParams.Receive.SenderClientId;
            PlayerControllerB senderPlayer = FindPlayerBySender(sender);
            if (senderPlayer != null && _operatorPlayerId.Value == (int)senderPlayer.playerClientId)
            {
                _operatorPlayerId.Value = -1;
            }
            else if (_operatorPlayerId.Value >= 0 && !IsValidOperatorOccupant(_operatorPlayerId.Value, out _))
            {
                _operatorPlayerId.Value = -1;
            }
        }

        [ClientRpc]
        private void OperatorClaimResultClientRpc(bool granted, int operatorPlayerId, ClientRpcParams clientRpcParams = default)
        {
            try { OperatorClaimResolved?.Invoke(granted, operatorPlayerId); }
            catch (Exception ex) { LogListenerFailure(nameof(OperatorClaimResolved), ex); }
        }

        // Host: a live session also ends without input from its owner. 120 s idle closes it TIMED OUT;
        // an owner who died, left or walked beyond range closes it OUT OF RANGE (checked 4 times a
        // second on the local clock). Either close, like the Submit/UseBracket range close, spends no
        // attempt, starts no lockout and counts no trip.
        private void TickLiveSessionServer()
        {
            if (_sessions.IsIdle(ServerTimeNow()))
            {
                CloseLiveSessionServer(TimedOutText, "idle");
                return;
            }

            float now = Time.unscaledTime;
            if (now < _ownerRangeCheckAt)
                return;

            _ownerRangeCheckAt = now + OwnerRangeCheckSeconds;
            if (!IsSenderAtMainframe(_sessions.OwnerClientId, out float distance))
                CloseLiveSessionServer(OutOfRangeText, $"owner-out-of-range distance={distance:0.0}");
        }

        [ServerRpc(RequireOwnership = false)]
        private void BeginActionServerRpc(int kind, ServerRpcParams rpcParams = default)
        {
            if (!IsServer)
                return;

            ulong sender = rpcParams.Receive.SenderClientId;
            var action = (MainframeAction)kind;
            MainframeActionState state = GetActionState(action);
            if (state.Availability != MainframeActionAvailability.Available)
            {
                string reason = RefusalText(state);
                CctvModuleConfig.Log?.LogInfo(
                    $"{ActionLogPrefix} MAINFRAME_ACTION_REFUSED kind={DescribeKind(kind)} sender={sender} reason='{reason}'.");
                ActionCompletedClientRpc(kind, 0u, false, reason, TargetClient(sender));
                return;
            }

            // Actions run at the physical mainframe only.
            if (!IsSenderAtMainframe(sender, out float distance))
            {
                CctvModuleConfig.Log?.LogInfo(
                    $"{ActionLogPrefix} MAINFRAME_ACTION_REFUSED kind={DescribeKind(kind)} sender={sender} reason='{OutOfRangeText}' distance={distance:0.0}.");
                ActionCompletedClientRpc(kind, 0u, false, OutOfRangeText, TargetClient(sender));
                return;
            }

            if (_operatorPlayerId.Value >= 0 &&
                IsValidOperatorOccupant(_operatorPlayerId.Value, out PlayerControllerB occupant) &&
                occupant.actualClientId != sender)
            {
                CctvModuleConfig.Log?.LogInfo(
                    $"{ActionLogPrefix} MAINFRAME_ACTION_REFUSED kind={DescribeKind(kind)} sender={sender} reason='{MainframeActionSessionTable.InUseDetail}' occupant={_operatorPlayerId.Value}.");
                ActionCompletedClientRpc(kind, 0u, false, MainframeActionSessionTable.InUseDetail, TargetClient(sender));
                return;
            }

            if (_sessions == null)
                _sessions = new MainframeActionSessionTable(Environment.TickCount ^ (int)NetworkObjectId);

            MainframeActionDifficulty difficulty = GetDifficulty(action);
            if (!_sessions.TryBegin(action, difficulty, sender, ServerTimeNow()))
            {
                ActionCompletedClientRpc(kind, 0u, false, MainframeActionSessionTable.InUseDetail, TargetClient(sender));
                return;
            }

            _actionSessionLive.Value = true;
            CctvModuleConfig.Log?.LogInfo(
                $"{ActionLogPrefix} MAINFRAME_ACTION_BEGIN kind={action} token={_sessions.Token} sender={sender} difficulty={difficulty}.");
            ActionBeganClientRpc(kind, _sessions.Token, _sessions.Seed, (int)difficulty, sender);
        }

        [ServerRpc(RequireOwnership = false)]
        private void SubmitActionWordServerRpc(int kind, uint token, string word, ServerRpcParams rpcParams = default)
        {
            if (!IsServer)
                return;

            ulong sender = rpcParams.Receive.SenderClientId;
            var action = (MainframeAction)kind;
            if (_sessions == null || !_sessions.Matches(action, token, sender))
            {
                LogIgnored("submit", kind, token, sender);
                return;
            }

            if (!IsSenderAtMainframe(sender, out float distance))
            {
                CloseLiveSessionServer(OutOfRangeText, $"owner-out-of-range distance={distance:0.0}");
                return;
            }

            MainframeSubmitResult result = _sessions.Submit(action, token, sender, word, ServerTimeNow());
            switch (result.Outcome)
            {
                case MainframeSubmitOutcome.Wrong:
                    CctvModuleConfig.Log?.LogInfo(
                        $"{ActionLogPrefix} MAINFRAME_ACTION_ATTEMPT kind={action} token={token} attemptsLeft={result.AttemptsLeft} likeness={result.Likeness}.");
                    ActionAttemptClientRpc(kind, token, result.AttemptsLeft, result.Likeness, result.Word);
                    break;
                case MainframeSubmitOutcome.Success:
                    _actionSessionLive.Value = false;
                    CompleteActionServer(action, token, sender);
                    break;
                case MainframeSubmitOutcome.Failed:
                    _actionSessionLive.Value = false;
                    ActionAttemptClientRpc(kind, token, 0, result.Likeness, result.Word);
                    FailActionServer(action, token, sender);
                    break;
                default:
                    LogIgnored("submit-word", kind, token, sender);
                    break;
            }
        }

        [ServerRpc(RequireOwnership = false)]
        private void UseBracketServerRpc(int kind, uint token, int bracketIndex, ServerRpcParams rpcParams = default)
        {
            if (!IsServer)
                return;

            ulong sender = rpcParams.Receive.SenderClientId;
            var action = (MainframeAction)kind;
            if (_sessions == null || !_sessions.Matches(action, token, sender))
            {
                LogIgnored("bracket", kind, token, sender);
                return;
            }

            if (!IsSenderAtMainframe(sender, out float distance))
            {
                CloseLiveSessionServer(OutOfRangeText, $"owner-out-of-range distance={distance:0.0}");
                return;
            }

            MainframeBracketResult result = _sessions.UseBracket(action, token, sender, bracketIndex, ServerTimeNow());
            if (!result.Used)
            {
                LogIgnored($"bracket-{bracketIndex}", kind, token, sender);
                return;
            }

            CctvModuleConfig.Log?.LogInfo(
                $"{ActionLogPrefix} MAINFRAME_ACTION_BRACKET kind={action} token={token} index={bracketIndex} effect={result.Effect} attemptsLeft={result.AttemptsLeft}.");
            BracketUsedClientRpc(kind, token, bracketIndex, (int)result.Effect, result.AttemptsLeft);
        }

        [ServerRpc(RequireOwnership = false)]
        private void CancelActionServerRpc(int kind, uint token, ServerRpcParams rpcParams = default)
        {
            if (!IsServer)
                return;

            ulong sender = rpcParams.Receive.SenderClientId;
            if (_sessions == null || !_sessions.Cancel((MainframeAction)kind, token, sender))
            {
                LogIgnored("cancel", kind, token, sender);
                return;
            }

            _actionSessionLive.Value = false;
            CctvModuleConfig.Log?.LogInfo(
                $"{ActionLogPrefix} MAINFRAME_ACTION_COMPLETE kind={DescribeKind(kind)} token={token} success=False result='{CancelledText}'.");
            ActionCompletedClientRpc(kind, token, false, CancelledText);
        }

        [ClientRpc]
        private void ActionBeganClientRpc(int kind, uint token, int seed, int difficulty, ulong ownerClientId, ClientRpcParams clientRpcParams = default)
        {
            if (NetworkManager != null && ownerClientId == NetworkManager.LocalClientId)
                _localSessionToken = token;

            try { ActionBegan?.Invoke((MainframeAction)kind, token, seed, (MainframeActionDifficulty)difficulty); }
            catch (Exception ex) { LogListenerFailure(nameof(ActionBegan), ex); }
        }

        [ClientRpc]
        private void ActionAttemptClientRpc(int kind, uint token, int attemptsLeft, int likeness, string word, ClientRpcParams clientRpcParams = default)
        {
            try { ActionAttempt?.Invoke((MainframeAction)kind, token, attemptsLeft, likeness, word ?? string.Empty); }
            catch (Exception ex) { LogListenerFailure(nameof(ActionAttempt), ex); }
        }

        [ClientRpc]
        private void BracketUsedClientRpc(int kind, uint token, int bracketIndex, int effect, int attemptsLeft, ClientRpcParams clientRpcParams = default)
        {
            try { BracketUsed?.Invoke((MainframeAction)kind, token, bracketIndex, (MainframeBracketEffect)effect, attemptsLeft); }
            catch (Exception ex) { LogListenerFailure(nameof(BracketUsed), ex); }
        }

        [ClientRpc]
        private void ActionCompletedClientRpc(int kind, uint token, bool success, string resultText, ClientRpcParams clientRpcParams = default)
        {
            if (token != 0u && token == _localSessionToken)
                _localSessionToken = 0u;
            if (success && kind == (int)MainframeAction.ScrapScan)
                MainframeActionEffects.PulseScrapOutlines(this);

            try { ActionCompleted?.Invoke((MainframeAction)kind, token, success, resultText ?? string.Empty); }
            catch (Exception ex) { LogListenerFailure(nameof(ActionCompleted), ex); }
        }

        [ClientRpc]
        private void PulseUnlockedLockersClientRpc(ulong[] unlockedNetworkObjectIds, ClientRpcParams clientRpcParams = default)
        {
            MainframeActionEffects.PulseUnlockedLockerOutlines(this, unlockedNetworkObjectIds);
        }

        partial void HandleLegacyHackResultServer(ServerRpcParams rpcParams)
        {
            ulong sender = rpcParams.Receive.SenderClientId;
            if (!IsSenderAtMainframe(sender, out float distance))
            {
                CctvModuleConfig.Log?.LogInfo(
                    $"{ActionLogPrefix} MAINFRAME_LEGACY_REJECTED sender={sender} distance={distance:0.0}.");
                return;
            }

            // A live session (IN USE) owns the Login result, as Used and LockedOut do: a legacy
            // completion would log in a second time when that session ends.
            MainframeActionState state = GetActionState(MainframeAction.Login);
            bool inUse = state.Availability == MainframeActionAvailability.Unavailable &&
                state.Detail == MainframeActionSessionTable.InUseDetail;
            if (inUse || state.Availability == MainframeActionAvailability.Used || state.Availability == MainframeActionAvailability.LockedOut)
            {
                CctvModuleConfig.Log?.LogInfo(
                    $"{ActionLogPrefix} MAINFRAME_LEGACY_IGNORED sender={sender} state={(inUse ? MainframeActionSessionTable.InUseDetail : state.Availability.ToString())}.");
                return;
            }

            CompleteActionServer(MainframeAction.Login, 0u, sender);
        }

        private void CompleteActionServer(MainframeAction action, uint token, ulong sender)
        {
            string result;
            switch (action)
            {
                case MainframeAction.Login:
                    _isHacked.Value = true;
                    WriteStashCodesServer();
                    result = AccessGrantedText;
                    break;
                case MainframeAction.OpenStashes:
                    var unlockedLockerIds = new List<ulong>(8);
                    int opened = CompanyStashController.UnlockAllFromMainframeServer(unlockedLockerIds);
                    result = $"LOCKERS OPENED {opened}";
                    if (opened > 0)
                        PulseUnlockedLockersClientRpc(unlockedLockerIds.ToArray());
                    break;
                case MainframeAction.SecurityOff:
                    SecurityTripDirector.ApplySecurityOffServer();
                    MainframeActionEffects.DisableHazardsServer();
                    result = "SECURITY OFFLINE";
                    break;
                case MainframeAction.ScrapScan:
                    int total = MainframeActionEffects.TotalFacilityScrapValue();
                    float cooldown = Mathf.Clamp(CctvModuleConfig.MainframeScrapScanCooldownSeconds?.Value ?? 60f, 0f, 600f);
                    _scrapScanCooldownEndTime.Value = cooldown > 0f ? ServerTimeNow() + cooldown : 0f;
                    result = $"TOTAL VALUE ${total}";
                    break;
                case MainframeAction.EntranceBeacon:
                    _entranceBeaconOn.Value = true;
                    result = "BEACON ACTIVE";
                    break;
                case MainframeAction.SpawnSuppress:
                    float minutes = Mathf.Clamp(CctvModuleConfig.MainframeSpawnSuppressMinutes?.Value ?? 4f, 0.5f, 15f);
                    MainframeActionEffects.HoldInsideSpawnsServer(this, minutes);
                    result = $"VENTS SEALED {minutes.ToString("0.#", CultureInfo.InvariantCulture)} MIN";
                    break;
                default:
                    return;
            }

            if (action != MainframeAction.Login && action != MainframeAction.ScrapScan)
                _actionUsedMask.Value |= MainframeActionSessionTable.UsedBit(action);

            CctvModuleConfig.Log?.LogInfo(
                $"{ActionLogPrefix} MAINFRAME_ACTION_COMPLETE kind={action} token={token} sender={sender} success=True result='{result}'.");
            ActionCompletedClientRpc((int)action, token, true, result);
        }

        // Lockout and a Mainframe-origin trip at the mainframe, for the failing player.
        private void FailActionServer(MainframeAction action, uint token, ulong sender)
        {
            if (_sessions != null && _sessions.HasLiveSession)
                CloseLiveSessionServer(LockedOutText, "lockout");

            _lockoutEndTime.Value = ServerTimeNow() + CctvSupportState.MainframeLockoutSeconds;
            PlayerControllerB player = FindPlayerBySender(sender);
            bool counted = player != null &&
                SecurityTripDirector.ReportTripServer(player.playerClientId, transform.position, SecurityTripOrigin.Mainframe);
            CctvModuleConfig.Log?.LogInfo(
                $"{ActionLogPrefix} MAINFRAME_ACTION_COMPLETE kind={action} token={token} sender={sender} success=False result='{LockedOutText}' " +
                $"lockoutSeconds={CctvSupportState.MainframeLockoutSeconds:0} player={(player != null ? player.playerClientId.ToString() : "none")} tripCounted={counted}.");
            ActionCompletedClientRpc((int)action, token, false, LockedOutText);
        }

        private void CloseLiveSessionServer(string resultText, string reason)
        {
            if (_sessions == null || !_sessions.HasLiveSession)
                return;

            MainframeAction kind = _sessions.Kind;
            uint token = _sessions.Token;
            _sessions.Close();
            _actionSessionLive.Value = false;
            CctvModuleConfig.Log?.LogInfo(
                $"{ActionLogPrefix} MAINFRAME_ACTION_COMPLETE kind={kind} token={token} success=False result='{resultText}' reason={reason}.");
            ActionCompletedClientRpc((int)kind, token, false, resultText);
        }

        public void OnActionClientDisconnected(ulong clientId)
        {
            if (!IsServer)
                return;

            if (_operatorPlayerId.Value >= 0)
            {
                if (!IsValidOperatorOccupant(_operatorPlayerId.Value, out PlayerControllerB occupant) ||
                    occupant.actualClientId == clientId)
                {
                    _operatorPlayerId.Value = -1;
                }
            }

            if (_sessions != null && _sessions.HasLiveSession && _sessions.OwnerClientId == clientId)
                CloseLiveSessionServer(TimedOutText, "owner-disconnected");
        }

        private void OnLockoutEndTimeChanged(float previous, float current)
        {
            try { LockoutChanged?.Invoke(LockoutRemaining); }
            catch (Exception ex) { LogListenerFailure(nameof(LockoutChanged), ex); }
        }

        private void WriteStashCodesServer()
        {
            var stashes = new List<CompanyStashController>(8);
            CompanyStashController.CopySpawnedInSpawnOrder(stashes);
            var text = new StringBuilder(64);
            int written = 0;
            for (int i = 0; i < stashes.Count; i++)
            {
                int code = stashes[i].AssignedCodeServer;
                if (code < 0)
                    continue;

                string entry = (text.Length > 0 ? "," : string.Empty) +
                    stashes[i].NetworkObjectId.ToString(CultureInfo.InvariantCulture) + ":" +
                    code.ToString("D4", CultureInfo.InvariantCulture);
                if (text.Length + entry.Length > FixedString512Bytes.UTF8MaxLengthInBytes)
                {
                    CctvModuleConfig.Log?.LogWarning(
                        $"{ActionLogPrefix} MAINFRAME_STASH_CODES truncated at {written}/{stashes.Count}: the replicated list is full.");
                    break;
                }

                text.Append(entry);
                written++;
            }

            _stashCodeText.Value = new FixedString512Bytes(text.ToString());
            CctvModuleConfig.Log?.LogInfo($"{ActionLogPrefix} MAINFRAME_STASH_CODES written={written} spawned={stashes.Count}.");
        }

        private void RefreshParsedStashCodes()
        {
            string text = _stashCodeText.Value.ToString();
            if (string.Equals(text, _parsedStashCodeText, StringComparison.Ordinal))
                return;

            _parsedStashCodeText = text;
            _stashCodeIds.Clear();
            _stashCodeValues.Clear();
            _stashCodeControllers.Clear();
            if (string.IsNullOrEmpty(text))
                return;

            string[] entries = text.Split(',');
            for (int i = 0; i < entries.Length; i++)
            {
                string entry = entries[i];
                int colon = entry.IndexOf(':');
                if (colon <= 0 ||
                    !ulong.TryParse(entry.Substring(0, colon), NumberStyles.None, CultureInfo.InvariantCulture, out ulong id) ||
                    !int.TryParse(entry.Substring(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out int code))
                    continue;

                _stashCodeIds.Add(id);
                _stashCodeValues.Add(code.ToString("D4", CultureInfo.InvariantCulture));
                _stashCodeControllers.Add(null);
            }
        }

        private CompanyStashController ResolveStashCodeController(int index)
        {
            CompanyStashController stash = _stashCodeControllers[index];
            if (stash != null)
                return stash;

            NetworkManager manager = NetworkManager;
            if (manager == null || manager.SpawnManager == null ||
                !manager.SpawnManager.SpawnedObjects.TryGetValue(_stashCodeIds[index], out NetworkObject netObject) ||
                netObject == null)
                return null;

            stash = netObject.GetComponent<CompanyStashController>();
            _stashCodeControllers[index] = stash;
            return stash;
        }

        private static int PackConfiguredDifficulties()
        {
            int packed = DifficultiesWrittenFlag;
            packed |= Pack(MainframeAction.Login, CctvModuleConfig.MainframeActionDifficultyLogin);
            packed |= Pack(MainframeAction.OpenStashes, CctvModuleConfig.MainframeActionDifficultyOpenStashes);
            packed |= Pack(MainframeAction.SecurityOff, CctvModuleConfig.MainframeActionDifficultySecurityOff);
            packed |= Pack(MainframeAction.ScrapScan, CctvModuleConfig.MainframeActionDifficultyScrapScan);
            packed |= Pack(MainframeAction.EntranceBeacon, CctvModuleConfig.MainframeActionDifficultyEntranceBeacon);
            packed |= Pack(MainframeAction.SpawnSuppress, CctvModuleConfig.MainframeActionDifficultySpawnSuppress);
            return packed;
        }

        private static int Pack(MainframeAction kind, BepInEx.Configuration.ConfigEntry<MainframeActionDifficulty> entry)
        {
            MainframeActionDifficulty value = entry?.Value ?? DefaultDifficulty(kind);
            if (value < MainframeActionDifficulty.Easy || value > MainframeActionDifficulty.Hard)
                value = DefaultDifficulty(kind);
            return (int)value << ((int)kind * DifficultyBits);
        }

        private static MainframeActionDifficulty DefaultDifficulty(MainframeAction kind)
        {
            switch (kind)
            {
                case MainframeAction.Login:
                    return MainframeActionDifficulty.Easy;
                case MainframeAction.OpenStashes:
                case MainframeAction.EntranceBeacon:
                    return MainframeActionDifficulty.Medium;
                default:
                    return MainframeActionDifficulty.Hard;
            }
        }

        private static string RefusalText(in MainframeActionState state)
        {
            switch (state.Availability)
            {
                case MainframeActionAvailability.LockedOut: return LockedOutText;
                case MainframeActionAvailability.Used: return "ALREADY USED";
                case MainframeActionAvailability.Cooldown: return "COOLDOWN";
                case MainframeActionAvailability.LoginRequired: return "LOGIN REQUIRED";
                default: return string.IsNullOrEmpty(state.Detail) ? "UNAVAILABLE" : state.Detail;
            }
        }

        private static string DescribeKind(int kind) =>
            MainframeActionSessionTable.IsKnown((MainframeAction)kind) ? ((MainframeAction)kind).ToString() : kind.ToString(CultureInfo.InvariantCulture);

        private static void LogIgnored(string what, int kind, uint token, ulong sender)
        {
            CctvModuleConfig.Log?.LogInfo(
                $"{ActionLogPrefix} MAINFRAME_ACTION_IGNORED what={what} kind={DescribeKind(kind)} token={token} sender={sender}.");
        }

        private static void LogListenerFailure(string eventName, Exception ex)
        {
            CctvModuleConfig.Log?.LogWarning($"{ActionLogPrefix} Mainframe {eventName} listener failed: {ex}");
        }

        private static ClientRpcParams TargetClient(ulong clientId)
        {
            return new ClientRpcParams
            {
                Send = new ClientRpcSendParams
                {
                    TargetClientIds = new[] { clientId }
                }
            };
        }

        // Mainframe actions run at the physical mainframe only. The sender's player must be
        // alive, controlled and within the legacy RPC range of this mainframe.
        private bool IsSenderAtMainframe(ulong sender, out float distance)
        {
            PlayerControllerB player = FindPlayerBySender(sender);
            if (player == null || player.isPlayerDead || !player.isPlayerControlled)
            {
                distance = float.PositiveInfinity;
                return false;
            }

            distance = Vector3.Distance(player.transform.position, transform.position);
            return distance <= LegacyHackRange;
        }

        private bool IsValidOperatorOccupant(int operatorId, out PlayerControllerB occupant)
        {
            occupant = FindPlayerById(operatorId);
            if (occupant == null || occupant.isPlayerDead || !occupant.isPlayerControlled)
                return false;

            return Vector3.Distance(occupant.transform.position, transform.position) <= LegacyHackRange + 0.5f;
        }

        private static PlayerControllerB FindPlayerById(int playerId)
        {
            if (playerId < 0)
                return null;

            PlayerControllerB[] players = StartOfRound.Instance != null ? StartOfRound.Instance.allPlayerScripts : null;
            if (players == null)
                return null;

            if (playerId < players.Length)
            {
                PlayerControllerB direct = players[playerId];
                if (direct != null && (int)direct.playerClientId == playerId)
                    return direct;
            }

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB candidate = players[i];
                if (candidate != null && (int)candidate.playerClientId == playerId)
                    return candidate;
            }

            return null;
        }

        private static PlayerControllerB FindPlayerBySender(ulong senderClientId)
        {
            PlayerControllerB[] players = StartOfRound.Instance != null ? StartOfRound.Instance.allPlayerScripts : null;
            if (players == null)
                return null;

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player != null && player.isPlayerControlled && player.actualClientId == senderClientId)
                    return player;
            }

            return null;
        }
    }
}
