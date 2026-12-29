using System;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using BepInEx.Bootstrap;
using CSync.Lib;
using HarmonyLib;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static class CCTVTerminalUnlockable
    {
        internal const string UnlockableName = "CCTV Terminal";

        // An invisible upgrade marker that keeps the vanilla ship-upgrade spawn plumbing
        // intact. The name feeds the NetworkObject hash, so it stays stable.
        private const string PrefabName = CCTVTerminalUnlockableIdRule.PrefabName;
        private const string PlaceableHandleName = CCTVTerminalUnlockableIdRule.PlaceableHandleName;
        private const int PlaceableObjectLayer = 26;
        private static readonly Vector3 PlacementColliderSize = new Vector3(1.12f, 0.82f, 0.36f);

        private static bool _registrationAttempted;
        private static GameObject _prefabContainer;
        private static GameObject _prefab;
        private static UnlockableItem _unlockable;
        private static MethodInfo _spawnUnlockableMethod;
        private static bool _cachedPurchased;
        private static float _purchasedCacheValidUntil;
        // Set only after the vanilla store registration succeeds.
        private static bool _soldInVanillaStore;
        // Pivot-to-base distance of the built furniture, used for the placeable's
        // yOffset. Captured in BuildPrefab from the same bounds the placement collider
        // is sized from.
        private static float _defaultPlaceableYOffset;
        private static bool _vanillaStoreSpawnTipShown;
        private static StartOfRound _ownershipSession;
        private static ConfigSyncBehaviour _hostConfigSync;
        private static bool _ownershipReady;
        private static bool _freeFurnitureEnsured;

        // CSync 5.0.1 exposes LocalValue until its NetworkList has been applied.
        // Require its completion event AND a live override on clients, including after
        // disconnect (OnDestroy disables overrides and restores the local default).
        internal static bool ShipStartsWithTerminal
        {
            get
            {
                if (!HasActiveOwnershipSession())
                    return false;

                SyncedEntry<bool> setting = SurveillanceBootstrap.Config?.ShipStartsWithCctvTerminal;
                if (setting == null)
                    return false;
                if (CctvNetworkRole.IsServer())
                    return setting.LocalValue;

                return _hostConfigSync != null && _hostConfigSync.IsSpawned &&
                       setting.ValueOverridden && setting.Value;
            }
        }

        internal static void InitializeOwnership(LethalCCTVConfig config)
        {
            config.InitialSyncCompleted += OnInitialConfigSync;
            config.ShipStartsWithCctvTerminal.Changed += OnFreeSettingChanged;
        }

        private static bool HasActiveOwnershipSession()
        {
            NetworkManager network = NetworkManager.Singleton;
            GameNetworkManager game = GameNetworkManager.Instance;
            return _ownershipSession != null && StartOfRound.Instance == _ownershipSession &&
                   network != null && network.IsListening &&
                   (game == null || !game.isDisconnecting);
        }

        private static void OnInitialConfigSync(object sender, EventArgs args)
        {
            if (!HasActiveOwnershipSession() || !(sender is ConfigSyncBehaviour sync) || !sync.IsSpawned)
                return;

            _hostConfigSync = sync;
            InvalidatePurchaseCache();
            ApplyFreeEntitlement();
        }

        private static void OnFreeSettingChanged(object sender, SyncedSettingChangedEventArgs<bool> args)
        {
            InvalidatePurchaseCache();
            if (ShipStartsWithTerminal)
            {
                ApplyFreeEntitlement();
            }
            else if (TryFindUnlockable(out _, out UnlockableItem item))
            {
                // Removing the default must not revoke a grant/purchase already earned
                // in this save. Vanilla persists hasBeenUnlockedByPlayer independently.
                item.alreadyUnlocked = false;
            }
        }

        internal static void BeginOwnershipSession(StartOfRound start)
        {
            _ownershipSession = start;
            _hostConfigSync = null;
            _ownershipReady = false;
            _freeFurnitureEnsured = false;
            _vanillaStoreSpawnTipShown = false;
            ResetRuntimeOwnership();
            if (start != null)
                SyncResolvedUnlockableId(start);
        }

        internal static void BeforeLoadUnlockables()
        {
            _ownershipReady = false;
            _freeFurnitureEnsured = false;
            // Clear only memory, BEFORE vanilla restores this save's purchased/storage
            // data. alreadyUnlocked is not cleared by vanilla's own list reset.
            ResetRuntimeOwnership();
        }

        private static void ResetRuntimeOwnership()
        {
            ResetRuntimeOwnership(_unlockable);
            if (TryFindUnlockable(out _, out UnlockableItem item) && !ReferenceEquals(item, _unlockable))
                ResetRuntimeOwnership(item);
            _cachedPurchased = false;
            InvalidatePurchaseCache();
        }

        private static void ResetRuntimeOwnership(UnlockableItem item)
        {
            if (item == null)
                return;
            item.alreadyUnlocked = false;
            item.hasBeenUnlockedByPlayer = false;
            item.inStorage = false;
            item.hasBeenMoved = false;
            item.placedPosition = Vector3.zero;
            item.placedRotation = Vector3.zero;
        }

        internal static void AfterLoadUnlockables()
        {
            _ownershipReady = true;
            InvalidatePurchaseCache();
            ApplyFreeEntitlement();
        }

        internal static void AfterSyncUnlockables()
        {
            // The vanilla ClientRpc has now applied the host's paid ownership flags.
            if (CctvNetworkRole.IsServer())
                return;
            _ownershipReady = true;
            InvalidatePurchaseCache();
            SyncResolvedUnlockableId();
            ApplyFreeEntitlement();
        }

        internal static void AfterResetFurniture()
        {
            _freeFurnitureEnsured = false;
            InvalidatePurchaseCache();
            ApplyFreeEntitlement();
        }

        private static void ApplyFreeEntitlement()
        {
            if (!ShipStartsWithTerminal)
                return;

            bool server = CctvNetworkRole.IsServer();
            if (server && !_ownershipReady)
                return;
            if (!TryFindUnlockable(out int id, out UnlockableItem item))
                return;

            // Keep both the prefab template and any live client/host clones stamped with the
            // true unlockablesList index before returning on clients.
            SyncPrefabAndLiveUnlockableId(id);

            // SaveGameValues includes hasBeenUnlockedByPlayer even for alreadyUnlocked
            // items in UnlockedShipObjects. SyncShipUnlockables sends that same flag.
            // On clients the synchronized free setting also arms vanilla's owned-item
            // store guard before its later furniture sync; no purchase RPC is necessary.
            item.alreadyUnlocked = true;
            item.hasBeenUnlockedByPlayer = true;
            InvalidatePurchaseCache();
            if (!server || _freeFurnitureEnsured)
                return;

            // LoadUnlockables runs after all scene Awakes, at vanilla's furniture-spawn
            // readiness boundary. Existing/stored paid furniture is never duplicated or
            // pulled from storage. No per-frame scan or spawn retry follows success.
            _freeFurnitureEnsured = item.inStorage || EnsureFurnitureSpawned(id, item);
        }

        internal static void Register()
        {
            if (_registrationAttempted)
                return;

            _registrationAttempted = true;
            try
            {
                BuildPrefab();
                if (_unlockable == null)
                    return;

                CctvStoreListing listing = CCTVTerminalUnlockableListing.Resolve(ResolveVanillaStorePrice(),
                    Chainloader.PluginInfos.ContainsKey(CompanyAssemblyBridge.SHIP_SYSTEMS_PLUGIN_GUID));
                _unlockable.alwaysInStock = listing.AlwaysInStock;
                _unlockable.alreadyUnlocked = false;
                _unlockable.shopSelectionNode = null;
                // The key is the one Dawn imported the LethalLib-era unlockable under (LethalLib's
                // calling assembly "LethalCCTV" + "CCTV Terminal", normalised). Dawn saves
                // unlockables by key, so it must stay exactly this for upgraded saves to restore it.
                DawnLibCompat.DefineShopUnlockable("lethalcctv", "cctv_terminal", _unlockable,
                    () => CCTVTerminalUnlockableListing.ResolvePrice(ResolveVanillaStorePrice()));
                _soldInVanillaStore = listing.ListedInStore;
                SurveillanceBootstrap.Log?.LogInfo(listing.LogLine);

                DawnLibCompat.RegisterNetworkPrefab(_prefab);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] CCTV terminal unlockable registration failed: {ex.Message}");
            }
        }

        private static int? ResolveVanillaStorePrice()
        {
            try
            {
                LethalCCTVConfig config = SurveillanceBootstrap.Config;
                if (config?.CctvTerminalPrice != null)
                    return config.CctvTerminalPrice.Value;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Falling back to the default CCTV terminal price: {ex.Message}");
            }

            return null;
        }

        /// <summary>
        /// Points the store's request and confirm nodes at the unlockable's real list index
        /// (DawnLibCompat.SyncShopUnlockableIds), and stamps the same list index onto the
        /// prefab template and any already-spawned live clones so client NGO replicas never
        /// keep DawnLib's stale purchase-counter ID (e.g. colliding with Fuel Chute).
        /// Runs at Terminal.Start: after DawnLib numbered the nodes in Terminal.Awake, before
        /// anyone can open the terminal to browse or buy.
        /// </summary>
        internal static void SyncStorePurchaseIds()
        {
            if (!_soldInVanillaStore || _unlockable == null)
            {
                SyncResolvedUnlockableId();
                return;
            }

            try
            {
                if (DawnLibCompat.SyncShopUnlockableIds(_unlockable, out int previousId, out int listIndex))
                {
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV] Corrected the CCTV Terminal store purchase ID from {previousId} to its unlockables list index {listIndex}.");
                }
                else if (listIndex >= 0)
                {
                    SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] CCTV Terminal store purchase ID {listIndex} already matches its unlockable entry.");
                }
                else
                {
                    SurveillanceBootstrap.Log?.LogDebug("[LethalCCTV] CCTV Terminal store purchase ID not checked: the unlockable or its store node is not in the unlockables list.");
                }

                if (listIndex >= 0)
                    SyncPrefabAndLiveUnlockableId(listIndex);
                else
                    SyncResolvedUnlockableId();
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Failed to check the CCTV Terminal store purchase ID: {ex.Message}");
            }
        }

        /// <summary>
        /// Resolves the CCTV Terminal's real index in <c>StartOfRound.unlockablesList</c> and
        /// stamps both <see cref="_prefab"/> and any already-spawned live clones (host or client).
        /// Client-safe and idempotent: runs after scene Awakes, before <c>StartOfRound.Start</c>,
        /// at <c>Terminal.Start</c>, and before <c>StartOfRound.SyncShipUnlockablesClientRpc</c>.
        /// </summary>
        internal static void SyncResolvedUnlockableId(StartOfRound start = null)
        {
            try
            {
                if (TryFindUnlockable(start ?? StartOfRound.Instance, out int id, out _))
                    SyncPrefabAndLiveUnlockableId(id);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Failed to sync CCTV Terminal unlockable ID on prefab and live instances: {ex.Message}");
            }
        }

        private static void SyncPrefabAndLiveUnlockableId(int id)
        {
            if (id < 0)
                return;

            StampUnlockableId(_prefab, id);

            int stampedLive = StampLiveFurnitureInstances(id);
            if (stampedLive > 0)
            {
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] Stamped unlockables list index {id} onto {stampedLive} live CCTV Terminal furniture instance(s).");
            }
        }

        private static int StampLiveFurnitureInstances(int id)
        {
            if (id < 0)
                return 0;

            int changedCount = 0;

            StartOfRound start = StartOfRound.Instance;
            if (start != null &&
                start.SpawnedShipUnlockables != null &&
                start.SpawnedShipUnlockables.TryGetValue(id, out GameObject tracked) &&
                tracked != null &&
                !IsPrefabTemplateRoot(tracked) &&
                StampUnlockableId(tracked, id))
            {
                changedCount++;
            }

            uint expectedPrefabHash = 0u;
            if (_prefab != null)
            {
                NetworkObject templateNet = _prefab.GetComponent<NetworkObject>();
                if (templateNet != null)
                    expectedPrefabHash = templateNet.PrefabIdHash;
            }

            NetworkManager network = NetworkManager.Singleton;
            NetworkSpawnManager spawns = network != null ? network.SpawnManager : null;
            if (spawns != null)
            {
                foreach (NetworkObject netObj in spawns.SpawnedObjectsList)
                {
                    if (netObj == null)
                        continue;

                    GameObject candidate = netObj.gameObject;
                    if (!CCTVTerminalUnlockableIdRule.IsLiveFurnitureInstance(
                            IsPrefabTemplateRoot(candidate),
                            expectedPrefabHash,
                            netObj.PrefabIdHash,
                            candidate.name,
                            candidateHandleName: null))
                    {
                        continue;
                    }

                    if (StampUnlockableId(candidate, id))
                        changedCount++;
                }
            }

            PlaceableShipObject[] placeables = UnityEngine.Object.FindObjectsByType<PlaceableShipObject>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            for (int i = 0; i < placeables.Length; i++)
            {
                PlaceableShipObject placeable = placeables[i];
                if (placeable == null)
                    continue;

                GameObject candidateRoot = placeable.parentObject != null
                    ? placeable.parentObject.gameObject
                    : placeable.gameObject;
                NetworkObject candidateNet = candidateRoot.GetComponent<NetworkObject>();
                uint candidateHash = candidateNet != null ? candidateNet.PrefabIdHash : 0u;
                if (!CCTVTerminalUnlockableIdRule.IsLiveFurnitureInstance(
                        IsPrefabTemplateRoot(candidateRoot),
                        expectedPrefabHash,
                        candidateHash,
                        candidateRoot.name,
                        placeable.gameObject.name))
                {
                    continue;
                }

                if (StampUnlockableId(candidateRoot, id))
                    changedCount++;
            }

            return changedCount;
        }

        /// <summary>
        /// Vanilla's <c>StartOfRound.SpawnUnlockable</c> instantiates
        /// <see cref="UnlockableItem.prefabObject"/> as-is, and this prefab is kept
        /// inactive so the template never renders in the ship. Spawning a disabled
        /// NetworkObject drops its NetworkBehaviours, so every vanilla spawn wakes
        /// the template for the duration of that call, including saved hidden upgrades.
        /// <see cref="EnsureFurnitureSpawned"/> uses the same wake/restore contract.
        /// Returns true when the caller must hand the prefab back to
        /// <see cref="EndVanillaFurnitureSpawn"/>.
        /// </summary>
        internal static bool BeginVanillaFurnitureSpawn(int unlockableIndex)
        {
            if (_prefab == null)
                return false;

            try
            {
                if (!TryFindUnlockable(out int id, out UnlockableItem item) || id != unlockableIndex || item == null)
                    return false;

                StampUnlockableId(_prefab, id);
                if (ShouldUseDefaultPose(item))
                    ApplyDefaultFurniturePose(_prefab);

                if (_prefab.activeSelf)
                    return false;

                _prefab.SetActive(true);
                return true;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Failed to prepare the CCTV terminal template for a vanilla store spawn: {ex.Message}");
                return false;
            }
        }

        internal static void EndVanillaFurnitureSpawn(int unlockableIndex, bool restorePrefabInactive)
        {
            try
            {
                if (restorePrefabInactive && _prefab != null)
                    _prefab.SetActive(false);

                InvalidatePurchaseCache();

                if (TryFindUnlockable(out int id, out _) &&
                    id == unlockableIndex &&
                    TryGetSpawnedFurnitureRoot(out GameObject root))
                {
                    PrepareSpawnedFurnitureRoot(root, id);
                    if (_soldInVanillaStore && !ShipStartsWithTerminal)
                    {
                        // The marker is invisible; the access button is the affordance.
                        SurveillanceBootstrap.Log?.LogInfo(
                            $"[LethalCCTV] CCTV terminal owned in the vanilla store; no console furniture is spawned " +
                            $"(invisible upgrade marker at world={root.transform.position} shipLocal={root.transform.localPosition}).");
                        AnnounceVanillaStoreInstall();
                    }
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Failed to finish a vanilla store CCTV terminal spawn: {ex.Message}");
            }
        }

        /// <summary>
        /// The purchase as vanilla announces it to everybody. Only the host's machine spawns the unlockable, so a
        /// joined player, who may be the one who bought it, is told from here.
        /// </summary>
        internal static void AfterPurchaseAnnounced(int unlockableIndex)
        {
            if (!_soldInVanillaStore || ShipStartsWithTerminal || !TryFindUnlockable(out int id, out _) || id != unlockableIndex)
                return;

            InvalidatePurchaseCache();
            AnnounceVanillaStoreInstall();
        }

        /// <summary>
        /// Standalone (Contracted-less) profiles buy the terminal from the vanilla
        /// ship store, which gives no feedback of its own beyond the credit deduction.
        /// Since the purchase spawns no furniture at all, the only thing it adds is the
        /// access button in front of the monitor wall - behind the player, who is stood
        /// at the terminal. So the install says so once, in words.
        /// </summary>
        private static void AnnounceVanillaStoreInstall()
        {
            if (_vanillaStoreSpawnTipShown)
                return;

            _vanillaStoreSpawnTipShown = true;
            try
            {
                HUDManager.Instance?.DisplayTip(
                    "CCTV Terminal",
                    "Red button at the monitor wall.",
                    isWarning: false);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] CCTV terminal install tip failed: {ex.Message}");
            }
        }

        // The single ownership read. Every gate in this plugin - camera-to-pane binding,
        // the persistent monitor, the vanilla monitor display and its feed sync, the
        // operator station, the supplementary-camera injector and the whole purchased
        // half of the LateUpdate pass - asks this and nothing else.
        //
        // Hot path: called from several per-frame Update/LateUpdate loops. The
        // uncached computation walks the unlockables list, so the result is cached
        // on a short TTL. Purchase paths invalidate it to pick up the unlock immediately.
        internal static bool IsPurchased()
        {
            if (!HasActiveOwnershipSession())
                return false;
            if (ShipStartsWithTerminal)
                return true;
            if (!_ownershipReady)
                return false;

            if (Time.unscaledTime < _purchasedCacheValidUntil)
                return _cachedPurchased;

            _purchasedCacheValidUntil = Time.unscaledTime + 0.5f;
            _cachedPurchased = ComputeIsPurchased();
            return _cachedPurchased;
        }

        internal static void InvalidatePurchaseCache()
        {
            _purchasedCacheValidUntil = 0f;
        }

        private static bool ComputeIsPurchased()
        {
            return TryFindUnlockable(out _, out UnlockableItem item) &&
                   item != null &&
                   (item.hasBeenUnlockedByPlayer || item.alreadyUnlocked);
        }

        private static bool TryGetSpawnedFurnitureRoot(out GameObject root)
        {
            root = null;

            if (!TryFindUnlockable(out int id, out _))
                return false;

            StartOfRound start = StartOfRound.Instance;
            if (start != null &&
                start.SpawnedShipUnlockables != null &&
                start.SpawnedShipUnlockables.TryGetValue(id, out GameObject spawned) &&
                spawned != null)
            {
                if (IsPrefabTemplateRoot(spawned))
                {
                    start.SpawnedShipUnlockables.Remove(id);
                    return false;
                }

                root = spawned;
                PrepareSpawnedFurnitureRoot(root, id);
                return true;
            }

            PlaceableShipObject[] placeables = UnityEngine.Object.FindObjectsByType<PlaceableShipObject>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            for (int i = 0; i < placeables.Length; i++)
            {
                PlaceableShipObject placeable = placeables[i];
                if (placeable == null || placeable.unlockableID != id)
                    continue;

                GameObject candidateRoot = placeable.parentObject != null
                    ? placeable.parentObject.gameObject
                    : placeable.gameObject;
                if (IsPrefabTemplateRoot(candidateRoot))
                    continue;

                root = candidateRoot;
                PrepareSpawnedFurnitureRoot(root, id);
                return root != null;
            }

            return false;
        }

        private static GameObject EnsurePrefabContainer()
        {
            if (_prefabContainer != null)
                return _prefabContainer;

            _prefabContainer = new GameObject("LethalCCTV_TerminalFurniturePrefabContainer");
            _prefabContainer.hideFlags = HideFlags.HideAndDontSave;
            _prefabContainer.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(_prefabContainer);
            return _prefabContainer;
        }

        private static void BuildPrefab()
        {
            // Keep activeSelf == true under an inactive HideAndDontSave container so the
            // template never wakes in the scene (which previously triggered AutoParentToShip.Awake
            // and an inactive-GameObject StartCoroutine error when toggled for SpawnUnlockable),
            // while both host and client Netcode clones instantiate immediately active.
            GameObject root = new GameObject(PrefabName);
            root.transform.SetParent(EnsurePrefabContainer().transform, false);

            NetworkObject networkObject = root.AddComponent<NetworkObject>();
            networkObject.SynchronizeTransform = true;
            networkObject.SceneMigrationSynchronization = true;
            networkObject.SpawnWithObservers = true;
            networkObject.DontDestroyWithOwner = true;
            networkObject.AutoObjectParentSync = true;
            AssignStableNetworkHash(networkObject);

            AutoParentToShip parent = root.AddComponent<AutoParentToShip>();
            parent.overrideOffset = true;
            parent.positionOffset = ResolveDefaultLocalPosition();
            parent.rotationOffset = ResolveDefaultEuler();
            parent.disableObject = false;

            // The purchase spawns NO visible furniture. What it delivers is the armed
            // CCTVAccessButton in front of the monitor wall, exactly as a
            // Contracted-present profile behaves.
            //
            // The root is still a real spawned prefab so that nothing in the vanilla
            // ship-upgrade plumbing changes shape (StartOfRound.SpawnUnlockable still
            // instantiates + Spawns a NetworkObject, SpawnedShipUnlockables still gets
            // its entry, and the store-spawn postfix still fires). It just carries an
            // invisible placement proxy instead of a mesh.
            MeshFilter placementMesh = CreatePlacementMeshProxy(root.transform);

            Bounds placementBounds = CalculateLocalBounds(root.transform, placementMesh.transform);
            _defaultPlaceableYOffset = Mathf.Max(0f, -(placementBounds.center.y - placementBounds.extents.y));

            GameObject handle = new GameObject(PlaceableHandleName);
            handle.transform.SetParent(root.transform, worldPositionStays: false);
            handle.transform.localPosition = placementBounds.center;
            handle.transform.localRotation = Quaternion.identity;
            handle.transform.localScale = Vector3.one;
            handle.layer = PlaceableObjectLayer;
            SetTagSafe(handle, "PlaceableObject");

            BoxCollider collider = handle.AddComponent<BoxCollider>();
            collider.size = EnsureMinimumColliderSize(placementBounds.size);
            collider.center = Vector3.zero;
            // There is nothing to see and nothing to move, so build mode must not
            // be able to grab it. ShipBuildModeManager selects objects by raycasting the
            // PlaceableShipObjects layer; a disabled collider is never hit. The reference
            // stays assigned on the PlaceableShipObject below so vanilla's placement code
            // never dereferences a null collider.
            collider.enabled = false;

            AudioSource audio = handle.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.spatialBlend = 1f;
            audio.rolloffMode = AudioRolloffMode.Linear;
            audio.minDistance = 1f;
            audio.maxDistance = 16f;

            PlaceableShipObject placeable = handle.AddComponent<PlaceableShipObject>();
            placeable.parentObject = parent;
            placeable.mainMesh = placementMesh;
            placeable.mainTransform = placementMesh.transform;
            placeable.placeObjectCollider = collider;
            placeable.yOffset = ResolveDefaultHeight();
            placeable.overrideWallOffset = true;
            placeable.wallOffset = 0.18f;
            placeable.AllowPlacementOnWalls = true;
            placeable.AllowPlacementOnCounters = false;
            placeable.doCollisionPointCheck = false;

            _unlockable = new UnlockableItem
            {
                unlockableName = UnlockableName,
                prefabObject = root,
                unlockableType = 1,
                // IsPlaceable stays true: vanilla's SpawnUnlockable reads the spawned
                // PlaceableShipObject through this flag, and the prefab still carries one.
                // The marker is un-storable - an invisible object in the storage
                // closet is a trap, and storing it would silently drop the upgrade root.
                IsPlaceable = true,
                canBeStored = false,
                maxNumber = 1,
                spawnPrefab = true,
                alwaysInStock = false,
                alreadyUnlocked = false,
                hasBeenUnlockedByPlayer = false,
            };
            _prefab = root;
        }

        private static bool StampUnlockableId(GameObject root, int id)
        {
            if (root == null || id < 0)
                return false;

            bool changed = false;
            AutoParentToShip parent = root.GetComponent<AutoParentToShip>();
            if (parent != null && CCTVTerminalUnlockableIdRule.NeedsStamp(parent.unlockableID, id))
            {
                parent.unlockableID = id;
                changed = true;
            }

            PlaceableShipObject[] placeables = root.GetComponentsInChildren<PlaceableShipObject>(includeInactive: true);
            for (int i = 0; i < placeables.Length; i++)
            {
                if (placeables[i] != null && CCTVTerminalUnlockableIdRule.NeedsStamp(placeables[i].unlockableID, id))
                {
                    placeables[i].unlockableID = id;
                    changed = true;
                }
            }

            return changed;
        }

        /// <summary>
        /// The invisible stand-in the upgrade root carries in place of a console mesh.
        /// Vanilla's <c>PlaceableShipObject</c> requires a non-null
        /// <c>mainMesh</c>/<c>mainTransform</c>; this satisfies that contract while
        /// rendering nothing.
        /// </summary>
        private static MeshFilter CreatePlacementMeshProxy(Transform parent)
        {
            GameObject meshProxy = GameObject.CreatePrimitive(PrimitiveType.Cube);
            meshProxy.name = "CCTVTerminal_PlacementMeshProxy";
            meshProxy.transform.SetParent(parent, worldPositionStays: false);
            meshProxy.transform.localPosition = Vector3.zero;
            meshProxy.transform.localRotation = Quaternion.identity;
            meshProxy.transform.localScale = PlacementColliderSize;
            UnityEngine.Object.Destroy(meshProxy.GetComponent<Collider>());
            MeshRenderer proxyRenderer = meshProxy.GetComponent<MeshRenderer>();
            if (proxyRenderer != null)
                proxyRenderer.enabled = false;
            return meshProxy.GetComponent<MeshFilter>();
        }

        private static Bounds CalculateLocalBounds(Transform root, Transform source)
        {
            if (root == null || source == null)
                return new Bounds(Vector3.zero, PlacementColliderSize);

            Bounds bounds = new Bounds(Vector3.zero, Vector3.zero);
            bool initialized = false;
            MeshFilter[] meshes = source.GetComponentsInChildren<MeshFilter>(includeInactive: true);
            for (int i = 0; i < meshes.Length; i++)
            {
                MeshFilter meshFilter = meshes[i];
                Mesh mesh = meshFilter != null ? meshFilter.sharedMesh : null;
                if (mesh == null)
                    continue;

                Bounds meshBounds = mesh.bounds;
                EncapsulateLocalPoint(root, meshFilter.transform.TransformPoint(meshBounds.center + new Vector3(meshBounds.extents.x, meshBounds.extents.y, meshBounds.extents.z)), ref bounds, ref initialized);
                EncapsulateLocalPoint(root, meshFilter.transform.TransformPoint(meshBounds.center + new Vector3(meshBounds.extents.x, meshBounds.extents.y, -meshBounds.extents.z)), ref bounds, ref initialized);
                EncapsulateLocalPoint(root, meshFilter.transform.TransformPoint(meshBounds.center + new Vector3(meshBounds.extents.x, -meshBounds.extents.y, meshBounds.extents.z)), ref bounds, ref initialized);
                EncapsulateLocalPoint(root, meshFilter.transform.TransformPoint(meshBounds.center + new Vector3(meshBounds.extents.x, -meshBounds.extents.y, -meshBounds.extents.z)), ref bounds, ref initialized);
                EncapsulateLocalPoint(root, meshFilter.transform.TransformPoint(meshBounds.center + new Vector3(-meshBounds.extents.x, meshBounds.extents.y, meshBounds.extents.z)), ref bounds, ref initialized);
                EncapsulateLocalPoint(root, meshFilter.transform.TransformPoint(meshBounds.center + new Vector3(-meshBounds.extents.x, meshBounds.extents.y, -meshBounds.extents.z)), ref bounds, ref initialized);
                EncapsulateLocalPoint(root, meshFilter.transform.TransformPoint(meshBounds.center + new Vector3(-meshBounds.extents.x, -meshBounds.extents.y, meshBounds.extents.z)), ref bounds, ref initialized);
                EncapsulateLocalPoint(root, meshFilter.transform.TransformPoint(meshBounds.center - meshBounds.extents), ref bounds, ref initialized);
            }

            return initialized ? bounds : new Bounds(Vector3.zero, PlacementColliderSize);
        }

        private static void EncapsulateLocalPoint(Transform root, Vector3 worldPoint, ref Bounds bounds, ref bool initialized)
        {
            Vector3 local = root.InverseTransformPoint(worldPoint);
            if (!initialized)
            {
                bounds = new Bounds(local, Vector3.zero);
                initialized = true;
                return;
            }

            bounds.Encapsulate(local);
        }

        private static Vector3 EnsureMinimumColliderSize(Vector3 size)
        {
            return new Vector3(
                Mathf.Max(PlacementColliderSize.x, Mathf.Abs(size.x)),
                Mathf.Max(PlacementColliderSize.y, Mathf.Abs(size.y)),
                Mathf.Max(PlacementColliderSize.z, Mathf.Abs(size.z)));
        }

        private static void ApplyDefaultFurniturePose(GameObject root)
        {
            if (root == null)
                return;

            AutoParentToShip parent = root.GetComponent<AutoParentToShip>();
            if (parent != null)
            {
                parent.overrideOffset = true;
                parent.positionOffset = ResolveDefaultLocalPosition();
                parent.rotationOffset = ResolveDefaultEuler();
                parent.startingPosition = parent.positionOffset;
                parent.startingRotation = parent.rotationOffset;
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] CCTV terminal upgrade-marker default pose (no visible furniture): " +
                    $"hangarLocal={ResolveConfiguredHangarLocalPosition()} shipLocal={parent.positionOffset} " +
                    $"world={ResolveConfiguredWorldPosition()} rotOffset={parent.rotationOffset}.");
            }

            PlaceableShipObject[] placeables = root.GetComponentsInChildren<PlaceableShipObject>(includeInactive: true);
            for (int i = 0; i < placeables.Length; i++)
            {
                if (placeables[i] != null)
                    placeables[i].yOffset = ResolveDefaultHeight();
            }
        }

        private static bool ShouldUseDefaultPose(UnlockableItem item)
        {
            return item != null &&
                   !item.hasBeenMoved &&
                   item.placedPosition == Vector3.zero &&
                   item.placedRotation == Vector3.zero;
        }

        private static void PrepareSpawnedFurnitureRoot(GameObject root, int id, UnlockableItem item = null, bool forceDefaultPose = false)
        {
            if (root == null)
                return;

            StampUnlockableId(root, id);

            try
            {
                if (!root.activeSelf)
                    root.SetActive(true);

                AutoParentToShip parent = root.GetComponent<AutoParentToShip>();
                if (parent != null)
                {
                    if (forceDefaultPose)
                        ApplyDefaultFurniturePose(root);

                    parent.disableObject = false;
                    parent.overrideOffset = true;
                    if (parent.positionOffset == Vector3.zero)
                        parent.positionOffset = ResolveDefaultLocalPosition();
                    if (parent.rotationOffset == Vector3.zero)
                        parent.rotationOffset = ResolveDefaultEuler();
                    parent.MoveToOffset();
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Failed preparing spawned CCTV terminal furniture root: {ex.Message}");
            }
        }

        private static bool IsPrefabTemplateRoot(GameObject root)
        {
            if (root == null)
                return false;

            if (_prefabContainer != null &&
                (ReferenceEquals(root, _prefabContainer) || root.transform.IsChildOf(_prefabContainer.transform)))
            {
                return true;
            }

            if (_prefab == null)
                return false;

            if (ReferenceEquals(root, _prefab))
                return true;

            Transform current = root.transform;
            while (current != null)
            {
                if (ReferenceEquals(current.gameObject, _prefab))
                    return true;

                current = current.parent;
            }

            return false;
        }

        private static bool EnsureFurnitureSpawned(int id, UnlockableItem item)
        {
            if (id < 0 || item == null)
                return false;

            item.unlockableType = 1;
            item.IsPlaceable = true;
            item.spawnPrefab = true;
            item.prefabObject = _prefab;

            if (TryGetSpawnedFurnitureRoot(out GameObject existing))
            {
                PrepareSpawnedFurnitureRoot(existing, id, item);
                return true;
            }

            if (item.inStorage)
            {
                SurveillanceBootstrap.Log?.LogInfo("[LethalCCTV] CCTV terminal furniture is unlocked but currently stored; not forcing a spawn.");
                return false;
            }

            StartOfRound start = StartOfRound.Instance;
            if (start == null)
                return false;
            if (!start.IsServer)
                return false;

            try
            {
                StampUnlockableId(_prefab, id);
                if (ShouldUseDefaultPose(item))
                    ApplyDefaultFurniturePose(_prefab);

                if (start.SpawnedShipUnlockables != null &&
                    start.SpawnedShipUnlockables.TryGetValue(id, out GameObject stale) &&
                    stale == null)
                {
                    start.SpawnedShipUnlockables.Remove(id);
                }

                item.hasBeenUnlockedByPlayer = true;
                _spawnUnlockableMethod ??= typeof(StartOfRound).GetMethod(
                    "SpawnUnlockable",
                    BindingFlags.Instance | BindingFlags.NonPublic);
                if (_spawnUnlockableMethod == null)
                {
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Could not resolve StartOfRound.SpawnUnlockable for CCTV terminal furniture.");
                    return false;
                }

                bool restorePrefabInactive = _prefab != null && !_prefab.activeSelf;
                if (restorePrefabInactive)
                    _prefab.SetActive(true);

                try
                {
                    _spawnUnlockableMethod.Invoke(start, new object[] { id, true });
                }
                finally
                {
                    if (restorePrefabInactive && _prefab != null)
                        _prefab.SetActive(false);
                }

                if (TryGetSpawnedFurnitureRoot(out GameObject spawned))
                {
                    PrepareSpawnedFurnitureRoot(spawned, id, item);
                    SurveillanceBootstrap.Log?.LogInfo("[LethalCCTV] Ensured the owned CCTV terminal upgrade marker is spawned (no visible furniture).");
                    return true;
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Failed to ensure CCTV terminal furniture spawn: {ex.Message}");
            }

            return false;
        }

        // The Ship Monitor position/rotation calibration is a WORLD-space pose, not a
        // hangar-local one: QuadMonitor.Spawn consumes the raw value as worldPos and
        // converts it into the ship frame with InverseTransformPoint
        // (QuadMonitor.Lifecycle.cs). The marker resolves to the same point, so the
        // console body carries the monitor.
        private static Vector3 ResolveConfiguredWorldPosition()
        {
            Quaternion rotation = ResolveConfiguredWorldRotation();
            Vector3 position = SurveillanceBootstrap.Config != null
                ? SurveillanceBootstrap.Config.MonitorPosition
                : new Vector3(11f, 3f, -13f);
            // The same 0.14 m step behind the screen plane QuadMonitor applies, so the
            // console sits directly under/behind the monitor rather than through it.
            return position + rotation * new Vector3(0f, 0f, -0.14f);
        }

        private static Quaternion ResolveConfiguredWorldRotation()
        {
            return SurveillanceBootstrap.Config != null
                ? SurveillanceBootstrap.Config.MonitorRotation
                : Quaternion.Euler(0f, 90f, 0f);
        }

        /// <summary>Diagnostics only: the configured world pose expressed in the hangar frame.</summary>
        private static Vector3 ResolveConfiguredHangarLocalPosition()
        {
            Vector3 worldPosition = ResolveConfiguredWorldPosition();
            Transform hangar = ResolveHangarShipTransform();
            return hangar != null ? hangar.InverseTransformPoint(worldPosition) : worldPosition;
        }

        private static Transform ResolveHangarShipTransform()
        {
            GameObject hangar = GameObject.Find("Environment/HangarShip");
            return hangar != null ? hangar.transform : null;
        }

        private static Vector3 ResolveDefaultLocalPosition()
        {
            Vector3 worldPosition = ResolveConfiguredWorldPosition();
            Transform ship = StartOfRound.Instance != null ? StartOfRound.Instance.elevatorTransform : null;
            return ship != null ? ship.InverseTransformPoint(worldPosition) : worldPosition;
        }

        private static Vector3 ResolveDefaultEuler()
        {
            Quaternion worldRotation = ResolveConfiguredWorldRotation();
            Transform ship = StartOfRound.Instance != null ? StartOfRound.Instance.elevatorTransform : null;
            Quaternion localRotation = ship != null ? Quaternion.Inverse(ship.rotation) * worldRotation : worldRotation;
            return localRotation.eulerAngles;
        }

        // Vanilla's ShipBuildModeManager reads PlaceableShipObject.yOffset as the height
        // of the object's pivot above the surface it is being placed on; the
        // pivot-to-base distance of the placement proxy is the answer.
        private static float ResolveDefaultHeight()
        {
            return _defaultPlaceableYOffset;
        }

        private static bool TryFindUnlockable(out int id, out UnlockableItem item)
        {
            return TryFindUnlockable(StartOfRound.Instance, out id, out item);
        }

        private static bool TryFindUnlockable(StartOfRound start, out int id, out UnlockableItem item)
        {
            id = -1;
            item = null;

            var unlockables = start?.unlockablesList?.unlockables;
            if (unlockables == null)
                return false;

            for (int i = 0; i < unlockables.Count; i++)
            {
                UnlockableItem candidate = unlockables[i];
                if (candidate == null)
                    continue;

                if (ReferenceEquals(candidate, _unlockable) ||
                    string.Equals(candidate.unlockableName, UnlockableName, StringComparison.OrdinalIgnoreCase))
                {
                    id = i;
                    item = candidate;
                    return true;
                }
            }

            return false;
        }

        private static void AssignStableNetworkHash(NetworkObject networkObject)
        {
            if (networkObject == null)
                return;

            try
            {
                uint hash;
                using (MD5 md5 = MD5.Create())
                {
                    byte[] bytes = md5.ComputeHash(Encoding.UTF8.GetBytes(SurveillancePluginInfo.PLUGIN_GUID + "." + PrefabName));
                    hash = BitConverter.ToUInt32(bytes, 0);
                }

                Type type = typeof(NetworkObject);
                PropertyInfo property = type.GetProperty("GlobalObjectIdHash", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
                if (property != null && property.CanWrite)
                {
                    property.SetValue(networkObject, hash);
                    return;
                }

                FieldInfo field = type.GetField("GlobalObjectIdHash", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)
                                  ?? type.GetField("<GlobalObjectIdHash>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic);
                field?.SetValue(networkObject, hash);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Failed to assign CCTV terminal NetworkObject hash: {ex.Message}");
            }
        }

        private static void SetTagSafe(GameObject obj, string tag)
        {
            if (obj == null)
                return;

            try
            {
                obj.tag = tag;
            }
            catch
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Tag '{tag}' was unavailable for CCTV terminal furniture.");
            }
        }

    }

    [HarmonyPatch]
    internal static class CctvTerminalOwnershipLifecyclePatch
    {
        [HarmonyPatch(typeof(StartOfRound), "Awake")]
        [HarmonyPostfix]
        private static void OnSessionAwake(StartOfRound __instance)
        {
            CCTVTerminalUnlockable.BeginOwnershipSession(__instance);
        }

        // DawnLib's Terminal.Awake hook inserts the CCTV Terminal entry into unlockablesList but stamps
        // its purchase-counter ID (e.g. 40, colliding with Fuel Chute) onto the prefab template when
        // hidden unlockables precede it. Re-stamp the prefab with its true list index immediately after
        // Terminal.Awake so Netcode instantiates joining clients' clones with the true ID.
        [HarmonyPatch(typeof(Terminal), "Awake")]
        [HarmonyPostfix]
        private static void AfterTerminalAwake()
        {
            CCTVTerminalUnlockable.SyncResolvedUnlockableId();
        }

        // Client-safe pre-Start sync so both host and clients hold the real list index on the prefab
        // and any already-spawned clone before LoadUnlockables or SyncShipUnlockablesClientRpc runs.
        [HarmonyPatch(typeof(StartOfRound), "Start")]
        [HarmonyPrefix]
        private static void BeforeStartOfRoundStart(StartOfRound __instance)
        {
            CCTVTerminalUnlockable.SyncResolvedUnlockableId(__instance);
        }

        // High priority so runtime ownership is ALWAYS reset before DawnLib's Normal-priority
        // SaveDataPatch prefix replaces StartOfRound.LoadUnlockables and returns false.
        [HarmonyPatch(typeof(StartOfRound), "LoadUnlockables")]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.High)]
        private static void BeforeLoadUnlockables()
        {
            CCTVTerminalUnlockable.BeforeLoadUnlockables();
        }

        // Runs whether vanilla or DawnLib executed the unlockables load; marks ownership ready
        // and applies free entitlement without duplicating furniture already spawned or stored.
        [HarmonyPatch(typeof(StartOfRound), "LoadUnlockables")]
        [HarmonyPostfix]
        private static void AfterLoadUnlockables()
        {
            CCTVTerminalUnlockable.AfterLoadUnlockables();
        }

        // DawnLib numbers its shop nodes in Terminal.Awake, which every Start follows; nobody can
        // browse or buy before the terminal starts. First, so other Start postfixes see the fix.
        [HarmonyPatch(typeof(Terminal), "Start")]
        [HarmonyPostfix]
        [HarmonyPriority(Priority.First)]
        private static void AfterTerminalStart()
        {
            CCTVTerminalUnlockable.SyncStorePurchaseIds();
        }

        // Guarantee any client NGO clone carries the true unlockablesList index before vanilla's
        // SyncShipUnlockablesClientRpc matches PlaceableShipObject.unlockableID against list indices.
        [HarmonyPatch(typeof(StartOfRound), "SyncShipUnlockablesClientRpc")]
        [HarmonyPrefix]
        private static void BeforeSyncUnlockables(StartOfRound __instance)
        {
            CCTVTerminalUnlockable.SyncResolvedUnlockableId(__instance);
        }

        [HarmonyPatch(typeof(StartOfRound), "SyncShipUnlockablesClientRpc")]
        [HarmonyPostfix]
        private static void AfterSyncUnlockables()
        {
            CCTVTerminalUnlockable.AfterSyncUnlockables();
        }

        [HarmonyPatch(typeof(StartOfRound), "BuyShipUnlockableClientRpc")]
        [HarmonyPostfix]
        private static void AfterPurchaseMessage(int unlockableID)
        {
            CCTVTerminalUnlockable.AfterPurchaseAnnounced(unlockableID);
        }

        [HarmonyPatch(typeof(StartOfRound), "ResetShipFurniture")]
        [HarmonyPostfix]
        private static void AfterResetFurniture()
        {
            CCTVTerminalUnlockable.AfterResetFurniture();
        }

        [HarmonyPatch(typeof(GameNetworkManager), "Disconnect")]
        [HarmonyPostfix]
        private static void AfterDisconnect()
        {
            // Disconnect calls SaveGame synchronously; clear runtime state only AFTER
            // that call so leaving the lobby cannot erase the saved ownership flag.
            CCTVTerminalUnlockable.BeginOwnershipSession(null);
        }
    }
}
