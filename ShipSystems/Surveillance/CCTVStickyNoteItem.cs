using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Experience.Scan;
using Y4NGZCompany.Facility.Interior;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// #579 — the CCTV controls sticky note, registered as a real grabbable item
    /// so it can be picked up and re-placed anywhere in the ship rather than
    /// welded to the monitor wall.
    ///
    /// Everything except the printed face is borrowed from vanilla's
    /// StickyNoteItem at runtime: its mesh already carries the peel curl and the
    /// taped top corner (14 tris), and its material is already the HDRP/Lit
    /// alpha-clip paper setup. Cloning that material rather than authoring one
    /// sidesteps the whole HDRP-shader-in-an-AssetBundle hazard documented in
    /// docs/assets/README.md, and means the only asset this mod ships for the
    /// note is one embedded PNG — no bundle, no Unity round-trip.
    /// </summary>
    internal static class CCTVStickyNoteItem
    {
        internal const string PrefabName = "Y4NGZ_CCTV_StickyNote";
        private const string TextureResourceName = "Y4NGZ_CCTV_StickyNote.png";
        private const string ItemDisplayName = "CCTV controls";
        private const string VanillaItemName = "Sticky note";

        /// <summary>
        /// The note's DawnLib key. While LethalLib registered it, Dawn imported the note as
        /// lethalcctv:cctv_controls (LethalLib's calling assembly "LethalCCTV" and the item name
        /// "CCTV controls", normalised), and Dawn saves ship items by that key. It must stay
        /// exactly this, whatever the display name becomes, so upgraded saves restore the note.
        /// </summary>
        private const string DawnItemNamespace = "lethalcctv";
        private const string DawnItemKey = "cctv_controls";

        /// <summary>
        /// The vanilla note's GameObject name in the ship scene. Decompiling the
        /// shipped Assembly-CSharp shows there is no StickyNoteItem class and no
        /// StartOfRound field pointing at the note: it is a plain
        /// <see cref="GrabbableObject"/> placed in the ship scene under this name,
        /// carrying an Item asset whose itemName is <see cref="VanillaItemName"/>.
        /// </summary>
        private const string VanillaObjectName = "StickyNoteItem";

        private const string SourceScene = "the in-scene vanilla note (a GrabbableObject whose itemName is 'Sticky note')";
        private const string SourceCatalogue = "StartOfRound.allItemsList";
        private const string SourceShipHierarchy = "a ship-hierarchy object named 'StickyNoteItem'";

        /// <summary>
        /// How often the per-frame ship step polls the NGO spawn list while no
        /// note is tracked. The poll is the only thing that wakes a client's
        /// inactive replica, so it has to keep repeating while nothing is tracked;
        /// it is a walk of the spawned set, not a scene sweep (#1433).
        /// </summary>
        private const float ExistingScanIntervalSeconds = 0.25f;

        /// <summary>
        /// #1433 — how long after a StartOfRound appears a client waits for the
        /// spawn-list poll before paying its one full object sweep. Matches the
        /// host's settle window: by then any replicated note is in the spawn list.
        /// </summary>
        private const float ClientFullScanDelaySeconds = 3f;

        /// <summary>
        /// #1433 — how long the host waits after a failed note spawn before it
        /// tries again. The once-per-round full sweep no longer adopts strays, so
        /// without a backoff a persistent failure would spawn every frame, and a
        /// note that did spawn but never got tracked needs a few quarter-second
        /// polls to be adopted before the next attempt.
        /// </summary>
        private const float SpawnRetryBackoffSeconds = 2f;

        /// <summary>
        /// How often an unresolved binding is allowed to go looking for the vanilla
        /// note. Every LateBind caller funnels through the resolver and one of them
        /// runs every LateUpdate, so without this a profile where no vanilla note
        /// exists would pay a full scene sweep every frame for the whole session.
        /// </summary>
        private const float ResolveRetryIntervalSeconds = 2f;

        /// <summary>
        /// Vanilla's own StickyNoteItem transform scale. The mesh is authored at
        /// roughly 2 units square, so without this the note spawns two metres
        /// wide. Re-read from the vanilla prefab in <see cref="LateBind"/> when
        /// it becomes reachable; this constant only has to carry the prefab from
        /// plugin load until StartOfRound exists.
        /// </summary>
        internal const float VanillaNoteScale = 0.104262345f;

        /// <summary>
        /// Vanilla's flat resting orientation for a sticky note, in ship-local
        /// space. Same value as the Item's own restingRotation.
        /// </summary>
        private static readonly Vector3 VanillaFlatRestingEuler = new Vector3(-90f, 0f, 0f);

        /// <summary>
        /// How far a restored note's rotation may sit from identity before it is
        /// taken as something a player authored rather than something vanilla's
        /// position-only save reconstructed.
        /// </summary>
        private const float RestoredIdentityRotationToleranceDeg = 1f;

        /// <summary>
        /// How close a restored note must be to the note anchor to be treated as
        /// still sitting on it.
        /// </summary>
        private const float RestoredAnchorAdoptionRadius = 0.5f;

        private static readonly Vector3 VanillaColliderSize = new Vector3(2.0155149f, 2.282906f, 0.3427938f);
        private static readonly Vector3 VanillaColliderCentre = new Vector3(-0.007757432f, 0.14145488f, 0.15767327f);

        private static bool _registrationAttempted;
        private static bool _lateBound;
        private static bool _spawnLogged;
        private static float _settleAt = -1f;
        private static float _nextExistingScanAt = -1f;
        private static float _nextResolveAttemptAt = -1f;
        private static bool _spawnPointWarned;

        // The Resources safety sweep covers inactive, unparented, unspawned DontSave
        // clones that neither the ship hierarchy nor NGO callbacks can observe. Those
        // only come out of the saved-item load, so it runs once per StartOfRound and only
        // when _sweepReason says the load may have produced one (#1498). It gets its own
        // frame, separate from discovery/spawn.
        private static bool _fullScanDoneThisRound;
        private static bool _fullScanPending;
        private static string _sweepReason;
        private const string NoteShipReceipt = "ShipStage.NoteSafetyScan.Ship";
        private const string NoteResourcesReceipt = "ShipStage.NoteSafetyScan.Resources";
        private const string SavedShipItemIdsKey = "shipGrabbableItemIDs";
        private static bool _spawnPending;
        private static bool _spawnInProgress;
        private static int _ensureFrame = -1;
        private static float _clientFullScanAt = -1f;
        private static readonly HashSet<CCTVStickyNoteProp> LiveNotes = new HashSet<CCTVStickyNoteProp>();
        private static readonly List<CCTVStickyNoteProp> ShipNotes = new List<CCTVStickyNoteProp>(4);

        /// <summary>
        /// The vanilla note object the borrowed mesh and collider shape are read
        /// from, and the label of whichever source produced it. Cleared with the
        /// binding so a scene swap re-resolves rather than holding a dead object.
        /// </summary>
        private static GameObject _vanillaSource;
        private static string _resolvedFrom = SourceScene;

        /// <summary>
        /// The note this process believes is live. Held so the per-frame spawn
        /// step is a null check rather than a scene scan, and reset whenever the
        /// StartOfRound instance changes so a second save load re-discovers the
        /// note vanilla restored for it.
        /// </summary>
        private static CCTVStickyNoteProp _trackedNote;
        // #1498 B5 — a note adopted while the station is still building keeps its tracking
        // and duplicate guard, but its one-shot rotation/parent repair waits until the build
        // is no longer under way, so the unpublished (null) note anchor never reads as a
        // missing one. Cleared by the repair, ResetSpawnState and UnregisterLiveNote.
        private static CCTVStickyNoteProp _pendingPoseRepairNote;

        /// <summary>
        /// Identity of the StartOfRound the spawn state below belongs to. Loading
        /// a second save in one session builds a new StartOfRound, and every
        /// latched value here has to start over with it.
        /// </summary>
        private static StartOfRound _spawnStateRound;

        private static Texture2D _texture;
        private static Material _material;
        private static Mesh _mesh;
        private static GameObject _prefabContainer;

        internal static GameObject Prefab { get; private set; }
        internal static Item ItemProperties { get; private set; }
        internal static bool Registered { get; private set; }

        /// <summary>
        /// #579 — set when <see cref="Register"/> throws. The shipped controls
        /// reference is the note, so the tooltip overlay is off by default; if the
        /// note never registered there would otherwise be no controls reference at
        /// all, and CCTVFocusControlsOverlay forces the panel back on for this.
        /// </summary>
        internal static bool RegistrationFailed { get; private set; }

        /// <summary>
        /// Bumped every time the borrowed mesh and material are (re-)bound. Live
        /// notes watch this so a note that ran out of retries before the vanilla
        /// note was reachable re-arms the moment a binding actually exists,
        /// instead of staying invisible for the rest of the session.
        /// </summary>
        internal static int VisualBindGeneration { get; private set; }

        /// <summary>
        /// Human-readable list of the resolution sources <see cref="FindVanillaPrefab"/>
        /// tries, for the give-up warning.
        /// </summary>
        internal static string DescribeResolutionSources()
        {
            return SourceScene + ", " + SourceCatalogue + ", and " + SourceShipHierarchy;
        }

        // ------------------------------------------------------------------
        // Registration (plugin load)
        // ------------------------------------------------------------------

        internal static void Register()
        {
            if (_registrationAttempted)
                return;

            _registrationAttempted = true;
            try
            {
                Prefab = BuildPrefab();
                ItemProperties = BuildItemProperties(Prefab);

                CCTVStickyNoteProp prop = Prefab.GetComponent<CCTVStickyNoteProp>();
                prop.itemProperties = ItemProperties;
                ItemProperties.spawnPrefab = Prefab;

                DawnLibCompat.RegisterNetworkPrefab(Prefab);
                DawnLibCompat.RegisterNamespacedItem(DawnItemNamespace, DawnItemKey, ItemProperties);

                Registered = true;
                SurveillanceBootstrap.Log?.LogInfo(
                    "[LethalCCTV] Registered the CCTV controls sticky note as a grabbable item.");
            }
            catch (Exception ex)
            {
                // The note is the only shipped controls reference, so failing here
                // would otherwise leave the player with none: the tooltip overlay
                // defaults to off now. Flagging the failure forces that panel back
                // on regardless of the config value — see CCTVFocusControlsOverlay.
                RegistrationFailed = true;
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] CCTV sticky note registration failed; forcing the operator controls overlay on as the fallback: {ex.Message}");
                if (Prefab != null)
                    UnityEngine.Object.DestroyImmediate(Prefab);
                Prefab = null;
                ItemProperties = null;
            }
        }

        private static GameObject EnsurePrefabContainer()
        {
            if (_prefabContainer != null)
                return _prefabContainer;

            _prefabContainer = new GameObject("LethalCCTV_StickyNotePrefabContainer");
            _prefabContainer.hideFlags = HideFlags.HideAndDontSave;
            _prefabContainer.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(_prefabContainer);
            return _prefabContainer;
        }

        private static GameObject BuildPrefab()
        {
            // Keep activeSelf == true under an inactive HideAndDontSave container (mirroring
            // SecurityDroneAssets.BuildDroneCorePrefab and ExteriorEntranceCameraAnchor): the
            // template stays dormant in the hierarchy while every Instantiate — including
            // client-side Netcode replication — produces an immediately active clone whose
            // NetworkBehaviour runs OnNetworkSpawn and binds its real NetworkObjectId.
            GameObject root = new GameObject(PrefabName);
            root.transform.SetParent(EnsurePrefabContainer().transform, false);
            root.transform.localScale = Vector3.one * VanillaNoteScale;
            SetTagSafe(root, "PhysicsProp");
            root.layer = ResolveLayer("Props", ResolveLayer("InteractableObject", 6));

            NetworkObject networkObject = root.AddComponent<NetworkObject>();
            networkObject.SynchronizeTransform = true;
            networkObject.SceneMigrationSynchronization = true;
            networkObject.SpawnWithObservers = true;
            networkObject.DontDestroyWithOwner = true;
            // Match every vanilla GrabbableObject: vanilla reparents dropped and ship-synced items
            // locally on every peer (SetObjectAsNoLongerHeld, SyncShipUnlockablesClientRpc), which
            // throws NotServerException on clients when AutoObjectParentSync is true.
            networkObject.AutoObjectParentSync = false;
            CctvFixtureAssets.AssignStableNetworkHash(networkObject, "StickyNote", PrefabName);

            // Mesh and material are both left empty here: neither exists until
            // StartOfRound has loaded the vanilla item list. CCTVStickyNoteProp
            // fills them in on Start, which is also the first frame anything can
            // see the renderer.
            root.AddComponent<MeshFilter>();
            MeshRenderer renderer = root.AddComponent<MeshRenderer>();
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.On;
            renderer.receiveShadows = true;

            // Vanilla GrabbableObjects do not fall under Unity physics: their body
            // is kinematic and GrabbableObject's own FallToGround/targetFloorPosition
            // lerp places them. A gravity body here would fight that machinery and
            // drift away from the position the fall state believes it is at.
            Rigidbody body = root.AddComponent<Rigidbody>();
            body.isKinematic = true;
            body.useGravity = false;
            body.mass = 0.35f;
            body.drag = 0.2f;
            body.angularDrag = 5f;
            body.interpolation = RigidbodyInterpolation.Interpolate;
            body.collisionDetectionMode = CollisionDetectionMode.ContinuousSpeculative;

            BoxCollider collider = root.AddComponent<BoxCollider>();
            collider.isTrigger = false;
            collider.size = VanillaColliderSize;
            collider.center = VanillaColliderCentre;

            AudioSource audio = root.AddComponent<AudioSource>();
            audio.playOnAwake = false;
            audio.spatialBlend = 1f;
            audio.dopplerLevel = 0.3f;
            audio.minDistance = 4f;
            audio.maxDistance = 18f;

            CCTVStickyNoteProp prop = root.AddComponent<CCTVStickyNoteProp>();
            prop.grabbable = true;
            prop.grabbableToEnemies = true;
            prop.isInFactory = false;
            prop.scrapValue = 0;
            prop.rotateObject = false;
            prop.propBody = body;
            prop.propColliders = new Collider[] { collider };
            prop.mainObjectRenderer = renderer;

            BuildScanNode(root, collider);
            return root;
        }

        /// <summary>
        /// #1418 — the save load (vanilla's <c>StartOfRound.LoadShipGrabbableItems</c>
        /// and DawnLib's replacement alike) clones <see cref="Item.spawnPrefab"/> and
        /// spawns the clone. A clone of the inactive template resolves its NetworkObject
        /// through GetComponentInParent, which skips inactive objects and lands on the
        /// ship's already-spawned one, so the spawn throws and aborts the whole load.
        /// The template is woken for that one call. Its hide flags are left alone: the
        /// clone copies them and <see cref="NormalizeRestoredNote"/> clears them.
        /// Returns true when the caller must hand the template back to
        /// <see cref="EndVanillaItemLoad"/>.
        /// </summary>
        internal static bool BeginVanillaItemLoad(StartOfRound round)
        {
            // Reset for this round first so the sweep reason the probe records survives
            // the later RegisterLoadedShipNotes/Ensure calls for the same round.
            ResetSpawnState(round);
            ProbeSavedNoteItem(round);

            GameObject template = Prefab;
            if (template == null || template.activeSelf)
                return false;

            template.SetActive(true);
            SurveillanceBootstrap.Log?.LogDebug(
                "[LethalCCTV] Woke the CCTV sticky note template for the saved ship item load.");
            return true;
        }

        internal static void EndVanillaItemLoad(bool woke, bool faulted)
        {
            GameObject template = Prefab;
            if (woke && template != null)
                template.SetActive(false);
            // A load that threw may have cloned the note and never spawned it: an orphan
            // neither the ship hierarchy nor NGO can see.
            if (faulted)
                RequireSweep("LoadFaulted");
        }

        /// <summary>
        /// #1498 — does the save list this note's item id? Vanilla re-creates every saved ship
        /// item from <c>shipGrabbableItemIDs</c> (ids index <c>allItemsList.itemsList</c>), so a
        /// save without our id cannot restore a note and the Resources sweep has nothing to look
        /// for. An unreadable save keeps the sweep (conservative).
        /// </summary>
        private static void ProbeSavedNoteItem(StartOfRound round)
        {
            if (round == null || ItemProperties == null)
                return;
            try
            {
                string save = GameNetworkManager.Instance != null
                    ? GameNetworkManager.Instance.currentSaveFileName
                    : null;
                if (string.IsNullOrEmpty(save) || !ES3.KeyExists(SavedShipItemIdsKey, save))
                    return;

                List<Item> items = round.allItemsList != null ? round.allItemsList.itemsList : null;
                int noteId = items != null ? items.IndexOf(ItemProperties) : -1;
                if (noteId < 0)
                    return;

                int[] ids = ES3.Load<int[]>(SavedShipItemIdsKey, save);
                for (int i = 0; ids != null && i < ids.Length; i++)
                {
                    if (ids[i] != noteId)
                        continue;
                    RequireSweep("SaveListsNoteItem");
                    return;
                }
            }
            catch (Exception ex)
            {
                RequireSweep("SaveUnreadable");
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] Could not read the saved ship item ids for the sticky note probe: {ex.Message}");
            }
        }

        private static void RequireSweep(string reason)
        {
            if (_sweepReason == null)
                _sweepReason = reason;
        }

        private static void BuildScanNode(GameObject root, BoxCollider pickupCollider)
        {
            var scanObject = new GameObject("ScanNode");
            scanObject.transform.SetParent(root.transform, false);
            scanObject.transform.localPosition = pickupCollider.center;

            BoxCollider scanCollider = scanObject.AddComponent<BoxCollider>();
            scanCollider.isTrigger = true;
            scanCollider.size = pickupCollider.size;

            ScanNodeProperties scanNode = scanObject.AddComponent<ScanNodeProperties>();
            scanNode.scrapValue = 0;
            ScanNodePolicy.Apply(scanNode, ScanNodeRole.Pickup, ScanNodePolicy.PointOfInterest, ItemDisplayName, "operator reference");
        }

        /// <summary>
        /// Mirrors vanilla's own Sticky note item entry. The hold pose values are
        /// copied verbatim so the note is carried and set down exactly like the
        /// one already in the ship — those numbers are hand-tuned art direction,
        /// not something worth re-deriving.
        /// </summary>
        private static Item BuildItemProperties(GameObject prefab)
        {
            Item item = ScriptableObject.CreateInstance<Item>();
            item.name = "Y4NGZ CCTV Sticky Note Item";
            item.itemName = ItemDisplayName;
            item.spawnPositionTypes = new System.Collections.Generic.List<ItemGroup>();
            item.twoHanded = false;
            item.twoHandedAnimation = false;
            item.canBeGrabbedBeforeGameStart = true;
            item.disallowUtilitySlot = true;
            item.weight = 1f;
            item.itemSpawnsOnGround = false;
            item.isConductiveMetal = false;
            item.isScrap = false;
            item.creditsWorth = 0;
            item.minValue = 0;
            item.maxValue = 0;
            item.spawnPrefab = prefab;
            item.requiresBattery = false;
            item.grabAnimationTime = 0f;
            item.syncGrabFunction = false;
            item.syncUseFunction = false;
            item.syncDiscardFunction = false;
            item.toolTips = new[] { "Inspect: [Z]" };
            item.verticalOffset = 0.05f;
            item.floorYOffset = 0;
            item.allowDroppingAheadOfPlayer = true;
            item.restingRotation = new Vector3(-90f, 0f, 0f);
            item.rotationOffset = new Vector3(96.65f, 15.8f, -90f);
            item.positionOffset = new Vector3(0.03f, 0.1f, -0.1f);
            item.meshOffset = false;
            item.canBeInspected = true;
            return item;
        }

        // ------------------------------------------------------------------
        // Vanilla asset resolution (needs StartOfRound)
        // ------------------------------------------------------------------

        /// <summary>
        /// Resolves the mesh and material for a live note. Returns false until
        /// the vanilla item list exists, which is why the caller re-asks rather
        /// than caching a failure.
        ///
        /// The bound-latch is dropped if either borrowed reference has since been
        /// destroyed — a scene unload can take the vanilla mesh with it — so a
        /// dead binding re-binds on the next ask instead of failing closed for the
        /// rest of the process.
        /// </summary>
        internal static bool TryResolveVisual(out Mesh mesh, out Material material)
        {
            if (_lateBound && (_mesh == null || _material == null))
            {
                _lateBound = false;
                _vanillaSource = null;
                // A dead binding is news, not a retry: let the next ask look
                // immediately rather than waiting out the throttle.
                _nextResolveAttemptAt = -1f;
            }
            if (!_lateBound)
                LateBind();

            mesh = _mesh;
            material = _material;
            return mesh != null && material != null;
        }

        internal static bool TryResolveColliderShape(out Vector3 size, out Vector3 centre, out float scale)
        {
            size = VanillaColliderSize;
            centre = VanillaColliderCentre;
            scale = VanillaNoteScale;

            GameObject vanilla = FindVanillaPrefab(out _, out _);
            if (vanilla == null)
                return false;

            // Only a candidate carrying its own root BoxCollider is describing a
            // whole note. One matched through a child mesh would hand back a root
            // scale of 1, and that is exactly how you get a two-metre sticky note:
            // the mesh is authored around two units square and nothing but the
            // vanilla scale shrinks it. In that case the hand-measured constants
            // above are the better answer.
            BoxCollider box = vanilla.GetComponent<BoxCollider>();
            if (box == null)
                return true;

            size = box.size;
            centre = box.center;
            float vanillaScale = vanilla.transform.localScale.x;
            if (vanillaScale > 0.0001f)
                scale = vanillaScale;
            return true;
        }

        /// <summary>
        /// Resolves the vanilla note to borrow from, most specific source first,
        /// handing back the MeshFilter and MeshRenderer it matched on so the caller
        /// does not have to look them up again.
        ///
        /// The note is <em>not</em> an ordinary catalogue item: there is no
        /// StickyNoteItem class and no StartOfRound field referencing one, and
        /// because the note is scene-placed it does not have to appear in
        /// allItemsList at all. That is exactly why the old itemsList-only lookup
        /// here never resolved and the note spawned with no mesh.
        ///
        /// Order is by specificity, not by convenience: the named object under the
        /// ship is unambiguous, the catalogue entry is next in case a game update
        /// ever promotes the note to a real item, and the loose itemName sweep of
        /// every GrabbableObject in the scene goes last because it is the one that
        /// could match something a mod introduced.
        ///
        /// While nothing is resolved, attempts are rate limited: every caller of
        /// <see cref="LateBind"/> funnels through here, and one of them runs every
        /// LateUpdate, so an unthrottled miss would mean a full scene sweep per
        /// frame forever on a profile where no vanilla note exists.
        /// </summary>
        private static GameObject FindVanillaPrefab(out MeshFilter filter, out MeshRenderer renderer)
        {
            if (_vanillaSource != null && TryGetBorrowableVisual(_vanillaSource, out filter, out renderer))
                return _vanillaSource;
            _vanillaSource = null;

            filter = null;
            renderer = null;
            if (_spawnInProgress || Time.realtimeSinceStartup < _nextResolveAttemptAt)
                return null;
            _nextResolveAttemptAt = Time.realtimeSinceStartup + ResolveRetryIntervalSeconds;

            GameObject candidate = FindShipNoteByObjectName();
            string source = SourceShipHierarchy;

            if (!TryGetBorrowableVisual(candidate, out filter, out renderer))
            {
                candidate = FindCatalogueNotePrefab();
                source = SourceCatalogue;
            }

            if (!TryGetBorrowableVisual(candidate, out filter, out renderer))
            {
                candidate = FindSceneNoteByItemName();
                source = SourceScene;
            }

            if (!TryGetBorrowableVisual(candidate, out filter, out renderer))
                return null;

            _vanillaSource = candidate;
            _resolvedFrom = source;
            return candidate;
        }

        /// <summary>
        /// A candidate is only usable if it can actually supply both halves of the
        /// look. Checking here rather than in each finder means a hollowed-out
        /// match never blocks the next source from being tried.
        /// </summary>
        private static bool TryGetBorrowableVisual(GameObject candidate, out MeshFilter filter, out MeshRenderer renderer)
        {
            filter = null;
            renderer = null;
            if (candidate == null)
                return false;

            filter = candidate.GetComponentInChildren<MeshFilter>(true);
            if (filter == null || filter.sharedMesh == null)
                return false;

            renderer = candidate.GetComponentInChildren<MeshRenderer>(true);
            return renderer != null && renderer.sharedMaterial != null;
        }

        /// <summary>
        /// The most specific source: the object vanilla names StickyNoteItem in the
        /// ship scene. The hierarchy walk covers a note someone has carried out of
        /// the elevator's immediate children; the path lookup afterwards is a last
        /// resort and, being GameObject.Find, only ever sees active objects — a
        /// pocketed note is disabled and invisible to it.
        /// </summary>
        private static GameObject FindShipNoteByObjectName()
        {
            Transform ship = StartOfRound.Instance != null ? StartOfRound.Instance.elevatorTransform : null;
            if (ship != null)
            {
                Transform[] children = ship.GetComponentsInChildren<Transform>(true);
                for (int i = 0; i < children.Length; i++)
                {
                    Transform child = children[i];
                    if (child == null || !IsVanillaNoteName(child.gameObject.name))
                        continue;
                    return child.gameObject;
                }
            }

            return GameObject.Find("Environment/HangarShip/" + VanillaObjectName);
        }

        /// <summary>
        /// Matches the vanilla note's object name, allowing only the suffixes Unity
        /// itself appends — "(Clone)" and " (1)". A loose substring test would also
        /// accept anything a mod named, say, "FakeStickyNoteItemHolder".
        /// </summary>
        private static bool IsVanillaNoteName(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;
            if (name.Equals(VanillaObjectName, StringComparison.OrdinalIgnoreCase))
                return true;
            return name.StartsWith(VanillaObjectName + " ", StringComparison.OrdinalIgnoreCase)
                || name.StartsWith(VanillaObjectName + "(", StringComparison.OrdinalIgnoreCase);
        }

        private static GameObject FindCatalogueNotePrefab()
        {
            var list = StartOfRound.Instance?.allItemsList?.itemsList;
            if (list == null)
                return null;

            for (int i = 0; i < list.Count; i++)
            {
                Item item = list[i];
                if (item == null || item.spawnPrefab == null)
                    continue;
                if (!string.Equals(item.itemName, VanillaItemName, StringComparison.OrdinalIgnoreCase))
                    continue;
                return item.spawnPrefab;
            }

            return null;
        }

        /// <summary>
        /// Last resort: any GrabbableObject in the scene whose itemName is the
        /// vanilla note's. Inactive objects are included because a pocketed note is
        /// disabled while it sits in an inventory slot — but a note that is being
        /// held or pocketed is only accepted if nothing settled matches, since a
        /// held item is mid-animation and its transform says nothing useful about
        /// the note's resting shape.
        /// </summary>
        private static GameObject FindSceneNoteByItemName()
        {
            GrabbableObject[] grabbables = UnityEngine.Object.FindObjectsByType<GrabbableObject>(
                FindObjectsInactive.Include,
                FindObjectsSortMode.None);
            if (grabbables == null)
                return null;

            GameObject heldFallback = null;
            for (int i = 0; i < grabbables.Length; i++)
            {
                GrabbableObject candidate = grabbables[i];
                // Our own note answers to a different itemName, but excluding the
                // type outright keeps this honest if that name ever changes.
                if (candidate == null || candidate is CCTVStickyNoteProp)
                    continue;

                Item properties = candidate.itemProperties;
                if (properties == null)
                    continue;
                if (!string.Equals(properties.itemName, VanillaItemName, StringComparison.OrdinalIgnoreCase))
                    continue;

                if (candidate.isHeld || candidate.isPocketed)
                {
                    if (heldFallback == null)
                        heldFallback = candidate.gameObject;
                    continue;
                }

                return candidate.gameObject;
            }

            return heldFallback;
        }

        /// <summary>
        /// One-shot fill of everything that could not exist at plugin load: the
        /// borrowed mesh and material, and the grab/drop audio and inventory icon
        /// that make the note behave like the vanilla one in the HUD.
        /// </summary>
        private static void LateBind()
        {
            if (_lateBound || _spawnInProgress)
                return;

            // #1498 — VisualBind measured 19.9 ms in Test 3; the children say which part.
            long childStartedAt = CctvChildTiming.Start();
            GameObject vanilla = FindVanillaPrefab(out MeshFilter filter, out MeshRenderer renderer);
            childStartedAt = CctvChildTiming.Record("CCTVStickyNoteItem.VisualBind.FindVanillaPrefab", childStartedAt);
            if (vanilla == null)
                return;

            Material rebuilt = BuildMaterial(renderer.sharedMaterial);
            childStartedAt = CctvChildTiming.Record("CCTVStickyNoteItem.VisualBind.BuildMaterial", childStartedAt);
            if (rebuilt == null)
                return;

            // The previous clone is DontDestroyOnLoad, so nothing in the process
            // would ever free it: a re-bind after a scene swap would leak one
            // material per swap.
            if (_material != null && !ReferenceEquals(_material, rebuilt))
                UnityEngine.Object.Destroy(_material);

            _mesh = filter.sharedMesh;
            _material = rebuilt;

            CopyVanillaItemPresentation(vanilla);
            CctvChildTiming.Record("CCTVStickyNoteItem.VisualBind.CopyPresentation", childStartedAt);
            _lateBound = true;
            // Live notes watch this to re-arm their retry budget, so it has to be
            // bumped after the binding is complete, not before.
            VisualBindGeneration++;
            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] CCTV sticky note bound to the vanilla note mesh '{_mesh.name}' and a clone of '{renderer.sharedMaterial.name}', resolved from {_resolvedFrom}.");
        }

        private static void CopyVanillaItemPresentation(GameObject vanillaPrefab)
        {
            if (ItemProperties == null)
                return;

            GrabbableObject grabbable = vanillaPrefab.GetComponent<GrabbableObject>();
            Item source = grabbable != null ? grabbable.itemProperties : null;
            if (source == null)
                return;

            if (ItemProperties.itemIcon == null)
                ItemProperties.itemIcon = source.itemIcon;
            ItemProperties.grabSFX = ItemProperties.grabSFX != null ? ItemProperties.grabSFX : source.grabSFX;
            ItemProperties.dropSFX = ItemProperties.dropSFX != null ? ItemProperties.dropSFX : source.dropSFX;
            ItemProperties.pocketSFX = ItemProperties.pocketSFX != null ? ItemProperties.pocketSFX : source.pocketSFX;
            ItemProperties.throwSFX = ItemProperties.throwSFX != null ? ItemProperties.throwSFX : source.throwSFX;
        }

        private static Material BuildMaterial(Material vanillaMaterial)
        {
            Texture2D texture = LoadEmbeddedTexture();
            if (texture == null)
                return null;

            var material = new Material(vanillaMaterial) { name = "Y4NGZ_CCTV_StickyNoteMaterial" };
            // HDRP/Lit reads _BaseColorMap; _MainTex is kept in step so a
            // non-HDRP fallback shader (or an inspector) shows the same face.
            AssignTexture(material, "_BaseColorMap", texture);
            AssignTexture(material, "_MainTex", texture);
            // Same reason the texture is kept: a scene unload would otherwise
            // destroy this clone and leave every live note with a null material.
            UnityEngine.Object.DontDestroyOnLoad(material);
            return material;
        }

        private static void AssignTexture(Material material, string property, Texture2D texture)
        {
            if (material != null && material.HasProperty(property))
                material.SetTexture(property, texture);
        }

        private static Texture2D LoadEmbeddedTexture()
        {
            if (_texture != null)
                return _texture;

            try
            {
                Assembly assembly = typeof(CCTVStickyNoteItem).Assembly;
                string resourceName = assembly.GetManifestResourceNames()
                    .FirstOrDefault(name => name.EndsWith("." + TextureResourceName, StringComparison.OrdinalIgnoreCase));
                if (string.IsNullOrWhiteSpace(resourceName))
                {
                    SurveillanceBootstrap.Log?.LogWarning(
                        $"[LethalCCTV] Embedded sticky note texture '{TextureResourceName}' was not found in the assembly.");
                    return null;
                }

                byte[] bytes;
                using (Stream stream = assembly.GetManifestResourceStream(resourceName))
                {
                    if (stream == null)
                        return null;
                    using (var buffer = new MemoryStream())
                    {
                        stream.CopyTo(buffer);
                        bytes = buffer.ToArray();
                    }
                }

                // Vanilla's own note texture is point-filtered with no mip chain;
                // its lettering is fat enough to survive that. Ours carries six
                // rows of much finer marker strokes, so it needs real filtering
                // or it aliases into mush at operating distance.
                var texture = new Texture2D(2, 2, TextureFormat.RGBA32, mipChain: true, linear: false);
                if (!texture.LoadImage(bytes, markNonReadable: true))
                {
                    UnityEngine.Object.Destroy(texture);
                    return null;
                }

                texture.name = "Y4NGZ_CCTV_StickyNoteTex";
                texture.wrapMode = TextureWrapMode.Clamp;
                texture.filterMode = FilterMode.Trilinear;
                texture.anisoLevel = 4;
                UnityEngine.Object.DontDestroyOnLoad(texture);
                _texture = texture;
                return _texture;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Failed to load the embedded sticky note texture: {ex.Message}");
                return null;
            }
        }

        // ------------------------------------------------------------------
        // Ship spawn
        // ------------------------------------------------------------------

        /// <summary>
        /// Puts one note in the ship the first time a save has none. Called from
        /// the station's LateUpdate step, so it also self-heals if the note is
        /// destroyed. Saved notes come back through vanilla's own ship-item
        /// persistence, so this must not fire when one already exists.
        /// </summary>
        internal static void EnsureSpawnedInShip()
        {
            if (!Registered)
                return;

            StartOfRound round = StartOfRound.Instance;
            ResetSpawnState(round);
            if (round == null || _ensureFrame == Time.frameCount)
                return;
            _ensureFrame = Time.frameCount;

            NetworkManager network = NetworkManager.Singleton;
            bool isServer = network != null && network.IsServer && network.IsListening;
            float now = Time.realtimeSinceStartup;
            if (isServer && _settleAt < 0f)
                _settleAt = now + 3f;

            // #1498 — the lookup is ordered cheapest first. The live-note registry and the NGO
            // spawned set are read first; the ship-hierarchy scan (RegisterLoadedShipNotes, receipt
            // ShipStage.NoteSafetyScan.Ship) ran just before this stage was armed. A note found
            // by any of them proves a note exists. The Resources sweep (36-62 ms) is the last
            // resort and runs only when a note may live outside the ship hierarchy
            // (_sweepReason, set by the saved-item load path). A fresh ship, where the save never
            // listed a note, skips it and goes straight to the host spawn. When it does run it is a
            // ship-setup stage of its own, and another stage owning this frame defers it to the next
            // one. No visual lookup, ship scan or Instantiate/Spawn shares the sweep's frame.
            if (_fullScanPending)
            {
                long knownStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                _trackedNote = FindRegisteredNote() ?? FindSpawnedNote();
                RecordNoteStep("CCTVStickyNoteItem.EnsureSpawnedInShip.SafetyScan.KnownNotes", knownStartedAt);
                if (_trackedNote != null)
                {
                    _fullScanPending = false;
                    _fullScanDoneThisRound = true;
                    _spawnPending = false;
                    return;
                }
                if (_sweepReason == null)
                {
                    _fullScanPending = false;
                    _fullScanDoneThisRound = true;
                    _spawnPending = isServer;
                    if (SurveillanceBootstrap.PerformanceTimingEnabled)
                    {
                        SurveillanceBootstrap.LogAt(
                            SurveillanceBootstrap.Log,
                            CctvLogTier.Info,
                            $"[LethalCCTV.Timing] {NoteResourcesReceipt} skipped; no saved note to look for " +
                            $"(host={isServer}) (#1498)");
                    }
                    return;
                }
                if (!ShipStageGate.TryBegin(out long gateStartedAt))
                    return;
                _fullScanPending = false;
                _fullScanDoneThisRound = true;
                long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                long receiptStartedAt = CctvChildTiming.Start();
                int swept = 0;
                try { _trackedNote = FindExistingNote(out swept); }
                finally
                {
                    RecordNoteStep("CCTVStickyNoteItem.EnsureSpawnedInShip.SafetyScan", startedAt);
                    CctvChildTiming.RecordReceipt(
                        NoteResourcesReceipt, receiptStartedAt, swept,
                        $"reason={_sweepReason} found={_trackedNote != null}");
                    ShipStageGate.End(ShipStageGate.NoteSafetyScan, gateStartedAt, didWork: true);
                }
                _spawnPending = _trackedNote == null && isServer;
                return;
            }

            if (_spawnPending && isServer && now >= _settleAt)
            {
                _spawnPending = false;
                // Load/NGO registration cancels pending work if a note arrives
                // between frames. No discovery or visual search runs here.
                if (_trackedNote == null)
                    SpawnNote(round);
                return;
            }
            _spawnPending = false;

            long visualStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!_lateBound && !_spawnInProgress)
            {
                // #1498: the one-shot vanilla-asset lookup is a heavy ship-setup stage of its own
                // (11.7 ms measured). Another stage owning this frame defers it, and the rest of
                // this pass with it, to the next frame. A lookup that finds nothing yet (vanilla
                // prefab not loaded) hands the frame back, so a retrying bind never starves the
                // stages behind it.
                if (!ShipStageGate.TryBegin(out long gateStartedAt))
                    return;
                LateBind();
                ShipStageGate.End(ShipStageGate.NoteVisualBind, gateStartedAt, didWork: _lateBound);
            }
            RecordNoteStep("CCTVStickyNoteItem.EnsureSpawnedInShip.VisualBind", visualStartedAt);

            // Adoption stays before the host gate: inactive client replicas also
            // need their inherited DontSave flags and saved pose repaired.
            if (_trackedNote == null && now >= _nextExistingScanAt)
            {
                _nextExistingScanAt = now + ExistingScanIntervalSeconds;
                long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                _trackedNote = FindRegisteredNote() ?? FindSpawnedNote();
                RecordNoteStep("CCTVStickyNoteItem.EnsureSpawnedInShip.KnownNotes", startedAt);
            }
            if (_pendingPoseRepairNote != null && !CCTVOperatorStation.IsBuilding)
                RunPendingPoseRepair();
            if (_trackedNote != null)
                return;

            if (isServer)
            {
                if (now < _settleAt)
                    return;
            }
            else if (_fullScanDoneThisRound || now < _clientFullScanAt)
            {
                return;
            }

            RegisterLoadedShipNotes(round, recordReceipt: !_fullScanDoneThisRound);
            _trackedNote = FindRegisteredNote();
            if (_trackedNote != null)
                return;

            // Discovery, the optional safety sweep, and host construction each
            // consume a different frame even if Ensure is called twice this frame.
            if (!_fullScanDoneThisRound)
                _fullScanPending = true;
            else
                _spawnPending = isServer;
        }

        private static void ResetSpawnState(StartOfRound round)
        {
            if (ReferenceEquals(_spawnStateRound, round))
                return;
            _spawnStateRound = round;
            _settleAt = -1f;
            _nextExistingScanAt = -1f;
            _nextResolveAttemptAt = -1f;
            _spawnLogged = false;
            _spawnPointWarned = false;
            _fullScanDoneThisRound = false;
            _fullScanPending = false;
            _sweepReason = null;
            _spawnPending = false;
            _ensureFrame = -1;
            _clientFullScanAt = Time.realtimeSinceStartup + ClientFullScanDelaySeconds;
            _trackedNote = null;
            _pendingPoseRepairNote = null;
            _vanillaSource = null;
            LiveNotes.Clear();
            ShipNotes.Clear();
        }

        internal static void RegisterLiveNote(CCTVStickyNoteProp note)
        {
            ResetSpawnState(StartOfRound.Instance);
            if (_spawnStateRound != null)
                AddLiveNote(note);
        }

        private static void AddLiveNote(CCTVStickyNoteProp note)
        {
            if (!IsExistingNoteCandidate(note) || !LiveNotes.Add(note))
                return;
            // A note restored after the decision must win over the pending spawn.
            _spawnPending = false;
            _fullScanPending = false;
            RequireSweep("NoteRegistered");
        }

        internal static void UnregisterLiveNote(CCTVStickyNoteProp note)
        {
            LiveNotes.Remove(note);
            if (ReferenceEquals(_trackedNote, note))
                _trackedNote = null;
            if (ReferenceEquals(_pendingPoseRepairNote, note))
                _pendingPoseRepairNote = null;
        }

        internal static void RegisterLoadedShipNotes(StartOfRound round, bool recordReceipt = false)
        {
            ResetSpawnState(round);
            if (round == null || round.elevatorTransform == null)
                return;
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            long receiptStartedAt = recordReceipt ? CctvChildTiming.Start() : 0L;
            int count = 0;
            try
            {
                round.elevatorTransform.GetComponentsInChildren(true, ShipNotes);
                count = ShipNotes.Count;
                for (int i = 0; i < ShipNotes.Count; i++)
                {
                    CCTVStickyNoteProp note = ShipNotes[i];
                    AddLiveNote(note);
                }
            }
            finally
            {
                ShipNotes.Clear();
                RecordNoteStep("CCTVStickyNoteItem.EnsureSpawnedInShip.ShipDiscovery", startedAt);
                CctvChildTiming.RecordReceipt(NoteShipReceipt, receiptStartedAt, count, "ship hierarchy (elevatorTransform)");
            }
        }

        private static CCTVStickyNoteProp FindRegisteredNote()
        {
            CCTVStickyNoteProp found = null;
            foreach (CCTVStickyNoteProp note in LiveNotes)
            {
                if (!IsExistingNoteCandidate(note))
                    continue;
                found = note;
                break;
            }
            // Activation/parenting may invoke callbacks that mutate LiveNotes.
            if (found != null)
                AdoptExistingNote(found);
            return found;
        }

        private static void RecordNoteStep(string name, long startedAt)
        {
            SurveillanceBootstrap.RecordLateUpdateNestedStep(
                name, System.Diagnostics.Stopwatch.GetTimestamp() - startedAt);
        }

        private static void SpawnNote(StartOfRound round)
        {
            Transform anchor = CCTVOperatorStation.EnsureNoteAnchor();
            Transform elevator = round.elevatorTransform;
            if (anchor == null || elevator == null)
            {
                // Once per save load, and deliberately not fatal: the anchor lives
                // under the station root, which only exists once the CCTV system is
                // purchased and the station has resolved its pose. This step runs
                // every frame, so the note spawns the moment that happens.
                if (!_spawnPointWarned)
                {
                    _spawnPointWarned = true;
                    SurveillanceBootstrap.Log?.LogWarning(
                        "[LethalCCTV] CCTV sticky note anchor unavailable (operator station root not spawned yet); "
                        + "the note will spawn as soon as the station resolves.");
                }
                return;
            }

            GameObject note = null;
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _spawnInProgress = true;
            try
            {
                // Parented at instantiate time, mirroring StartOfRound.LoadShipGrabbableItems:
                // a ship item that is spawned unparented and re-parented afterwards has
                // already replicated a world pose that vanilla later reads as elevator-local.
                note = UnityEngine.Object.Instantiate(
                    Prefab, anchor.position, anchor.rotation, elevator);
                // The prefab is HideAndDontSave so it never shows in the hierarchy
                // or gets swept by a scene unload; a live clone must be an ordinary
                // object or nothing that enumerates the scene can see it — the
                // duplicate scan above included.
                note.hideFlags = HideFlags.None;
                note.SetActive(true);

                // Position, rotation, and scale are authored BEFORE Spawn() on purpose: with
                // AutoObjectParentSync off, Netcode replicates the transform once in the
                // CreateObjectMessage spawn payload (position, rotation, lossyScale) to all
                // connected and late-joining clients while keeping the host's elevator parent.
                CCTVStickyNoteProp prop = note.GetComponent<CCTVStickyNoteProp>();
                prop?.AdoptAuthoredScale(anchor.localScale);

                note.GetComponent<NetworkObject>().Spawn();

                PlaceAtAnchor(note, anchor);
                _trackedNote = prop;

                if (!_spawnLogged)
                {
                    _spawnLogged = true;
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV] Spawned the CCTV controls sticky note at the station note anchor: " +
                        $"world={anchor.position} anchorLocal={anchor.localPosition} euler={anchor.eulerAngles}.");
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Failed to spawn the CCTV sticky note: {ex.Message}");

                // #1433 — a clone that never reached Spawn() is not in the NGO
                // spawn list, so no poll would ever adopt it; destroy it rather
                // than leave an unregistered orphan. A spawned clone stays: it is
                // live on every client and the spawn-list poll adopts it.
                if (note != null)
                {
                    NetworkObject networkObject = note.GetComponent<NetworkObject>();
                    if (networkObject == null || !networkObject.IsSpawned)
                        UnityEngine.Object.Destroy(note);
                }

                // #1433 — back off through the settle gate so a persistent failure
                // spawns at most once per window and the poll can adopt a note
                // that spawned before the throw.
                _settleAt = Time.realtimeSinceStartup + SpawnRetryBackoffSeconds;
            }
            finally
            {
                _spawnInProgress = false;
                RecordNoteStep("CCTVStickyNoteItem.EnsureSpawnedInShip.InstantiateAndSpawn", startedAt);
            }
        }

        /// <summary>
        /// #1433 — the cheap repeating probe. Walks the NGO spawned set, which holds
        /// every note the host spawned or restored and every replica a client
        /// received (including the inactive ones only <see cref="NormalizeRestoredNote"/>
        /// wakes). The set is iterated with its struct enumerator, so the poll
        /// allocates nothing.
        /// </summary>
        private static CCTVStickyNoteProp FindSpawnedNote()
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || network.SpawnManager == null)
                return null;

            CCTVStickyNoteProp found = null;
            foreach (NetworkObject spawned in network.SpawnManager.SpawnedObjectsList)
            {
                if (spawned == null || !spawned.TryGetComponent(out CCTVStickyNoteProp candidate))
                    continue;
                if (IsExistingNoteCandidate(candidate))
                {
                    found = candidate;
                    break;
                }
            }

            // Adopted outside the loop: the repairs re-parent and re-activate the
            // note, and nothing may touch the spawned set mid-enumeration.
            if (found != null)
                AdoptExistingNote(found);
            return found;
        }

        /// <summary>
        /// Finds a note this process did not spawn — restored from a save, or
        /// replicated in. The component type is what makes a note a note, and a
        /// save-restored clone carries it just the same.
        ///
        /// Resources.FindObjectsOfTypeAll rather than FindObjectsByType on purpose:
        /// the exact object this has to catch is a clone of our HideAndDontSave
        /// template, and FindObjectsByType does not promise to return objects
        /// flagged DontSave. Missing it would be doubly bad — the restored note
        /// would never be re-activated, and the duplicate guard would be blind to
        /// it, so every save/load cycle would add another invisible note. The price
        /// is that FindObjectsOfTypeAll also returns prefabs and other non-scene
        /// objects, which the scene check filters out, and a 20-30 ms sweep, which
        /// is why it runs at most once per StartOfRound, and only when the saved-item load may
        /// have produced a note outside the ship hierarchy (#1433, #1498).
        /// <paramref name="swept"/> is the raw object count the sweep returned.
        /// </summary>
        private static CCTVStickyNoteProp FindExistingNote(out int swept)
        {
            CCTVStickyNoteProp[] found = Resources.FindObjectsOfTypeAll<CCTVStickyNoteProp>();
            swept = found != null ? found.Length : 0;
            if (found == null)
                return null;

            for (int i = 0; i < found.Length; i++)
            {
                CCTVStickyNoteProp candidate = found[i];
                if (!IsExistingNoteCandidate(candidate))
                    continue;
                AdoptExistingNote(candidate);
                return candidate;
            }

            return null;
        }

        /// <summary>
        /// The filter both probes share: only a note actually instantiated into
        /// the world counts as an existing note.
        /// </summary>
        private static bool IsExistingNoteCandidate(CCTVStickyNoteProp candidate)
        {
            // The prefab template lives under an inactive container in the DontDestroyOnLoad
            // scene and would otherwise read as an existing note forever.
            if (candidate == null || Prefab != null && candidate.gameObject == Prefab)
                return false;
            if (_prefabContainer != null && candidate.transform.IsChildOf(_prefabContainer.transform))
                return false;
            // Assets and prefab templates report an invalid or unloaded scene.
            UnityEngine.SceneManagement.Scene scene = candidate.gameObject.scene;
            return scene.IsValid() && scene.isLoaded;
        }

        internal static bool IsInsideShipBounds(StartOfRound round, Vector3 worldPosition)
        {
            if (round == null)
                return false;
            if (round.shipInnerRoomBounds != null && round.shipInnerRoomBounds.bounds.Contains(worldPosition))
                return true;
            return round.shipBounds != null && round.shipBounds.bounds.Contains(worldPosition);
        }

        private static void AdoptExistingNote(CCTVStickyNoteProp note)
        {
            RegisterLiveNote(note);
            NormalizeRestoredNote(note.gameObject);
            note.EnsureClientShipParent();
            if (CCTVOperatorStation.IsBuilding)
            {
                _pendingPoseRepairNote = note;
                return;
            }
            RepairRestoredNoteRotation(note);
            RepairRestoredNoteParent(note);
        }

        private static void RunPendingPoseRepair()
        {
            CCTVStickyNoteProp note = _pendingPoseRepairNote;
            _pendingPoseRepairNote = null;
            if (note == null)
                return;
            RepairRestoredNoteRotation(note);
            RepairRestoredNoteParent(note);
        }

        /// <summary>
        /// Repairs a note restored from the save. The load clones Item.spawnPrefab
        /// verbatim, so a clone of our HideAndDontSave template comes back flagged
        /// not-to-save, and inactive wherever the template was not woken for the
        /// clone (#1418): invisible, and unable to run the Start that adopts the
        /// vanilla look.
        ///
        /// Only objects still carrying the template's hide flags are touched, so a
        /// note that is merely disabled because someone pocketed it is left alone.
        /// </summary>
        private static void NormalizeRestoredNote(GameObject note)
        {
            if (note == null || note.hideFlags == HideFlags.None)
                return;

            note.hideFlags = HideFlags.None;
            if (!note.activeSelf)
                note.SetActive(true);

            SurveillanceBootstrap.Log?.LogInfo(
                "[LethalCCTV] Normalized a save-restored CCTV sticky note cloned from the prefab template.");
        }

        /// <summary>
        /// #582 — vanilla's ship-item persistence stores a position and nothing
        /// else: LoadShipGrabbableItems re-instantiates every saved item with
        /// Quaternion.identity. A note that spawned at an authored anchor therefore
        /// comes back from a save load standing bolt upright, and the tracked-note
        /// duplicate guard stops the spawn path from ever re-placing it.
        ///
        /// One-shot at adoption, server-side. An identity rotation is the tell that
        /// vanilla — not a player — last wrote it: a note still sitting on its
        /// anchor gets the anchor's full authored rotation back, and one the crew
        /// carried elsewhere only gets the flat resting orientation the vanilla note
        /// itself uses, since its authored pose says nothing about where it now is.
        /// </summary>
        private static void RepairRestoredNoteRotation(CCTVStickyNoteProp note)
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsServer || !network.IsListening)
                return;
            if (!CanRepositionNote(note))
                return;

            Transform ship = StartOfRound.Instance != null ? StartOfRound.Instance.elevatorTransform : null;
            Quaternion localRotation = ToShipLocalRotation(ship, note.transform.rotation);
            if (Quaternion.Angle(localRotation, Quaternion.identity) > RestoredIdentityRotationToleranceDeg)
                return;

            Transform anchor = CCTVOperatorStation.NoteAnchor;
            bool onAnchor = anchor != null &&
                            (anchor.position - note.transform.position).sqrMagnitude <=
                            RestoredAnchorAdoptionRadius * RestoredAnchorAdoptionRadius;

            Quaternion repairedLocal = onAnchor
                ? ToShipLocalRotation(ship, anchor.rotation)
                : Quaternion.Euler(VanillaFlatRestingEuler);
            note.transform.rotation = ship != null ? ship.rotation * repairedLocal : repairedLocal;
            note.floorYRot = Mathf.RoundToInt(repairedLocal.eulerAngles.y);
            if (onAnchor)
                note.AdoptAuthoredScale(anchor.localScale);

            SurveillanceBootstrap.Log?.LogInfo(
                "[LethalCCTV] Restored CCTV sticky note came back from the save with no rotation; re-applied the " +
                (onAnchor ? "authored note anchor orientation." : "vanilla flat resting orientation."));
        }

        /// <summary>
        /// #1418 — ensures a save-restored note stays under the ship on the host. With
        /// AutoObjectParentSync off (matching every vanilla GrabbableObject), NetworkObject.Spawn
        /// preserves the instantiate-time elevator parent on the host, and clients attach unparented
        /// in-ship notes locally in <see cref="CCTVStickyNoteProp.EnsureClientShipParent"/> and
        /// vanilla's <c>SyncShipUnlockablesClientRpc</c>. This server-side check still repairs any
        /// detached host note (e.g., restored outside elevatorTransform).
        ///
        /// One-shot at adoption, after the rotation repair. The decision itself is
        /// <see cref="CctvStickyNoteRestorePolicy.DecideParentRepair"/>.
        /// </summary>
        private static void RepairRestoredNoteParent(CCTVStickyNoteProp note)
        {
            Transform ship = StartOfRound.Instance != null ? StartOfRound.Instance.elevatorTransform : null;
            if (note == null || ship == null)
                return;

            NetworkManager network = NetworkManager.Singleton;
            bool isServer = network != null && network.IsServer && network.IsListening;
            Transform priorParent = note.transform.parent;
            Transform anchor = CCTVOperatorStation.NoteAnchor;
            bool nearAnchor = anchor != null &&
                              (anchor.position - note.transform.position).sqrMagnitude <=
                              RestoredAnchorAdoptionRadius * RestoredAnchorAdoptionRadius;

            switch (CctvStickyNoteRestorePolicy.DecideParentRepair(
                        isServer, CanRepositionNote(note), priorParent == ship, nearAnchor))
            {
                case CctvStickyNoteRestorePolicy.ParentRepair.PlaceAtAnchor:
                    PlaceAtAnchor(note.gameObject, anchor);
                    break;
                case CctvStickyNoteRestorePolicy.ParentRepair.SettleInPlace:
                    note.transform.SetParent(ship, worldPositionStays: true);
                    SettleOnShip(
                        note,
                        ship.InverseTransformPoint(note.transform.position),
                        Mathf.RoundToInt(ToShipLocalRotation(ship, note.transform.rotation).eulerAngles.y));
                    break;
                default:
                    return;
            }

            if (note.transform.parent != ship)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    "[LethalCCTV] Restored CCTV sticky note could not be parented to the ship; it will not travel with it.");
                return;
            }

            SurveillanceBootstrap.Log?.LogInfo(
                $"[LethalCCTV] Restored CCTV sticky note parent repaired: parent='{(priorParent != null ? priorParent.name : "null")}' " +
                $"-> ship world={note.transform.position}");
        }

        /// <summary>
        /// #582 — publishes a freshly authored anchor pose to the live note, called
        /// by the ship-scoped placement handlers after an F9 Y4NGZDebugTools save or
        /// delete has already updated the anchor. The note carries no
        /// NetworkTransform, so a transform write would be host-local; the only
        /// replicating move is a despawn/respawn one-shot, and that is server-only.
        /// A non-host still saves the record — it is their own local placement
        /// profile — but their live note cannot move until a host round spawns from
        /// it, and the returned message says so instead of leaving them guessing.
        /// </summary>
        internal static string RespawnForAuthoring()
        {
            NetworkManager network = NetworkManager.Singleton;
            if (network == null || !network.IsServer || !network.IsListening)
                return "HOST ONLY respawn skipped - the pose applies when a host spawns the note from this profile";

            CCTVStickyNoteProp note = _trackedNote;
            if (note == null)
                return "no live note tracked yet - it will spawn at the authored pose";
            if (!CanRepositionNote(note))
                return "note is held or parented right now - the authored pose applies on its next respawn";

            RespawnNoteAtAnchor();
            return "live note is respawning at the authored pose for every client";
        }

        /// <summary>
        /// A note may only be repositioned onto the anchor while nothing else owns
        /// its pose. Held/pocketed covers the local player, isHeldByEnemy covers a
        /// hoarding bug carrying it off, and parentObject covers anything that has
        /// re-parented the prop (an enemy hand, a container).
        /// </summary>
        private static bool CanRepositionNote(CCTVStickyNoteProp note)
        {
            return note != null &&
                   !note.isHeld &&
                   !note.isPocketed &&
                   !note.isHeldByEnemy &&
                   note.parentObject == null;
        }

        /// <summary>
        /// #582 — the note carries no NetworkTransform, so a host-side transform
        /// write is invisible to every connected client. Once the authoring session
        /// ends, the only way to publish the final pose is to despawn the note and
        /// let <see cref="EnsureSpawnedInShip"/> spawn a fresh one at the anchor on
        /// the next tick: the new spawn payload replicates position, rotation and
        /// scale to everyone in one shot.
        /// </summary>
        private static void RespawnNoteAtAnchor()
        {
            CCTVStickyNoteProp note = _trackedNote;
            if (!CanRepositionNote(note))
                return;
            if (CCTVOperatorStation.NoteAnchor == null)
                return;

            try
            {
                NetworkObject networkObject = note.GetComponent<NetworkObject>();
                if (networkObject != null && networkObject.IsSpawned)
                    networkObject.Despawn(destroy: true);
                else
                    UnityEngine.Object.Destroy(note.gameObject);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] Failed to despawn the CCTV sticky note for its re-place: {ex.Message}");
                return;
            }

            _trackedNote = null;
            // The settle window is a first-load duplicate guard; it has long since
            // elapsed here, and the respawn must not wait it out again.
            _settleAt = 0f;
            // Hold the existing-note poll off for one interval so it cannot adopt
            // the note that is still being destroyed at the end of this frame.
            _nextExistingScanAt = Time.realtimeSinceStartup + ExistingScanIntervalSeconds;
            // The ship-scoped probe must not see the dying object either.
            // Discovery resumes next frame, followed by a separate spawn frame.
            _ensureFrame = Time.frameCount;
            _fullScanDoneThisRound = true;
            _fullScanPending = false;
            _spawnPending = false;
            _spawnLogged = false;

            SurveillanceBootstrap.Log?.LogMessage(
                "[LethalCCTV] CCTV sticky note edit session ended; despawned the note so the next tick respawns it " +
                "at the authored anchor pose for every client.");
        }

        /// <summary>
        /// Settles a note the way vanilla settles a ship item: parented to the
        /// elevator, fall state already complete, and both floor positions
        /// expressed in the parent's space. Assigning them from an unparented
        /// transform would store world coordinates that vanilla later reinterprets
        /// as local the moment it parents the item to the elevator.
        ///
        /// The transform rotation write is what holds the authored orientation: the
        /// settled path is entered with reachedFloorTarget already true, and the
        /// per-frame euler rewrite lives in the branch that is still landing, so
        /// nothing reads itemProperties.restingRotation here. It is deliberately
        /// NOT written: restingRotation is shared by every instance of this Item,
        /// so stamping the anchor's pitch and roll into it would corrupt the
        /// orientation of every later player drop (#582 review).
        ///
        /// Server only — see <see cref="RespawnForAuthoring"/>.
        /// </summary>
        private static void PlaceAtAnchor(GameObject note, Transform anchor)
        {
            if (note == null || anchor == null)
                return;

            var grabbable = note.GetComponent<GrabbableObject>();
            if (grabbable == null)
                return;

            // Pose and scale go on the host transform; for fresh spawns SpawnNote already applied
            // them prior to NetworkObject.Spawn so NGO's CreateObjectMessage carries them to all
            // connected and late-joining clients.
            note.transform.SetPositionAndRotation(anchor.position, anchor.rotation);
            // The station root and the elevator are both authored at unit scale, so
            // the anchor's local scale is already the note's scale in ship space.
            // This is what makes the editor's C/V keys resize the note; routing it
            // through the prop also retires the prop's vanilla-scale normalisation.
            if (grabbable is CCTVStickyNoteProp prop)
                prop.AdoptAuthoredScale(anchor.localScale);
            else
                note.transform.localScale = anchor.localScale;

            Transform ship = StartOfRound.Instance != null ? StartOfRound.Instance.elevatorTransform : null;
            // Server-side ship parenting (clients attach locally in CCTVStickyNoteProp.EnsureClientShipParent
            // and vanilla SyncShipUnlockablesClientRpc because AutoObjectParentSync is off).
            NetworkManager network = NetworkManager.Singleton;
            bool isServer = network != null && network.IsServer && network.IsListening;
            if (isServer && ship != null && note.transform.parent != ship)
                note.transform.SetParent(ship, worldPositionStays: true);

            SettleOnShip(
                grabbable,
                ship != null ? ship.InverseTransformPoint(anchor.position) : note.transform.localPosition,
                // Bookkeeping only: floorYRot is what vanilla's own save/drop paths
                // read back as the item's settled yaw. The exact orientation is
                // already on the transform from the SetPositionAndRotation above, and
                // is NOT re-derived from this rounded degree value — doing so would
                // quantise the authored pose for nothing.
                Mathf.RoundToInt(ToShipLocalRotation(ship, anchor.rotation).eulerAngles.y));
        }

        /// <summary>
        /// The vanilla "resting in the ship" state: in the ship room, not held, and
        /// landed rather than falling. <paramref name="shipLocalPosition"/> must be
        /// in elevator space, see <see cref="PlaceAtAnchor"/>.
        /// </summary>
        private static void SettleOnShip(GrabbableObject grabbable, Vector3 shipLocalPosition, int floorYRot)
        {
            grabbable.isInShipRoom = true;
            grabbable.isInElevator = true;
            grabbable.isInFactory = false;
            grabbable.scrapPersistedThroughRounds = true;
            grabbable.isHeld = false;
            grabbable.isPocketed = false;
            grabbable.heldByPlayerOnServer = false;
            grabbable.playerHeldBy = null;

            // Landed, not falling: the pose is authored, so there is nothing for
            // FallToGround to lerp — and nothing to raycast for either, which is
            // what used to drop the note through the floor (#582).
            grabbable.fallTime = 1f;
            grabbable.hasHitGround = true;
            grabbable.reachedFloorTarget = true;
            grabbable.targetFloorPosition = shipLocalPosition;
            grabbable.startFallingPosition = shipLocalPosition;
            grabbable.floorYRot = floorYRot;
        }

        private static Quaternion ToShipLocalRotation(Transform ship, Quaternion worldRotation)
        {
            return ship != null ? Quaternion.Inverse(ship.rotation) * worldRotation : worldRotation;
        }

        // ------------------------------------------------------------------

        private static int ResolveLayer(string name, int fallback)
        {
            int layer = LayerMask.NameToLayer(name);
            return layer >= 0 ? layer : fallback;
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
                SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Tag '{tag}' was not available for {obj.name}.");
            }
        }
    }
}
