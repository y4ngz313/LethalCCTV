using System;
using System.Collections;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Contracts._Shared;
using Y4NGZCompany.Core;
using Y4NGZCompany.Experience.Scan;
using Y4NGZCompany.Facility.Security;
namespace Y4NGZCompany.Facility.Stash
{
    public sealed class CompanyStashController : NetworkBehaviour, ICompanyStashKeypadClient
    {
        public const int CodeDigits = 4;
        internal const float BodyHeightMultiplier = 1.15f;
        internal const float BodyHeight = 2f * BodyHeightMultiplier;

        private const float ResultDisplaySeconds = 1.15f;
        private const float LootSpawnDelaySeconds = 0.65f;
        private const float AuthoredCabinetScaleY = 1.0035087f;
        private const string AccessDeniedText = "Denied";
        private const string AccessGrantedText = "Granted";
        private static readonly Vector3 KeypadMountedRootLocalPosition = new Vector3(-0.17f, 1.60f, 0.26f + CompanyStashShelfSlots.CenterShift);

        private readonly NetworkVariable<bool> _isUnlocked = new NetworkVariable<bool>(
            false,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server);

        // Spawned stashes on this peer, read by the mainframe for OPEN STORAGE LOCKERS, the locker code
        // list and the locked count.
        private static readonly List<CompanyStashController> SpawnedStashes = new List<CompanyStashController>(8);
        private static readonly Comparison<CompanyStashController> BySpawnOrder =
            (a, b) => a.NetworkObjectId.CompareTo(b.NetworkObjectId);

        // Host-to-client replication for spawned locker loot scrapValue + isInFactory (#2226 W2-S3 B2).
        private readonly struct ServerPublishedLootEntry
        {
            internal readonly ulong NetworkObjectId;
            internal readonly ulong Revision;
            internal readonly int ScrapValue;
            internal readonly GrabbableObject Grabbable;
            internal readonly NetworkObject NetObj;

            internal ServerPublishedLootEntry(ulong networkObjectId, ulong revision, int scrapValue, GrabbableObject grabbable, NetworkObject netObj)
            {
                NetworkObjectId = networkObjectId;
                Revision = revision;
                ScrapValue = scrapValue;
                Grabbable = grabbable;
                NetObj = netObj;
            }
        }

        private static ulong _nextServerLootRevision;
        private static readonly LockerLootClientSyncTable ClientLootSync = new LockerLootClientSyncTable();
        private readonly List<ServerPublishedLootEntry> _serverPublishedLoot = new List<ServerPublishedLootEntry>(4);

        private int _assignedCode = -1;
        private string _displayName = StorageLockerLabels.Singular;
        private string _localInput = string.Empty;
        private float _resultDisplayUntil;

        private CompanyStashKeypadInteractor _keypad;
        private Transform _keypadVisualRoot;
        private bool _keypadScanNodeCleanupComplete;
        private Animator _animator;
        private Animation _legacyAnimation;
        private Transform _leftDoor;
        private Transform _rightDoor;
        private Quaternion _leftClosedRotation;
        private Quaternion _rightClosedRotation;
        private bool _capturedDoorRotations;
        private bool _fallbackOpening;
        private float _fallbackOpenProgress;
        private bool _openVisualStarted;
        private bool _lootSpawned;
        private bool _bodySizeInitialized;
        private bool _keypadMounted;
        private bool _localSubmitPending;
        private Coroutine _lootSpawnRoutine;

        public bool IsUnlocked => _isUnlocked.Value;
        public string DisplayName => string.IsNullOrWhiteSpace(_displayName) ? StorageLockerLabels.Singular : _displayName;
        internal bool HasLocalKeypadInput => !string.IsNullOrEmpty(_localInput);
        internal int AssignedCodeServer => _assignedCode;

        internal int ResolveOneBasedLockerNumber()
        {
            if (IsSpawned)
            {
                var ids = new List<ulong>(SpawnedStashes.Count);
                for (int i = 0; i < SpawnedStashes.Count; i++)
                {
                    CompanyStashController stash = SpawnedStashes[i];
                    if (stash != null && stash.IsSpawned)
                        ids.Add(stash.NetworkObjectId);
                }

                int rank = StorageLockerLabels.ResolveOneBasedOrder(NetworkObjectId, ids);
                if (rank > 0)
                    return rank;
            }

            return TryParseTrailingOneBasedNumber(_displayName);
        }

        internal string ResolveCctvOverlayLabel() =>
            StorageLockerLabels.FormatCctvOverlayLabel(ResolveOneBasedLockerNumber());

        internal static void ResolveLockerObjectsByNetworkIds(ulong[] networkObjectIds, List<GameObject> into)
        {
            into.Clear();
            if (networkObjectIds == null || networkObjectIds.Length == 0)
                return;

            for (int i = 0; i < networkObjectIds.Length; i++)
            {
                ulong targetId = networkObjectIds[i];
                GameObject resolved = null;
                if (NetworkManager.Singleton != null
                    && NetworkManager.Singleton.SpawnManager != null
                    && NetworkManager.Singleton.SpawnManager.SpawnedObjects.TryGetValue(targetId, out NetworkObject netObj)
                    && netObj != null)
                {
                    CompanyStashController controller = netObj.GetComponent<CompanyStashController>();
                    if (controller != null)
                        resolved = controller.gameObject;
                }

                if (resolved == null)
                {
                    for (int s = 0; s < SpawnedStashes.Count; s++)
                    {
                        CompanyStashController stash = SpawnedStashes[s];
                        if (stash != null && stash.NetworkObjectId == targetId)
                        {
                            resolved = stash.gameObject;
                            break;
                        }
                    }
                }

                if (resolved != null && !into.Contains(resolved))
                    into.Add(resolved);
            }
        }

        private static int TryParseTrailingOneBasedNumber(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return 0;

            string trimmed = name.Trim();
            int space = trimmed.LastIndexOf(' ');
            if (space < 0 || space + 1 >= trimmed.Length)
                return 0;

            return int.TryParse(trimmed.Substring(space + 1), out int parsed) && parsed > 0 ? parsed : 0;
        }

        public void InitializeAssignedCode(int code, string displayName)
        {
            _assignedCode = Mathf.Clamp(code, 0, 9999);
            if (!string.IsNullOrWhiteSpace(displayName))
                _displayName = displayName;
        }

        private void Awake()
        {
            EnsureRuntimeComponents();
        }

        private void Start()
        {
            EnsureRuntimeComponents();
            ApplyUnlockedStateLocal(force: true);
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();
            EnsureRuntimeComponents();
            CctvSupportState.RegisterRuntimeStash(this);
            if (!SpawnedStashes.Contains(this))
                SpawnedStashes.Add(this);
            _isUnlocked.OnValueChanged += OnUnlockedChanged;

            if (IsServer && _assignedCode < 0)
            {
                if (CctvSupportState.TryGetAssignedStashCode(0, out int assignedCode))
                    _assignedCode = assignedCode;
            }

            ApplyUnlockedStateLocal(force: true);
            if (!IsServer)
                RequestLootSyncServerRpc();
        }

        public override void OnNetworkDespawn()
        {
            if (_lootSpawnRoutine != null)
            {
                StopCoroutine(_lootSpawnRoutine);
                _lootSpawnRoutine = null;
            }

            _serverPublishedLoot.Clear();
            CctvSupportState.UnregisterRuntimeStash(this);
            SpawnedStashes.Remove(this);
            _isUnlocked.OnValueChanged -= OnUnlockedChanged;
            base.OnNetworkDespawn();
        }

        // Update runs the EnsureRuntimeComponents pass on a short cadence, not every frame per stash:
        // the pass repeats every failed hierarchy search (animator, doors, anchors) and re-applies the
        // scan node (Find, SetParent, collider and component writes). It is a self-heal for a
        // prefab that finishes building late; spawn, keypad presses and unlock still run it
        // directly.
        private const float RuntimeEnsureIntervalSeconds = 0.5f;
        private float _nextRuntimeEnsureAt;

        private void Update()
        {
            float now = Time.unscaledTime;
            if (now >= _nextRuntimeEnsureAt)
            {
                _nextRuntimeEnsureAt = now + RuntimeEnsureIntervalSeconds;
                EnsureRuntimeComponents();
            }
            if (!IsServer && ClientLootSync.HasPending)
                TickPendingClientLootSync();
            UpdateFallbackOpenAnimation();

            if (_resultDisplayUntil > 0f && Time.time >= _resultDisplayUntil && !IsUnlocked)
            {
                _resultDisplayUntil = 0f;
                UpdateKeypadEntryDisplay();
            }
        }

        internal void PressKeypadButtonLocally(int button, PlayerControllerB player)
        {
            EnsureRuntimeComponents();

            if (IsUnlocked)
            {
                ShowKeypadStatus(AccessGrantedText, CompanyStashKeypadDisplayState.Granted, ResultDisplaySeconds);
                return;
            }
            if (_localSubmitPending)
                return;

            if (button == CompanyStashKeypadInteractor.EnterButton)
            {
                SubmitLocalInput();
                return;
            }

            int digit = Mathf.Clamp(button, 0, 9);
            if (_localInput.Length >= CodeDigits)
                _localInput = string.Empty;

            _localInput += digit.ToString();
            UpdateKeypadEntryDisplay();
            if (_localInput.Length >= CodeDigits)
                SubmitLocalInput();
        }

        private static readonly string[] KeypadDigitTips =
        {
            "Press [0]", "Press [1]", "Press [2]", "Press [3]", "Press [4]",
            "Press [5]", "Press [6]", "Press [7]", "Press [8]", "Press [9]",
        };

        internal string GetKeypadButtonTip(int button)
        {
            if (button == CompanyStashKeypadInteractor.EnterButton)
                return "Press [Enter]";

            return KeypadDigitTips[Mathf.Clamp(button, 0, 9)];
        }

        internal string GetKeypadDisabledTip()
        {
            return IsUnlocked ? "[ Granted ]" : "[ Keypad unavailable ]";
        }

        // ICompanyStashKeypadClient. The keypad hardware (Facility/Stash/CompanyStashKeypadInteractor.cs)
        // does not name its owners; these forward its questions to the members the
        // stash already has. Explicit implementations
        // keep the members internal - nothing outside the family calls them by interface.
        bool ICompanyStashKeypadClient.IsKeypadInteractable() => IsKeypadInteractable();

        bool ICompanyStashKeypadClient.HasLocalKeypadInput => HasLocalKeypadInput;

        string ICompanyStashKeypadClient.GetKeypadButtonTip(int button) => GetKeypadButtonTip(button);

        string ICompanyStashKeypadClient.GetKeypadDisabledTip() => GetKeypadDisabledTip();

        void ICompanyStashKeypadClient.PressKeypadButtonLocally(int button, PlayerControllerB player) =>
            PressKeypadButtonLocally(button, player);

        // Pressing a locked stash's keypad reports the vault's own state.
        string ICompanyStashKeypadClient.GetKeypadLockedDisplayText() => IsUnlocked ? "GRANTED" : "LOCKED";

        CompanyStashKeypadDisplayState ICompanyStashKeypadClient.GetKeypadLockedDisplayState() =>
            IsUnlocked ? CompanyStashKeypadDisplayState.Granted : CompanyStashKeypadDisplayState.Denied;

        // The stash prefab does not always ship a display or a full button set, and a
        // synthesized one reads correctly on it, so both fallbacks stay enabled here.
        bool ICompanyStashKeypadClient.AllowsFallbackDisplayText => true;

        bool ICompanyStashKeypadClient.AllowsFallbackButtonVisuals => true;

        string ICompanyStashKeypadClient.MissingButtonVisualsWarning => null;

        internal bool IsKeypadInteractable()
        {
            return !IsUnlocked;
        }

        private void SubmitLocalInput()
        {
            if (_localInput.Length != CodeDigits)
            {
                _localInput = string.Empty;
                ShowKeypadStatus(AccessDeniedText, CompanyStashKeypadDisplayState.Denied, ResultDisplaySeconds);
                return;
            }

            if (!int.TryParse(_localInput, out int code))
            {
                _localInput = string.Empty;
                ShowKeypadStatus(AccessDeniedText, CompanyStashKeypadDisplayState.Denied, ResultDisplaySeconds);
                return;
            }

            _localSubmitPending = true;
            SubmitCodeServerRpc(code);
        }

        [ServerRpc(RequireOwnership = false)]
        private void SubmitCodeServerRpc(int code, ServerRpcParams rpcParams = default)
        {
            if (!IsServer || _isUnlocked.Value)
                return;

            if (!IsSenderCloseEnough(rpcParams.Receive.SenderClientId))
            {
                SendKeypadResultClientRpc(false, AccessDeniedText, BuildTargetClientParams(rpcParams.Receive.SenderClientId));
                return;
            }

            bool granted = _assignedCode >= 0 && Mathf.Clamp(code, 0, 9999) == _assignedCode;
            CctvModuleConfig.Log?.LogInfo($"[MoonContracts] Company Stash '{DisplayName}' keypad submit code={code:D4} assigned={(_assignedCode >= 0 ? _assignedCode.ToString("D4") : "none")} granted={granted}.");
            if (!granted)
            {
                SendKeypadResultClientRpc(false, AccessDeniedText, BuildTargetClientParams(rpcParams.Receive.SenderClientId));
                return;
            }

            _isUnlocked.Value = true;
            CctvModuleConfig.Log?.LogInfo($"[MoonContracts] Storage Locker '{DisplayName}' unlocked with code {_assignedCode:D4}.");
            SendKeypadResultClientRpc(true, AccessGrantedText, BuildTargetClientParams(rpcParams.Receive.SenderClientId));
            ApplyUnlockedStateLocal(force: true);
            BeginSpawnStashLootServer();
        }

        /// <summary>Host: OPEN STORAGE LOCKERS from the mainframe (#1741 / #2226). Loot spawns as for a keypad unlock.</summary>
        internal bool UnlockFromMainframeServer()
        {
            if (!IsServer || _isUnlocked.Value)
                return false;

            _isUnlocked.Value = true;
            CctvModuleConfig.Log?.LogInfo($"[MoonContracts] Storage Locker '{DisplayName}' unlocked via mainframe OPEN STORAGE LOCKERS.");
            ApplyUnlockedStateLocal(force: true);
            BeginSpawnStashLootServer();
            return true;
        }

        /// <summary>Host: unlocks every spawned locked locker in spawn order; returns how many opened and records their NetworkObjectIds.</summary>
        internal static int UnlockAllFromMainframeServer(List<ulong> unlockedNetworkObjectIds = null)
        {
            unlockedNetworkObjectIds?.Clear();
            var ordered = new List<CompanyStashController>(SpawnedStashes.Count);
            CopySpawnedInSpawnOrder(ordered);
            int opened = 0;
            for (int i = 0; i < ordered.Count; i++)
            {
                CompanyStashController stash = ordered[i];
                if (stash != null && stash.UnlockFromMainframeServer())
                {
                    opened++;
                    unlockedNetworkObjectIds?.Add(stash.NetworkObjectId);
                }
            }

            return opened;
        }

        /// <summary>Every peer: spawned stashes still locked (replicated unlock state).</summary>
        internal static int CountLockedSpawned()
        {
            int locked = 0;
            for (int i = SpawnedStashes.Count - 1; i >= 0; i--)
            {
                CompanyStashController stash = SpawnedStashes[i];
                if (stash == null)
                {
                    SpawnedStashes.RemoveAt(i);
                    continue;
                }

                if (!stash.IsUnlocked)
                    locked++;
            }

            return locked;
        }

        /// <summary>Spawned stashes in network spawn order (ascending NetworkObjectId).</summary>
        internal static void CopySpawnedInSpawnOrder(List<CompanyStashController> into)
        {
            into.Clear();
            for (int i = 0; i < SpawnedStashes.Count; i++)
            {
                CompanyStashController stash = SpawnedStashes[i];
                if (stash != null)
                    into.Add(stash);
            }

            into.Sort(BySpawnOrder);
        }

        [ClientRpc]
        private void SendKeypadResultClientRpc(bool granted, string message, ClientRpcParams clientRpcParams = default)
        {
            _localInput = string.Empty;
            _localSubmitPending = false;
            ShowKeypadStatus(
                string.IsNullOrWhiteSpace(message) ? (granted ? AccessGrantedText : AccessDeniedText) : message,
                granted ? CompanyStashKeypadDisplayState.Granted : CompanyStashKeypadDisplayState.Denied,
                granted ? 0f : ResultDisplaySeconds);
        }

        private static ClientRpcParams BuildTargetClientParams(ulong clientId)
        {
            return new ClientRpcParams
            {
                Send = new ClientRpcSendParams
                {
                    TargetClientIds = new[] { clientId }
                }
            };
        }

        private void OnUnlockedChanged(bool previous, bool current)
        {
            if (current)
                ApplyUnlockedStateLocal(force: true);
        }

        private void ApplyUnlockedStateLocal(bool force)
        {
            if (!force && !IsUnlocked)
                return;

            if (IsUnlocked)
            {
                _localInput = string.Empty;
                _localSubmitPending = false;
                ShowKeypadStatus(AccessGrantedText, CompanyStashKeypadDisplayState.Granted, 0f);
                StartOpenVisualLocal();
            }
            else
            {
                UpdateKeypadEntryDisplay();
            }

            _keypad?.RefreshButtons();
            UpdateLockerScanNode();
        }

        private void UpdateKeypadEntryDisplay()
        {
            if (_keypad == null)
                return;

            char[] slots = { '_', '_', '_', '_' };
            for (int i = 0; i < Mathf.Min(_localInput.Length, slots.Length); i++)
                slots[i] = _localInput[i];

            _keypad.SetDisplayText($"{slots[0]} {slots[1]} {slots[2]} {slots[3]}", CompanyStashKeypadDisplayState.Normal);
        }

        private void ShowKeypadStatus(string text, CompanyStashKeypadDisplayState state, float seconds)
        {
            _keypad?.SetDisplayText(text, state);
            _resultDisplayUntil = seconds > 0f ? Time.time + seconds : 0f;
        }

        private void EnsureRuntimeComponents()
        {
            EnsureBodySize();

            if (_keypadVisualRoot == null)
                _keypadVisualRoot = FindKeypadVisualRoot();

            if (_keypad == null)
            {
                _keypad = GetComponentInChildren<CompanyStashKeypadInteractor>(true);
                if (_keypad == null)
                {
                    Transform host = _keypadVisualRoot != null ? _keypadVisualRoot : transform;
                    _keypad = host.gameObject.AddComponent<CompanyStashKeypadInteractor>();
                }
            }

            if (_animator == null)
                _animator = FindComponentOutsideKeypad<Animator>();
            if (_legacyAnimation == null)
                _legacyAnimation = FindComponentOutsideKeypad<Animation>();

            if (_leftDoor == null)
                _leftDoor = FindDoorTransform(rightDoor: false)
                            ?? FindChildByNameToken(transform, "door-l")
                            ?? FindChildByNameToken(transform, "door_l")
                            ?? FindChildByNameToken(transform, "leftdoor")
                            ?? FindChildByNameToken(transform, "doorleft");
            if (_rightDoor == null)
                _rightDoor = FindDoorTransform(rightDoor: true)
                             ?? FindChildByNameToken(transform, "door-r")
                             ?? FindChildByNameToken(transform, "door_r")
                             ?? FindChildByNameToken(transform, "rightdoor")
                             ?? FindChildByNameToken(transform, "doorright");

            CaptureDoorRotations();
            MountKeypadToDoor();
            EnsureScanNodes();
        }

        private void EnsureBodySize()
        {
            if (_bodySizeInitialized)
                return;

            _bodySizeInitialized = true;
            Transform cabinet = transform.Find("Cabinet");
            if (cabinet == null)
                return; // Without a shipped Cabinet child there is nothing to resize.

            // The shipped Cabinet is floor-pivoted and authored at 2 m with this
            // normalization scale. Assign absolutely: prefab preparation and a
            // clone (or a replacement controller) must never compound the resize.
            Vector3 scale = cabinet.localScale;
            scale.y = AuthoredCabinetScaleY * BodyHeightMultiplier;
            cabinet.localScale = scale;
            // The deeper rear wall moves the body midpoint back relative to the authored hinges.
            Vector3 position = cabinet.localPosition;
            position.z = -0.02734894f + CompanyStashShelfSlots.CenterShift;
            cabinet.localPosition = position;

            BoxCollider collider = GetComponent<BoxCollider>();
            if (collider != null)
            {
                // The root and reservation share the same floor centre and clearance padding.
                Vector3 center = collider.center;
                Vector3 size = collider.size;
                center.y = BodyHeight * 0.5f;
                size.y = BodyHeight + 0.08f;
                center.z = 0f;
                size.z = CompanyStashShelfSlots.BlockerDepth;
                collider.center = center;
                collider.size = size;
            }

            CompanyStashShelfSlots.EnsureSupports(cabinet);
        }

        private void BeginSpawnStashLootServer()
        {
            if (!IsServer || _lootSpawned || _lootSpawnRoutine != null)
                return;

            _lootSpawnRoutine = StartCoroutine(SpawnStashLootDelayedServer());
        }

        private IEnumerator SpawnStashLootDelayedServer()
        {
            yield return new WaitForSeconds(LootSpawnDelaySeconds);
            _lootSpawnRoutine = null;

            try
            {
                SpawnStashLootServer();
            }
            catch (Exception exception)
            {
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Storage Locker '{DisplayName}' loot rolls failed: {exception}");
            }
        }

        private void SpawnStashLootServer()
        {
            if (!IsServer || _lootSpawned)
                return;

            _lootSpawned = true;
            EnsureRuntimeComponents();

            int configuredRolls = Mathf.Max(0, CctvModuleConfig.StashLootRolls?.Value ?? 2);
            if (configuredRolls == 0)
                return;

            string rawRisk = StartOfRound.Instance != null && StartOfRound.Instance.currentLevel != null
                ? StartOfRound.Instance.currentLevel.riskLevel
                : null;
            StashRiskTier riskTier = StashLootPools.ParseRiskTier(rawRisk);
            int rollCount = StashLootPools.ResolveRollCount(riskTier, configuredRolls, UnityEngine.Random.value);
            if (rollCount <= 0)
                return;

            string poolString = StashLootPools.SelectPoolString(CctvModuleConfig.StashLootPool?.Value, riskTier);
            List<WeightedLootEntry> entries = ResolveStashLootEntries(poolString, out List<Item> items);
            if (entries.Count == 0)
            {
                CctvModuleConfig.Log?.LogInfo($"[MoonContracts] Storage Locker '{DisplayName}' has no available loot entries for risk={riskTier}; skipping {rollCount} roll(s).");
                return;
            }

            var shelfSlots = new int[CompanyStashShelfSlots.Levels];
            var floor = new List<Bounds>();
            for (int rollIndex = 0; rollIndex < rollCount; rollIndex++)
            {
                int entryIndex = WeightedLootPool.PickIndex(entries, UnityEngine.Random.value);
                if (entryIndex < 0)
                    continue;

                WeightedLootEntry entry = entries[entryIndex];
                Item item = items[entryIndex];
                if (item == null)
                    continue;

                int spawnedCount = 0;
                for (int instanceIndex = 0; instanceIndex < entry.Count; instanceIndex++)
                {
                    GameObject spawned = SpawnStashLootItem(item, riskTier, shelfSlots, floor);
                    if (spawned?.GetComponent<NetworkObject>() != null)
                        spawnedCount++;
                }

                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts] Storage Locker '{DisplayName}' (risk={riskTier}) spawned {spawnedCount}x '{item.itemName}' for roll {rollIndex + 1}/{rollCount}.");
            }
        }

        private GameObject SpawnStashLootItem(Item item, StashRiskTier riskTier, int[] shelfSlots, List<Bounds> floor)
        {
            if (item?.spawnPrefab == null)
                return null;

            int floorYRot = item.spawnPrefab.GetComponent<GrabbableObject>().floorYRot;
            float yaw = CompanyStashShelfSlots.RestYaw(transform.eulerAngles.y + 90f,
                item.itemSpawnsOnGround, floorYRot, item.floorYOffset);
            Quaternion spawnRotation = Quaternion.Euler(item.restingRotation.x, yaw, item.restingRotation.z);
            Transform propsContainer = StartOfRound.Instance?.propsContainer;
            GameObject spawned = Instantiate(item.spawnPrefab, transform.position, spawnRotation, propsContainer);
            if (spawned == null)
                return null;

            if (!spawned.activeSelf)
                spawned.SetActive(true);

            spawned.transform.position = CompanyStashShelfSlots.Place(
                transform, spawned, item, !item.itemSpawnsOnGround || floorYRot == -1, shelfSlots, floor);
            PrepareStashLoot(spawned, item, riskTier, out GrabbableObject grabbable, out int assignedScrapValue);

            NetworkObject networkObject = spawned.GetComponent<NetworkObject>();
            if (networkObject != null && !networkObject.IsSpawned)
            {
                networkObject.Spawn();
                if (propsContainer != null)
                    networkObject.TrySetParent(propsContainer);
            }

            if (networkObject != null && networkObject.IsSpawned && grabbable != null)
                PublishSpawnedLootServer(networkObject, grabbable, assignedScrapValue);

            return spawned;
        }

        private static void PrepareStashLoot(
            GameObject spawned,
            Item item,
            StashRiskTier riskTier,
            out GrabbableObject grabbable,
            out int assignedScrapValue)
        {
            grabbable = null;
            assignedScrapValue = 0;
            if (spawned == null || item == null)
                return;

            grabbable = spawned.GetComponent<GrabbableObject>();
            if (grabbable == null)
                return;

            grabbable.itemProperties = item;
            grabbable.isInFactory = true;

            if (item.isScrap && (item.minValue > 0 || item.maxValue > 0))
            {
                int value = StashLootPools.ResolveScrapValue(
                    item.minValue,
                    item.maxValue,
                    riskTier,
                    UnityEngine.Random.value);
                grabbable.SetScrapValue(value);
                assignedScrapValue = grabbable.scrapValue;
                AddLootScrapValueToLevel(assignedScrapValue);
            }
        }

        private void PublishSpawnedLootServer(NetworkObject networkObject, GrabbableObject grabbable, int scrapValue)
        {
            if (!IsServer || networkObject == null || !networkObject.IsSpawned || grabbable == null)
                return;

            ulong revision = ++_nextServerLootRevision;
            _serverPublishedLoot.Add(new ServerPublishedLootEntry(
                networkObject.NetworkObjectId,
                revision,
                scrapValue,
                grabbable,
                networkObject));

            if (IsSpawned)
                PublishLootSyncClientRpc(networkObject.NetworkObjectId, revision, scrapValue, grabbable.isInFactory);
        }

        [ServerRpc(RequireOwnership = false)]
        private void RequestLootSyncServerRpc(ServerRpcParams rpcParams = default)
        {
            if (!IsServer || !IsSpawned || _serverPublishedLoot.Count == 0)
                return;

            ClientRpcParams target = BuildTargetClientParams(rpcParams.Receive.SenderClientId);
            for (int i = 0; i < _serverPublishedLoot.Count; i++)
            {
                ServerPublishedLootEntry entry = _serverPublishedLoot[i];
                if (entry.NetObj == null || !entry.NetObj.IsSpawned || entry.Grabbable == null)
                    continue;

                PublishLootSyncClientRpc(
                    entry.NetworkObjectId,
                    entry.Revision,
                    entry.ScrapValue,
                    entry.Grabbable.isInFactory,
                    target);
            }
        }

        [ClientRpc]
        private void PublishLootSyncClientRpc(
            ulong itemNetworkObjectId,
            ulong revision,
            int scrapValue,
            bool isInFactory,
            ClientRpcParams clientRpcParams = default)
        {
            if (IsServer)
                return;

            ClientLootSync.Receive(
                itemNetworkObjectId,
                revision,
                scrapValue,
                isInFactory,
                TryResolveClientLootTarget,
                AddLootScrapValueToLevel);
        }

        internal static void TickPendingClientLootSync()
        {
            if (!ClientLootSync.HasPending)
                return;

            if (NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer)
                return;

            ClientLootSync.TickPending(TryResolveClientLootTarget);
        }

        internal static void ResetRoundLootSync()
        {
            _nextServerLootRevision = 0UL;
            ClientLootSync.Reset();
        }

        private static GrabbableLootSyncTarget TryResolveClientLootTarget(ulong networkObjectId)
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager?.SpawnManager == null)
                return null;
            if (!manager.SpawnManager.SpawnedObjects.TryGetValue(networkObjectId, out NetworkObject netObject) || netObject == null)
                return null;

            GrabbableObject grabbable = netObject.GetComponent<GrabbableObject>();
            return grabbable != null ? new GrabbableLootSyncTarget(grabbable) : null;
        }

        private sealed class GrabbableLootSyncTarget : ILockerLootClientTarget
        {
            private readonly GrabbableObject _grabbable;

            internal GrabbableLootSyncTarget(GrabbableObject grabbable)
            {
                _grabbable = grabbable;
            }

            public int ScrapValue => _grabbable.scrapValue;

            public bool IsInFactory
            {
                get => _grabbable.isInFactory;
                set => _grabbable.isInFactory = value;
            }

            public bool CanApplyPlacementState =>
                !_grabbable.isInShipRoom
                && !_grabbable.isInElevator
                && !_grabbable.isHeld
                && !_grabbable.isPocketed;

            public void SetScrapValue(int value) => _grabbable.SetScrapValue(value);
        }

        private static void AddLootScrapValueToLevel(int value)
        {
            if (RoundManager.Instance != null)
                RoundManager.Instance.totalScrapValueInLevel += Mathf.Max(0, value);
        }

        private List<WeightedLootEntry> ResolveStashLootEntries(string configuredItems, out List<Item> items)
        {
            List<WeightedLootEntry> entries = WeightedLootPool.Parse(configuredItems, rejected =>
                CctvModuleConfig.Log?.LogWarning($"[MoonContracts] Company Stash '{DisplayName}' ignored malformed stash loot entry '{rejected}'; expected name|positive rarity|positive count."));
            items = new List<Item>(entries.Count);
            StashLootPools.KeepResolved(entries, ResolveStashLootItemLogged, items);
            return entries;
        }

        private Item ResolveStashLootItemLogged(string itemName)
        {
            Item item = ResolveStashLootItem(itemName);
            if (item == null)
                CctvModuleConfig.Log?.LogInfo($"[MoonContracts] Company Stash '{DisplayName}' ignored unavailable stash loot item '{itemName}'.");
            return item;
        }

        private static Item ResolveStashLootItem(string itemName)
        {
            var items = StartOfRound.Instance?.allItemsList?.itemsList;
            if (items == null || items.Count == 0 || string.IsNullOrWhiteSpace(itemName))
                return null;

            for (int i = 0; i < items.Count; i++)
            {
                Item item = items[i];
                if (IsSpawnableStashLootItem(item)
                    && string.Equals(item.itemName, itemName, StringComparison.OrdinalIgnoreCase))
                {
                    return item;
                }
            }

            return null;
        }

        private static bool IsSpawnableStashLootItem(Item item)
        {
            return item != null
                   && item.spawnPrefab != null
                   && item.spawnPrefab.GetComponent<GrabbableObject>() != null
                   && item.spawnPrefab.GetComponent<NetworkObject>() != null;
        }

        private void EnsureScanNodes()
        {
            RemoveKeypadScanNodes();
            string header = StorageLockerLabels.FormatScanHeader(ResolveOneBasedLockerNumber());
            EnsureScanNode(transform, "CompanyStashScanNode", header, IsUnlocked ? "access granted" : "secured", new Vector3(0f, 1.05f * BodyHeightMultiplier, 0f), 0.52f);
        }

        private void RemoveKeypadScanNodes()
        {
            if (_keypadScanNodeCleanupComplete)
                return;

            _keypadScanNodeCleanupComplete = true;
            Transform legacy = FindChildByExactName(transform, "CompanyStashKeypadScanNode");
            if (legacy != null)
                Destroy(legacy.gameObject);

            ScanNodeProperties[] scanNodes = GetComponentsInChildren<ScanNodeProperties>(true);
            for (int i = 0; i < scanNodes.Length; i++)
            {
                ScanNodeProperties scanNode = scanNodes[i];
                if (scanNode == null || (legacy != null && scanNode.transform == legacy))
                    continue;
                if (!IsKeypadDescendant(scanNode.transform)
                    || !string.Equals(scanNode.headerText, "Keypad", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Transform keypadRoot = _keypadVisualRoot != null ? _keypadVisualRoot : _keypad?.transform;
                if (scanNode.transform == keypadRoot)
                    Destroy(scanNode);
                else
                    Destroy(scanNode.gameObject);
            }
        }

        private void UpdateLockerScanNode()
        {
            string header = StorageLockerLabels.FormatScanHeader(ResolveOneBasedLockerNumber());
            ScanNodeProperties[] scanNodes = GetComponentsInChildren<ScanNodeProperties>(true);
            for (int i = 0; i < scanNodes.Length; i++)
            {
                ScanNodeProperties scanNode = scanNodes[i];
                if (scanNode == null)
                    continue;
                if (StorageLockerLabels.IsLockerScanHeader(scanNode.headerText))
                {
                    scanNode.headerText = header;
                    scanNode.subText = IsUnlocked ? "access granted" : "secured";
                }
            }
        }

        private static void EnsureScanNode(Transform parent, string name, string header, string subText, Vector3 localPosition, float radius)
        {
            if (parent == null)
                return;

            Transform existing = parent.Find(name);
            GameObject scanObject = existing != null ? existing.gameObject : new GameObject(name);
            scanObject.transform.SetParent(parent, false);
            scanObject.transform.localPosition = localPosition;
            scanObject.transform.localRotation = Quaternion.identity;
            scanObject.transform.localScale = Vector3.one;

            SphereCollider collider = scanObject.GetComponent<SphereCollider>();
            if (collider == null)
                collider = scanObject.AddComponent<SphereCollider>();
            collider.enabled = true;
            collider.isTrigger = true;
            collider.center = Vector3.zero;
            collider.radius = Mathf.Max(0.1f, radius);

            ScanNodeProperties scanNode = scanObject.GetComponent<ScanNodeProperties>();
            if (scanNode == null)
                scanNode = scanObject.AddComponent<ScanNodeProperties>();
            scanNode.scrapValue = 0;
            ScanNodePolicy.Apply(scanNode, ScanNodeRole.Fixture, ScanNodePolicy.PointOfInterest, header, subText);
        }

        private void StartOpenVisualLocal()
        {
            if (_openVisualStarted)
                return;

            _openVisualStarted = true;

            if (TryPlayAuthoredOpenAnimation())
                return;

            CaptureDoorRotations();
            if (_leftDoor == null && _rightDoor == null)
                return;

            _fallbackOpening = true;
            _fallbackOpenProgress = 0f;
            CctvModuleConfig.Log?.LogInfo($"[MoonContracts] Company Stash '{DisplayName}' opening doors with fallback animation left={(_leftDoor != null ? _leftDoor.name : "none")} right={(_rightDoor != null ? _rightDoor.name : "none")}.");
        }

        private bool TryPlayAuthoredOpenAnimation()
        {
            if (_legacyAnimation != null && !IsKeypadDescendant(_legacyAnimation.transform))
            {
                _legacyAnimation.enabled = true;
                _legacyAnimation.cullingType = AnimationCullingType.AlwaysAnimate;
                AnimationState best = null;
                int bestScore = int.MinValue;
                foreach (AnimationState state in _legacyAnimation)
                {
                    if (state == null)
                        continue;

                    int score = ScoreOpenAnimationState(state);
                    if (best == null || score > bestScore)
                    {
                        best = state;
                        bestScore = score;
                    }
                }

                if (best != null)
                {
                    best.wrapMode = WrapMode.Once;
                    best.time = 0f;
                    best.speed = 1f;
                    _legacyAnimation.clip = best.clip;
                    _legacyAnimation.Play(best.name, PlayMode.StopAll);
                    return true;
                }
            }

            if (_animator != null && !IsKeypadDescendant(_animator.transform) && _animator.runtimeAnimatorController != null)
            {
                if (AnimatorHasTrigger(_animator, "Open"))
                {
                    _animator.enabled = true;
                    _animator.SetTrigger("Open");
                    return true;
                }
                if (AnimatorHasBool(_animator, "Open"))
                {
                    _animator.enabled = true;
                    _animator.SetBool("Open", true);
                    return true;
                }
            }

            return false;
        }

        private void MountKeypadToDoor()
        {
            if (_keypadMounted)
                return;

            Transform door = _rightDoor != null ? _rightDoor : _leftDoor;
            if (door == null)
                return;

            if (_keypadVisualRoot == null)
                _keypadVisualRoot = FindKeypadVisualRoot();
            Transform keypadTransform = _keypadVisualRoot;
            if (keypadTransform == null || keypadTransform == transform)
                return;

            keypadTransform.SetParent(transform, false);
            keypadTransform.localPosition = KeypadMountedRootLocalPosition;
            keypadTransform.localRotation = Quaternion.Euler(0f, 180f, 0f);
            keypadTransform.localScale = Vector3.one * 0.72f;
            keypadTransform.SetParent(door, true);
            _keypadMounted = true;
            CctvModuleConfig.Log?.LogInfo($"[MoonContracts] Company Stash '{DisplayName}' mounted keypad visual '{keypadTransform.name}' on door '{door.name}'.");
        }

        private T FindComponentOutsideKeypad<T>() where T : Component
        {
            T[] components = GetComponentsInChildren<T>(true);
            for (int i = 0; i < components.Length; i++)
            {
                T component = components[i];
                if (component != null && !IsKeypadDescendant(component.transform))
                    return component;
            }

            return null;
        }

        private bool IsKeypadDescendant(Transform candidate)
        {
            Transform keypadRoot = _keypadVisualRoot != null
                ? _keypadVisualRoot
                : (_keypad != null && _keypad.transform != transform ? _keypad.transform : null);
            return keypadRoot != null
                   && candidate != null
                   && (candidate == keypadRoot || candidate.IsChildOf(keypadRoot));
        }

        private void CaptureDoorRotations()
        {
            if (_capturedDoorRotations)
                return;

            if (_leftDoor != null)
                _leftClosedRotation = _leftDoor.localRotation;
            if (_rightDoor != null)
                _rightClosedRotation = _rightDoor.localRotation;
            _capturedDoorRotations = _leftDoor != null || _rightDoor != null;
        }

        private void UpdateFallbackOpenAnimation()
        {
            if (!_fallbackOpening)
                return;

            _fallbackOpenProgress = Mathf.MoveTowards(_fallbackOpenProgress, 1f, Time.deltaTime / 1.1f);
            float eased = Mathf.SmoothStep(0f, 1f, _fallbackOpenProgress);
            if (_leftDoor != null)
                _leftDoor.localRotation = Quaternion.Slerp(_leftClosedRotation, _leftClosedRotation * Quaternion.Euler(0f, 92f, 0f), eased);
            if (_rightDoor != null)
                _rightDoor.localRotation = Quaternion.Slerp(_rightClosedRotation, _rightClosedRotation * Quaternion.Euler(0f, -92f, 0f), eased);

            if (_fallbackOpenProgress >= 0.999f)
                _fallbackOpening = false;
        }

        private bool IsSenderCloseEnough(ulong senderClientId)
        {
            PlayerControllerB player = FindPlayer(senderClientId);
            if (player == null)
                return false;

            return InteractReach.Covers(Vector3.Distance(player.transform.position, transform.position));
        }

        private static PlayerControllerB FindPlayer(ulong senderClientId)
        {
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null)
                return null;

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player != null && player.actualClientId == senderClientId)
                    return player;
            }

            return null;
        }

        private static int ScoreOpenAnimationState(AnimationState state)
        {
            string text = ((state?.name ?? string.Empty) + " " + (state?.clip != null ? state.clip.name : string.Empty)).ToLowerInvariant();
            int score = 0;
            if (text.Contains("open"))
                score += 16;
            if (text.Contains("door"))
                score += 10;
            if (text.Contains("cabinet") || text.Contains("stash") || text.Contains("loop"))
                score += 3;
            return score;
        }

        private static bool AnimatorHasTrigger(Animator animator, string name)
        {
            return AnimatorHasParameter(animator, name, AnimatorControllerParameterType.Trigger);
        }

        private static bool AnimatorHasBool(Animator animator, string name)
        {
            return AnimatorHasParameter(animator, name, AnimatorControllerParameterType.Bool);
        }

        private static bool AnimatorHasParameter(Animator animator, string name, AnimatorControllerParameterType type)
        {
            try
            {
                AnimatorControllerParameter[] parameters = animator.parameters;
                for (int i = 0; i < parameters.Length; i++)
                {
                    AnimatorControllerParameter parameter = parameters[i];
                    if (parameter != null && parameter.type == type && string.Equals(parameter.name, name, StringComparison.Ordinal))
                        return true;
                }
            }
            catch
            {
                return false;
            }

            return false;
        }

        private static Transform FindChildByNameToken(Transform root, string token)
        {
            if (root == null || string.IsNullOrWhiteSpace(token))
                return null;
            if (root.name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildByNameToken(root.GetChild(i), token);
                if (found != null)
                    return found;
            }
            return null;
        }

        private Transform FindDoorTransform(bool rightDoor)
        {
            string[] exactNames = rightDoor
                ? new[] { "door-r", "door_r", "rightdoor", "doorright" }
                : new[] { "door-l", "door_l", "leftdoor", "doorleft" };
            Transform[] transforms = GetComponentsInChildren<Transform>(true);
            Transform best = null;
            int bestScore = int.MinValue;

            for (int i = 0; i < transforms.Length; i++)
            {
                Transform candidate = transforms[i];
                if (candidate == null || candidate == transform)
                    continue;

                int nameScore = ScoreDoorName(candidate.name, exactNames);
                if (nameScore <= 0)
                    continue;

                int score = nameScore;
                string path = BuildTransformPath(candidate).Replace('\\', '/');
                if (path.IndexOf("/skeleton/", StringComparison.OrdinalIgnoreCase) >= 0)
                    score += 80;
                if (candidate.GetComponent<Renderer>() == null)
                    score += 40;
                else
                    score -= 30;
                if (candidate.localScale.sqrMagnitude < 10f)
                    score += 10;
                else
                    score -= 20;
                if (candidate.childCount > 0)
                    score += 5;

                if (best == null || score > bestScore)
                {
                    best = candidate;
                    bestScore = score;
                }
            }

            return best;
        }

        private Transform FindKeypadVisualRoot()
        {
            Transform[] transforms = GetComponentsInChildren<Transform>(true);
            Transform best = null;
            int bestScore = int.MinValue;

            for (int i = 0; i < transforms.Length; i++)
            {
                Transform candidate = transforms[i];
                if (candidate == null || candidate == transform)
                    continue;

                string path = BuildTransformPath(candidate);
                if (path.IndexOf("ScanNode", StringComparison.OrdinalIgnoreCase) >= 0
                    || path.IndexOf("Interact", StringComparison.OrdinalIgnoreCase) >= 0
                    || path.IndexOf("Trigger", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    continue;
                }

                int score = ScoreKeypadVisualRoot(candidate);
                if (score <= 0)
                    continue;

                if (best == null || score > bestScore)
                {
                    best = candidate;
                    bestScore = score;
                }
            }

            return best;
        }

        private static int ScoreKeypadVisualRoot(Transform candidate)
        {
            string name = candidate.name ?? string.Empty;
            int score = 0;
            if (string.Equals(name, "Keypad", StringComparison.OrdinalIgnoreCase))
                score += 100;
            else if (name.IndexOf("keypad", StringComparison.OrdinalIgnoreCase) >= 0)
                score += 40;

            Renderer[] renderers = candidate.GetComponentsInChildren<Renderer>(true);
            if (renderers != null && renderers.Length > 0)
                score += 20;

            if (FindChildByExactName(candidate, "bttn9") != null)
                score += 30;
            if (FindChildByExactName(candidate, "bttnEnter") != null)
                score += 30;

            string path = BuildTransformPath(candidate);
            if (path.IndexOf("/door", StringComparison.OrdinalIgnoreCase) >= 0)
                score += 10;

            return score;
        }

        private static Transform FindChildByExactName(Transform root, string name)
        {
            if (root == null || string.IsNullOrWhiteSpace(name))
                return null;
            if (string.Equals(root.name, name, StringComparison.OrdinalIgnoreCase))
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildByExactName(root.GetChild(i), name);
                if (found != null)
                    return found;
            }
            return null;
        }

        private static int ScoreDoorName(string name, string[] exactNames)
        {
            if (string.IsNullOrWhiteSpace(name))
                return 0;

            for (int i = 0; i < exactNames.Length; i++)
            {
                if (string.Equals(name, exactNames[i], StringComparison.OrdinalIgnoreCase))
                    return 100;
            }

            string normalized = name.Replace("_", string.Empty).Replace("-", string.Empty);
            for (int i = 0; i < exactNames.Length; i++)
            {
                string exact = exactNames[i].Replace("_", string.Empty).Replace("-", string.Empty);
                if (normalized.IndexOf(exact, StringComparison.OrdinalIgnoreCase) >= 0)
                    return 35;
            }

            return 0;
        }

        private static string BuildTransformPath(Transform transform)
        {
            if (transform == null)
                return string.Empty;

            string path = transform.name;
            Transform cursor = transform.parent;
            while (cursor != null)
            {
                path = cursor.name + "/" + path;
                cursor = cursor.parent;
            }

            return path;
        }
    }
}
