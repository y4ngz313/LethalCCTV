using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Dawn;
using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using UnityEngine.AI;
using UnityEngine.Audio;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Experience.Scan;
using Y4NGZCompany.Facility.Interior;

namespace Y4NGZCompany.Facility.Security.Drone
{
    /// <summary>
    /// #1741: the Security Drone enemy and its Drone Core scrap, built from the visual-only
    /// <c>SecurityDrone</c> prefab in <c>lethalcctv-fixtures.bundle</c> and registered at plugin
    /// load on every install, whatever the config says, so every peer's network prefab list and
    /// item list match. Neither has a spawn table: drones come only from <see cref="SecurityDroneFleet"/>
    /// (or a debug spawn the fleet adopts) and cores only from a drone's death.
    ///
    /// Both templates are active children of one inactive DontDestroyOnLoad container: the
    /// templates never wake, while every clone (NGO's on clients, vanilla's spawn and the ship-item
    /// load) comes out active with a resolvable NetworkObject. Only the container carries hide
    /// flags, because a clone copies its source's flags and vanilla's sweeps (ship save,
    /// end-of-round prop despawn) must still find a Drone Core.
    /// </summary>
    internal static class SecurityDroneAssets
    {
        internal const string DroneEnemyName = "Security Drone";
        internal const string DroneCoreItemName = "Drone Core";
        /// <summary>Child of <c>Body/BeepAnchor</c> carrying the hover loop source.</summary>
        internal const string HoverLoopObjectName = "HoverLoopAudio";
        /// <summary>Child of <c>Body/BeepAnchor</c> carrying the charge source.</summary>
        internal const string ChargeAudioObjectName = "ChargeAudio";
        private const string LaunchSoundObjectName = "SecurityDroneLaunchSound";

        private const string DawnNamespace = "lethalcctv";
        private const string DroneEnemyKey = "security_drone";
        private const string DroneCoreItemKey = "drone_core";
        private const string NetworkHashScope = "SecurityDrone";
        private const string DroneCorePrefabName = "SecurityDroneCore";
        private const string ContainerName = "LethalCCTV_SecurityDronePrefabContainer";
        private const string ScanNodeObjectName = "ScanNode";
        private const string CoreModelObjectName = "Model";
        private const float DroneCoreModelScale = 0.5f;
        private const float DroneCoreFallbackSize = 0.3f;
        private const float DroneScanNodeSize = 0.7f;
        private const int DroneScanMaxRangeMeters = 15;
        private const float DroneAgentHeight = 0.6f;
        private const int EnemiesLayerFallback = 19;
        private const int PropsLayerFallback = 6;

        // Mechanical vanilla scrap whose inventory icon and grab/drop/pocket sounds the core borrows,
        // most fitting first; any scrap with a drop sound is the last resort.
        private static readonly string[] CorePresentationDonors = { "V-type engine", "Large axle", "Metal sheet" };

        private static bool _registrationAttempted;
        private static bool _corePresentationBound;
        private static GameObject _container;
        private static AudioMixerGroup _worldMixerGroup;

        internal static GameObject DronePrefab { get; private set; }
        internal static EnemyType DroneEnemyType { get; private set; }
        internal static GameObject DroneCorePrefab { get; private set; }
        internal static Item DroneCoreItem { get; private set; }
        internal static AudioClip HoverLoopClip { get; private set; }
        internal static AudioClip DeathClip { get; private set; }
        internal static AudioClip ChargeClip { get; private set; }
        internal static AudioClip LaserClip { get; private set; }
        internal static AudioClip ChirpSpottedClip { get; private set; }
        internal static AudioClip ChirpLostClip { get; private set; }
        internal static AudioClip ChirpHitClip { get; private set; }
        internal static AudioClip PowerupClip { get; private set; }
        internal static AudioClip BayLaunchClip { get; private set; }

        /// <summary>Plugin load, once: builds and registers the drone enemy and the Drone Core item.</summary>
        internal static void EnsureRegistered()
        {
            if (_registrationAttempted)
                return;
            _registrationAttempted = true;

            GameObject source;
            try
            {
                source = CctvFixtureAssets.GetBundledAsset<GameObject>(SecurityDroneNodes.DronePrefab);
                if (source == null)
                {
                    SurveillanceBootstrap.Log?.LogWarning(
                        $"[SecurityDrone] Bundle prefab '{SecurityDroneNodes.DronePrefab}' not found; the Security Drone and Drone Core are not registered.");
                    return;
                }

                HoverLoopClip = CctvFixtureAssets.GetBundledAudioClip(SecurityDroneNodes.ClipHoverLoop);
                DeathClip = CctvFixtureAssets.GetBundledAudioClip(SecurityDroneNodes.ClipDeath);
                ChargeClip = CctvFixtureAssets.GetBundledAudioClip(SecurityDroneNodes.ClipCharge);
                LaserClip = CctvFixtureAssets.GetBundledAudioClip(SecurityDroneNodes.ClipLaser);
                ChirpSpottedClip = CctvFixtureAssets.GetBundledAudioClip(SecurityDroneNodes.ClipChirpSpotted);
                ChirpLostClip = CctvFixtureAssets.GetBundledAudioClip(SecurityDroneNodes.ClipChirpLost);
                ChirpHitClip = CctvFixtureAssets.GetBundledAudioClip(SecurityDroneNodes.ClipChirpHit);
                PowerupClip = CctvFixtureAssets.GetBundledAudioClip(SecurityDroneNodes.ClipPowerup);
                BayLaunchClip = CctvFixtureAssets.GetBundledAudioClip(SecurityDroneNodes.ClipBayLaunch);
                RegisterDrone(source);
            }
            catch (Exception e)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[SecurityDrone] Security Drone registration failed: {e}");
                return;
            }

            try
            {
                RegisterDroneCore(source);
            }
            catch (Exception e)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[SecurityDrone] Drone Core registration failed: {e}");
            }
        }

        /// <summary>
        /// Every peer: routes a drone or core AudioSource into the diagetic mixer's SFX group, so
        /// deafening and the ship-door muffle apply. Vanilla assigns world groups only in prefab
        /// data and a runtime-built prefab has none, so the group is resolved from SoundManager
        /// (as ContractSpatialAudio and BloodFXGibAudio do) once a round scene exists.
        /// </summary>
        internal static void RouteToWorldMixer(AudioSource source)
        {
            if (source == null || source.outputAudioMixerGroup != null)
                return;
            AudioMixerGroup group = ResolveWorldMixerGroup();
            if (group != null)
                source.outputAudioMixerGroup = group;
        }

        /// <summary>
        /// Every peer: plays a launch one-shot (power-up or bay launch) on a temporary source with the bay's sound range, following
        /// <paramref name="follow"/> when given, else at <paramref name="position"/>, and destroys it when the clip ends.
        /// </summary>
        internal static void PlayLaunchSound(AudioClip clip, Vector3 position, Transform follow)
        {
            if (clip == null)
                return;
            var holder = new GameObject(LaunchSoundObjectName);
            if (follow != null)
                holder.transform.SetParent(follow, false);
            else
                holder.transform.position = position;
            AudioSource source = holder.AddComponent<AudioSource>();
            ConfigureWorldSource(source, loop: false, SecurityDroneMath.BaySoundVolume, SecurityDroneMath.BaySoundMinDistanceMeters, SecurityDroneMath.BaySoundMaxDistanceMeters);
            RouteToWorldMixer(source);
            source.PlayOneShot(clip);
            UnityEngine.Object.Destroy(holder, clip.length);
        }

        /// <summary>
        /// Every peer, from a spawned core: borrows a vanilla scrap item's inventory icon and
        /// grab/drop/pocket sounds once the item list exists.
        /// </summary>
        internal static void EnsureDroneCorePresentation()
        {
            if (_corePresentationBound || DroneCoreItem == null)
                return;

            List<Item> items = StartOfRound.Instance != null && StartOfRound.Instance.allItemsList != null
                ? StartOfRound.Instance.allItemsList.itemsList
                : null;
            if (items == null)
                return;

            Item donor = null;
            for (int d = 0; d < CorePresentationDonors.Length && donor == null; d++)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    Item candidate = items[i];
                    if (candidate != null && string.Equals(candidate.itemName, CorePresentationDonors[d], StringComparison.OrdinalIgnoreCase))
                    {
                        donor = candidate;
                        break;
                    }
                }
            }

            for (int i = 0; donor == null && i < items.Count; i++)
            {
                Item candidate = items[i];
                if (candidate != null && candidate != DroneCoreItem && candidate.isScrap && candidate.dropSFX != null)
                    donor = candidate;
            }

            if (donor == null)
                return;

            Item item = DroneCoreItem;
            if (item.itemIcon == null)
                item.itemIcon = donor.itemIcon;
            if (item.grabSFX == null)
                item.grabSFX = donor.grabSFX;
            if (item.dropSFX == null)
                item.dropSFX = donor.dropSFX;
            if (item.pocketSFX == null)
                item.pocketSFX = donor.pocketSFX;
            _corePresentationBound = true;
            SurveillanceBootstrap.Log?.LogInfo($"[SecurityDrone] Drone Core borrows the icon and sounds of vanilla '{donor.itemName}'.");
        }

        private static void RegisterDrone(GameObject source)
        {
            GameObject prefab = BuildDronePrefab(source);
            EnemyType enemyType = BuildEnemyType(prefab);
            prefab.GetComponent<SecurityDroneAI>().enemyType = enemyType;

            // No FixMixerGroups: DawnLib 0.9.25 TryRestoreAudioSource returns from its whole loop on a source with no mixer group and can skip other mods' prefabs; RouteToWorldMixer routes ours at spawn.
            DawnLibCompat.RegisterNetworkPrefab(prefab);
            DronePrefab = prefab;
            DroneEnemyType = enemyType;
            DefineDroneEnemy(enemyType);
        }

        private static void RegisterDroneCore(GameObject source)
        {
            Transform body = source.transform.Find(SecurityDroneNodes.DroneBody);
            GameObject prefab = BuildDroneCorePrefab(body);
            Item item = BuildDroneCoreItem(prefab);
            prefab.GetComponent<GrabbableObject>().itemProperties = item;

            // Same as the drone: the core's AudioSource is routed at spawn by DroneCoreValueSync, not by DawnLib's mixer fix.
            DawnLibCompat.RegisterNetworkPrefab(prefab);
            DroneCorePrefab = prefab;
            DroneCoreItem = item;
            DefineDroneCoreItem(item);
        }

        // DawnLib's builder types stay out of the callers' JIT, so a broken DawnLib only loses the definition.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DefineDroneEnemy(EnemyType enemyType)
        {
            try
            {
                DawnLib.DefineEnemy(NamespacedKey<DawnEnemyInfo>.From(DawnNamespace, DroneEnemyKey), enemyType, builder => { });
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[SecurityDrone] Registered enemy '{DroneEnemyName}' ({DawnNamespace}:{DroneEnemyKey}) through DawnLib.DefineEnemy.");
            }
            catch (Exception e)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[SecurityDrone] DawnLib.DefineEnemy failed for '{DroneEnemyName}': {e.Message}");
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void DefineDroneCoreItem(Item item)
        {
            try
            {
                DawnLibCompat.RegisterNamespacedItem(DawnNamespace, DroneCoreItemKey, item);
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[SecurityDrone] Registered item '{DroneCoreItemName}' ({DawnNamespace}:{DroneCoreItemKey}) through DawnLib.DefineItem.");
            }
            catch (Exception e)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[SecurityDrone] DawnLib.DefineItem failed for '{DroneCoreItemName}': {e.Message}");
            }
        }

        private static GameObject BuildDronePrefab(GameObject source)
        {
            GameObject prefab = UnityEngine.Object.Instantiate(source, EnsureContainer().transform, false);
            prefab.name = SecurityDroneNodes.DronePrefab;
            int enemiesLayer = ResolveLayer("Enemies", EnemiesLayerFallback);
            SetTagSafe(prefab, "Enemy");
            prefab.layer = enemiesLayer;
            // Vanilla enemy meshes sit on the Enemies layer, which the CCTV feeds also draw.
            Renderer[] renderers = prefab.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
                renderers[i].gameObject.layer = enemiesLayer;

            // EnemyAI's serverPosition sync owns replication; a NetworkTransform would fight it.
            NetworkTransform[] networkTransforms = prefab.GetComponentsInChildren<NetworkTransform>(true);
            for (int i = 0; i < networkTransforms.Length; i++)
                UnityEngine.Object.DestroyImmediate(networkTransforms[i]);

            NetworkObject networkObject = prefab.GetComponent<NetworkObject>();
            if (networkObject == null)
                networkObject = prefab.AddComponent<NetworkObject>();
            networkObject.SynchronizeTransform = true;
            CctvFixtureAssets.AssignStableNetworkHash(networkObject, NetworkHashScope, SecurityDroneNodes.DronePrefab);

            // A kinematic body makes the moving triggers a compound the door and player triggers
            // see, as on vanilla enemies.
            EnsureKinematicBody(prefab);

            // EnemyAI dereferences its agent; the drone flies by transform, so it stays disabled.
            NavMeshAgent agent = prefab.GetComponent<NavMeshAgent>();
            if (agent == null)
                agent = prefab.AddComponent<NavMeshAgent>();
            agent.radius = SecurityDroneMath.AvoidanceRadiusMeters;
            agent.height = DroneAgentHeight;
            agent.baseOffset = 0f;
            agent.speed = SecurityDroneMath.PatrolSpeed;
            agent.updateRotation = false;
            agent.obstacleAvoidanceType = ObstacleAvoidanceType.NoObstacleAvoidance;
            agent.enabled = false;

            Animator animator = prefab.GetComponent<Animator>();
            if (animator != null)
                animator.applyRootMotion = false;

            Light spotlight = FindComponent<Light>(prefab.transform, SecurityDroneNodes.DroneSpotlight);
            if (spotlight != null)
                spotlight.enabled = false;

            Transform beepAnchor = prefab.transform.Find(SecurityDroneNodes.DroneBeepAnchor);
            if (beepAnchor == null)
                beepAnchor = prefab.transform;
            AudioSource voice = beepAnchor.gameObject.AddComponent<AudioSource>();
            ConfigureWorldSource(voice, loop: false, volume: 1f, minDistance: 3f, maxDistance: 28f);

            var hoverObject = new GameObject(HoverLoopObjectName);
            hoverObject.transform.SetParent(beepAnchor, false);
            AudioSource hover = hoverObject.AddComponent<AudioSource>();
            ConfigureWorldSource(hover, loop: true, volume: 0.7f, minDistance: 2f, maxDistance: 18f);
            hover.clip = HoverLoopClip;

            var chargeObject = new GameObject(ChargeAudioObjectName);
            chargeObject.transform.SetParent(beepAnchor, false);
            AudioSource charge = chargeObject.AddComponent<AudioSource>();
            ConfigureWorldSource(charge, loop: false, volume: 1f, minDistance: 3f, maxDistance: 28f);
            charge.clip = ChargeClip;

            Transform cameraAnchor = prefab.transform.Find(SecurityDroneNodes.DroneCameraAnchor);
            SecurityDroneAI ai = prefab.AddComponent<SecurityDroneAI>();
            // EnemyAI's public fields are serialized, so every clone carries them.
            ai.agent = agent;
            ai.creatureAnimator = animator;
            ai.creatureVoice = voice;
            ai.creatureSFX = voice;
            ai.dieSFX = DeathClip;
            ai.eye = cameraAnchor != null ? cameraAnchor : prefab.transform;
            ai.enemyHP = SecurityDroneSettings.Health;
            ai.AIIntervalTime = SecurityDroneAI.AIIntervalSeconds;
            ai.moveTowardsDestination = false;
            ai.exitVentAnimationTime = 0f;
            ai.enemyBehaviourStates = new[] { new EnemyBehaviourState { name = "Flying" } };

            PrepareHitCollider(prefab, ai, enemiesLayer);
            AddDroneScanNode(prefab);
            return prefab;
        }

        // HDRP renders HDAdditionalLightData's intensity, so the lamp's values go through it; every drone re-applies them each time
        // its lamp turns on.
        internal static void ConfigureSpotlight(Light spotlight)
        {
            spotlight.shadows = LightShadows.None;
            spotlight.range = SecurityDroneMath.SpotlightRangeMeters;
            spotlight.spotAngle = SecurityDroneMath.SpotlightOuterAngleDegrees;
            HDAdditionalLightData data = spotlight.GetComponent<HDAdditionalLightData>();
            if (data == null)
                return;
            data.SetIntensity(SecurityDroneMath.SpotlightLumens, LightUnit.Lumen);
            data.innerSpotPercent = SecurityDroneMath.SpotlightInnerPercent;
        }

        private static void PrepareHitCollider(GameObject prefab, SecurityDroneAI ai, int enemiesLayer)
        {
            Transform hitTransform = prefab.transform.Find(SecurityDroneNodes.DroneCollider);
            Collider hitCollider = hitTransform != null ? hitTransform.GetComponent<Collider>() : null;
            if (hitCollider == null)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[SecurityDrone] '{SecurityDroneNodes.DroneCollider}' has no collider in the bundle prefab; using a fallback box.");
                var fallback = new GameObject(SecurityDroneNodes.DroneCollider);
                fallback.transform.SetParent(prefab.transform, false);
                BoxCollider box = fallback.AddComponent<BoxCollider>();
                box.size = Vector3.one * 0.6f;
                hitCollider = box;
            }

            // Vanilla's shotgun spherecasts layer 19 for EnemyAICollisionDetect, and the shovel and
            // door triggers read it too; as a trigger it never blocks the drone's own casts.
            hitCollider.isTrigger = true;
            hitCollider.gameObject.layer = enemiesLayer;
            SetTagSafe(hitCollider.gameObject, "Enemy");
            EnemyAICollisionDetect detect = hitCollider.gameObject.GetComponent<EnemyAICollisionDetect>();
            if (detect == null)
                detect = hitCollider.gameObject.AddComponent<EnemyAICollisionDetect>();
            detect.mainScript = ai;
            detect.canCollideWithEnemies = false;
            detect.onlyCollideWhenGrounded = false;

            // #1878: melee and gunfire resolve their target through RaycastHit.transform, which Unity
            // retargets to the attached Rigidbody's transform. The root's kinematic body would swallow
            // this child hitbox, so vanilla's shovel (IHittable) and shotgun (EnemyAICollisionDetect)
            // lookups on hit.transform would find nothing. Its own kinematic, gravity-free body makes the
            // hitbox the attached body, as on the facility cameras (#563).
            EnsureKinematicBody(hitCollider.gameObject);
        }

        private static void AddDroneScanNode(GameObject prefab)
        {
            var scanObject = new GameObject(ScanNodeObjectName);
            scanObject.transform.SetParent(prefab.transform, false);
            BoxCollider scanCollider = scanObject.AddComponent<BoxCollider>();
            scanCollider.isTrigger = true;
            scanCollider.size = Vector3.one * DroneScanNodeSize;
            ScanNodeProperties scanNode = scanObject.AddComponent<ScanNodeProperties>();
            scanNode.scrapValue = 0;
            ScanNodePolicy.Apply(scanNode, ScanNodeRole.Enemy, ScanNodePolicy.Danger, DroneEnemyName, "Facility security");
            scanNode.maxRange = DroneScanMaxRangeMeters;
            // HUDManager reads the scan hit through RaycastHit.transform, the attached Rigidbody's transform; without a body of its
            // own the node would resolve to the root's kinematic one, which carries no ScanNodeProperties.
            EnsureKinematicBody(scanObject);
        }

        private static Rigidbody EnsureKinematicBody(GameObject target)
        {
            Rigidbody body = target.GetComponent<Rigidbody>();
            if (body == null)
                body = target.AddComponent<Rigidbody>();
            body.isKinematic = true;
            body.useGravity = false;
            return body;
        }

        private static EnemyType BuildEnemyType(GameObject prefab)
        {
            EnemyType enemyType = ScriptableObject.CreateInstance<EnemyType>();
            enemyType.name = SecurityDroneNodes.DronePrefab;
            enemyType.enemyName = DroneEnemyName;
            enemyType.enemyPrefab = prefab;
            enemyType.PowerLevel = 0f;
            enemyType.MaxCount = 4;
            enemyType.spawningDisabled = true;
            enemyType.canDie = true;
            enemyType.canBeStunned = false;
            enemyType.canBeDestroyed = true;
            enemyType.destroyOnDeath = false;
            enemyType.stunTimeMultiplier = 1f;
            enemyType.doorSpeedMultiplier = 1f;
            enemyType.stunGameDifficultyMultiplier = 1f;
            enemyType.pushPlayerForce = 0f;
            enemyType.pushPlayerDistance = 0f;
            enemyType.disableAnimatorWhenFar = false;
            enemyType.canSeeThroughFog = true;
            enemyType.isOutsideEnemy = false;
            enemyType.isDaytimeEnemy = false;
            enemyType.probabilityCurve = AnimationCurve.Constant(0f, 1f, 1f);
            enemyType.numberSpawnedFalloff = AnimationCurve.Linear(0f, 1f, 1f, 0f);
            enemyType.useNumberSpawnedFalloff = false;
            enemyType.miscAnimations = Array.Empty<MiscAnimation>();
            enemyType.audioClips = Array.Empty<AudioClip>();
            return enemyType;
        }

        private static GameObject BuildDroneCorePrefab(Transform sourceBody)
        {
            var root = new GameObject(DroneCorePrefabName);
            root.transform.SetParent(EnsureContainer().transform, false);
            int propsLayer = ResolveLayer("Props", PropsLayerFallback);
            SetTagSafe(root, "PhysicsProp");
            root.layer = propsLayer;

            NetworkObject networkObject = root.AddComponent<NetworkObject>();
            networkObject.SynchronizeTransform = true;
            networkObject.AutoObjectParentSync = false;
            CctvFixtureAssets.AssignStableNetworkHash(networkObject, NetworkHashScope, DroneCorePrefabName);

            // Vanilla items are kinematic; GrabbableObject's own fall lerp places them.
            Rigidbody body = EnsureKinematicBody(root);

            Bounds bounds = new Bounds(new Vector3(0f, DroneCoreFallbackSize * 0.5f, 0f), Vector3.one * DroneCoreFallbackSize);
            MeshRenderer mainRenderer = null;
            if (sourceBody != null)
            {
                GameObject model = UnityEngine.Object.Instantiate(sourceBody.gameObject, root.transform, false);
                model.name = CoreModelObjectName;
                model.transform.localPosition = Vector3.zero;
                model.transform.localRotation = sourceBody.localRotation;
                model.transform.localScale = sourceBody.localScale * DroneCoreModelScale;
                StripToRenderers(model);
                SetLayerRecursive(model.transform, propsLayer);

                if (TryGetLocalMeshBounds(root.transform, model.transform, out Bounds modelBounds))
                {
                    // Rest the model on the item pivot: centred in x/z, its underside at y = 0.
                    model.transform.localPosition = new Vector3(-modelBounds.center.x, -modelBounds.min.y, -modelBounds.center.z);
                    bounds = new Bounds(new Vector3(0f, modelBounds.extents.y, 0f), modelBounds.size);
                }
                mainRenderer = model.GetComponentInChildren<MeshRenderer>(true);
            }
            else
            {
                SurveillanceBootstrap.Log?.LogWarning($"[SecurityDrone] '{SecurityDroneNodes.DroneBody}' is missing from the drone prefab; the Drone Core has no model.");
            }

            BoxCollider collider = root.AddComponent<BoxCollider>();
            collider.isTrigger = false;
            collider.center = bounds.center;
            collider.size = bounds.size;

            AudioSource audio = root.AddComponent<AudioSource>();
            ConfigureWorldSource(audio, loop: false, volume: 1f, minDistance: 4f, maxDistance: 18f);

            PhysicsProp prop = root.AddComponent<PhysicsProp>();
            prop.grabbable = true;
            prop.grabbableToEnemies = true;
            prop.isInFactory = true;
            prop.scrapValue = 0;
            prop.propBody = body;
            prop.propColliders = new Collider[] { collider };
            prop.mainObjectRenderer = mainRenderer;

            root.AddComponent<DroneCoreValueSync>();

            AddDroneCoreScanNode(root, bounds);
            return root;
        }

        private static void AddDroneCoreScanNode(GameObject root, Bounds bounds)
        {
            var scanObject = new GameObject(ScanNodeObjectName);
            scanObject.transform.SetParent(root.transform, false);
            scanObject.transform.localPosition = bounds.center;
            BoxCollider scanCollider = scanObject.AddComponent<BoxCollider>();
            scanCollider.isTrigger = true;
            scanCollider.size = bounds.size;
            ScanNodeProperties scanNode = scanObject.AddComponent<ScanNodeProperties>();
            scanNode.scrapValue = 0;
            ScanNodePolicy.Apply(scanNode, ScanNodeRole.Pickup, ScanNodePolicy.Scrap, DroneCoreItemName, "Value: $0");
            // The scan hit resolves to the attached Rigidbody's transform; the root's kinematic body would swallow this node.
            EnsureKinematicBody(scanObject);
        }

        private static Item BuildDroneCoreItem(GameObject prefab)
        {
            Item item = ScriptableObject.CreateInstance<Item>();
            item.name = DroneCorePrefabName;
            item.itemName = DroneCoreItemName;
            item.spawnPositionTypes = new List<ItemGroup>();
            item.isScrap = true;
            item.isConductiveMetal = true;
            item.weight = 1.12f;
            item.creditsWorth = 0;
            item.minValue = SecurityDroneMath.DroneCoreMinValue;
            item.maxValue = SecurityDroneMath.DroneCoreMaxValue;
            // Vanilla scrap falls from its spawn point to the raycast floor on every peer from
            // Start, the same path the Butler's dropped knife and the ship-item load take.
            item.itemSpawnsOnGround = true;
            item.spawnPrefab = prefab;
            item.requiresBattery = false;
            item.grabAnimationTime = 0.25f;
            item.toolTips = Array.Empty<string>();
            item.allowDroppingAheadOfPlayer = true;
            item.verticalOffset = 0.05f;
            item.restingRotation = Vector3.zero;
            item.rotationOffset = Vector3.zero;
            item.positionOffset = Vector3.zero;
            item.meshOffset = false;
            item.meshVariants = Array.Empty<Mesh>();
            item.materialVariants = Array.Empty<Material>();
            return item;
        }

        private static GameObject EnsureContainer()
        {
            if (_container != null)
                return _container;
            _container = new GameObject(ContainerName);
            _container.hideFlags = HideFlags.HideAndDontSave;
            _container.SetActive(false);
            UnityEngine.Object.DontDestroyOnLoad(_container);
            return _container;
        }

        // Keeps only the mesh renderers: the drone body's lights (and their HDRP data), audio,
        // animators and colliders have no place on a carried item.
        private static void StripToRenderers(GameObject model)
        {
            Component[] components = model.GetComponentsInChildren<Component>(true);
            // Behaviours first: HDAdditionalLightData requires the Light it sits on.
            for (int i = 0; i < components.Length; i++)
            {
                if (components[i] is MonoBehaviour)
                    UnityEngine.Object.DestroyImmediate(components[i]);
            }

            components = model.GetComponentsInChildren<Component>(true);
            for (int i = 0; i < components.Length; i++)
            {
                Component component = components[i];
                if (component == null || component is Transform || component is MeshFilter || component is MeshRenderer || component is SkinnedMeshRenderer)
                    continue;
                UnityEngine.Object.DestroyImmediate(component);
            }
        }

        // Renderer.bounds is empty on an inactive object, so the box comes from mesh bounds.
        private static bool TryGetLocalMeshBounds(Transform root, Transform model, out Bounds bounds)
        {
            bounds = default;
            bool any = false;
            MeshFilter[] filters = model.GetComponentsInChildren<MeshFilter>(true);
            for (int i = 0; i < filters.Length; i++)
            {
                if (filters[i].sharedMesh != null && filters[i].transform.lossyScale.sqrMagnitude > 1e-8f)
                    Encapsulate(root, filters[i].transform, filters[i].sharedMesh.bounds, ref bounds, ref any);
            }

            SkinnedMeshRenderer[] skinned = model.GetComponentsInChildren<SkinnedMeshRenderer>(true);
            for (int i = 0; i < skinned.Length; i++)
            {
                if (skinned[i].sharedMesh != null)
                    Encapsulate(root, skinned[i].transform, skinned[i].sharedMesh.bounds, ref bounds, ref any);
            }

            return any && bounds.size.sqrMagnitude > 1e-6f;
        }

        private static void Encapsulate(Transform root, Transform meshTransform, Bounds meshBounds, ref Bounds bounds, ref bool any)
        {
            Vector3 min = meshBounds.min;
            Vector3 max = meshBounds.max;
            for (int corner = 0; corner < 8; corner++)
            {
                var local = new Vector3(
                    (corner & 1) == 0 ? min.x : max.x,
                    (corner & 2) == 0 ? min.y : max.y,
                    (corner & 4) == 0 ? min.z : max.z);
                Vector3 point = root.InverseTransformPoint(meshTransform.TransformPoint(local));
                if (!any)
                {
                    bounds = new Bounds(point, Vector3.zero);
                    any = true;
                }
                else
                {
                    bounds.Encapsulate(point);
                }
            }
        }

        private static void ConfigureWorldSource(AudioSource source, bool loop, float volume, float minDistance, float maxDistance)
        {
            source.playOnAwake = false;
            source.loop = loop;
            source.spatialBlend = 1f;
            source.dopplerLevel = 0.3f;
            source.rolloffMode = AudioRolloffMode.Linear;
            source.minDistance = minDistance;
            source.maxDistance = maxDistance;
            source.volume = volume;
        }

        private static AudioMixerGroup ResolveWorldMixerGroup()
        {
            if (_worldMixerGroup != null)
                return _worldMixerGroup;

            SoundManager sound = SoundManager.Instance;
            if (sound == null || sound.diageticMixer == null)
                return null;
            AudioMixerGroup[] groups = sound.diageticMixer.FindMatchingGroups("SFX");
            if (groups == null || groups.Length == 0)
                groups = sound.diageticMixer.FindMatchingGroups("Master");
            if (groups != null && groups.Length > 0)
                _worldMixerGroup = groups[0];
            return _worldMixerGroup;
        }

        private static T FindComponent<T>(Transform root, string path) where T : Component
        {
            Transform node = root.Find(path);
            return node != null ? node.GetComponent<T>() : null;
        }

        private static void SetLayerRecursive(Transform node, int layer)
        {
            node.gameObject.layer = layer;
            for (int i = 0; i < node.childCount; i++)
                SetLayerRecursive(node.GetChild(i), layer);
        }

        private static int ResolveLayer(string name, int fallback)
        {
            int layer = LayerMask.NameToLayer(name);
            return layer >= 0 ? layer : fallback;
        }

        private static void SetTagSafe(GameObject obj, string tag)
        {
            try
            {
                obj.tag = tag;
            }
            catch
            {
                SurveillanceBootstrap.Log?.LogWarning($"[SecurityDrone] Tag '{tag}' was not available for {obj.name}.");
            }
        }
    }
}
