using System;
using System.Collections.Generic;
using System.Reflection;
using GameNetcodeStuff;
using Y4NGZCompany.Core.Compat;
using UnityEngine;
using Y4NGZCore.Modules.Objectives;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCompany.Facility.Stash;
using EnemyDisplayNames = Y4NGZCompany.Contracts._Shared.EnemyDisplayNames;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static class CctvTargetCache
    {
        private const float FallbackRefreshIntervalSeconds = 4f;
        private const float StalePruneIntervalSeconds = 1f;
        private const int MaxLabelCharacters = 18;
        // Renderer resolution (GetComponentsInChildren + eligibility walks) over every
        // item/enemy/player in a level costs 60-142ms in one pass, so a rebuild processes at most
        // this many roots per RefreshIfDue call and publishes only when complete.
        private const int MaxRootsPerRefreshSlice = 32;
        // A root can hold one renderer or a hundred, so the walk also stops on time.
        private const float RootSliceBudgetMs = 0.5f;
        // Classifying every item in one collector pass spikes at 55-94ms, so classification runs
        // this many items per pass; the scan itself is a copy of CctvTargetRegistry.Items.
        private const int MaxItemsPerRefreshSlice = 64;

        private static List<RendererTarget> _rendererTargets = new List<RendererTarget>(320);
        private static List<ScreenTarget> _screenTargets = new List<ScreenTarget>(180);
        private static Dictionary<int, int> _rendererIndexById = new Dictionary<int, int>(320);
        private static Dictionary<int, int> _screenIndexByRoot = new Dictionary<int, int>(180);
        private static List<RendererTarget> _stagingRendererTargets = new List<RendererTarget>(320);
        private static List<ScreenTarget> _stagingScreenTargets = new List<ScreenTarget>(180);
        private static Dictionary<int, int> _stagingRendererIndexById = new Dictionary<int, int>(320);
        private static Dictionary<int, int> _stagingScreenIndexByRoot = new Dictionary<int, int>(180);
        private static readonly List<Renderer> _scratchRenderers = new List<Renderer>(16);
        private static readonly List<Renderer> _scratchEligibleRenderers = new List<Renderer>(16);
        private static readonly List<ObjectiveMarkerInfo> _objectiveMarkers = new List<ObjectiveMarkerInfo>(32);
        private static readonly List<PendingRootWork> _pendingRoots = new List<PendingRootWork>(256);
        private static readonly List<GrabbableObject> _pendingItems = new List<GrabbableObject>(256);
        private static bool _pendingItemSnapshotTaken;
        private static int _pendingItemIndex;
        private static int _pendingRootIndex;
        private static int _pendingCollectorIndex;
        private static bool _slicedRefreshActive;
        private static bool _writeToStaging;
        private static bool _enqueueRootTargets;
        private static bool _loggedSlicedRefresh;

        private static Type _objectiveApiType;
        private static MethodInfo _getActiveMarkersMethod;
        private static bool _objectiveApiResolveAttempted;
        private static float _nextRefreshAt;
        private static float _nextStalePruneAt;
        private static int _nextSyntheticSourceId = -1;
        private static readonly Dictionary<string, int> _stableIds = new Dictionary<string, int>();

        internal enum TargetKind
        {
            Item,
            Hostile,
            Player,
            Objective,
            Device,
        }

        internal readonly struct RendererTarget
        {
            internal readonly Renderer Renderer;
            internal readonly TargetKind Kind;

            internal RendererTarget(Renderer renderer, TargetKind kind)
            {
                Renderer = renderer;
                Kind = kind;
            }
        }

        internal readonly struct ScreenTarget
        {
            internal readonly Bounds Bounds;
            internal readonly PlayerControllerB Player;
            internal readonly Transform Root;
            internal readonly TargetKind Kind;
            internal readonly long SourceId;
            internal readonly string Label;
            internal readonly bool TracksRoot;
            private readonly Vector3 _rootPositionAtCapture;
            private readonly Renderer[] _renderers;
            internal readonly bool IsArea;
            internal readonly float AreaRadius;

            internal ScreenTarget(Bounds bounds, Transform root, TargetKind kind, int sourceId, string label, bool isArea = false, float areaRadius = 1f, Renderer[] precollectedRenderers = null)
            {
                IsArea = isArea;
                AreaRadius = areaRadius;
                _renderers = precollectedRenderers != null
                    ? precollectedRenderers
                    : (root != null && !isArea ? Array.FindAll(root.GetComponentsInChildren<Renderer>(true), IsEligibleRenderer) : null);
                Bounds = bounds;
                Player = kind == TargetKind.Player && root != null ? root.GetComponent<PlayerControllerB>() : null;
                Root = root;
                Kind = kind;
                // Separate object IDs from generated location IDs, even when Unity
                // allocates negative instance IDs.
                SourceId = ((long)sourceId << 1) | (root == null || isArea ? 1L : 0L);
                Label = label;
                TracksRoot = root != null;
                _rootPositionAtCapture = root != null ? root.position : Vector3.zero;
            }

            internal Bounds ResolveCurrentBounds()
            {
                if (!TracksRoot || Root == null)
                    return Bounds;

                Bounds current = Bounds;
                bool found = false;
                if (_renderers != null)
                    foreach (Renderer renderer in _renderers)
                    {
                        if (renderer == null || !renderer.enabled || !renderer.gameObject.activeInHierarchy) continue;
                        if (!found) current = renderer.bounds;
                        else current.Encapsulate(renderer.bounds);
                        found = true;
                    }
                if (found) return current;
                current.center += Root.position - _rootPositionAtCapture;
                return current;
            }
        }

        private readonly struct PendingRootWork
        {
            internal readonly GameObject Root;
            internal readonly TargetKind Kind;
            internal readonly Vector3 FallbackPosition;
            internal readonly float FallbackRadius;
            internal readonly string Label;
            internal readonly bool TryParentForRenderers;

            internal PendingRootWork(
                GameObject root,
                TargetKind kind,
                Vector3 fallbackPosition,
                float fallbackRadius,
                string label,
                bool tryParentForRenderers)
            {
                Root = root;
                Kind = kind;
                FallbackPosition = fallbackPosition;
                FallbackRadius = fallbackRadius;
                Label = label;
                TryParentForRenderers = tryParentForRenderers;
            }
        }

        private readonly struct ObjectiveMarkerInfo
        {
            internal readonly string Label;
            internal readonly Vector3 Position;
            internal readonly float Radius;
            internal readonly bool IsComplete;
            internal readonly Component Target;
            internal readonly string Key;
            internal readonly bool IsArea;

            internal ObjectiveMarkerInfo(string label, Vector3 position, float radius, bool isComplete, Component target, string key, bool isArea)
            {
                Label = string.IsNullOrWhiteSpace(label) ? "OBJECTIVE" : label;
                Position = position;
                Radius = Mathf.Clamp(radius, 0.35f, isArea ? 30f : 5f);
                IsComplete = isComplete;
                Target = target;
                Key = key;
                IsArea = isArea;
            }
        }

        internal static IReadOnlyList<RendererTarget> RendererTargets => _rendererTargets;
        internal static IReadOnlyList<ScreenTarget> ScreenTargets => _screenTargets;

        internal static void RefreshIfDue(bool force = false)
        {
            float now = Time.unscaledTime;
            if (_slicedRefreshActive)
            {
                AdvanceSlicedRefresh();
                return;
            }

            if (!force && now < _nextRefreshAt)
            {
                PruneDestroyedTargetsIfDue(now);
                return;
            }

            _nextRefreshAt = now + FallbackRefreshIntervalSeconds;
            _nextStalePruneAt = now + StalePruneIntervalSeconds;

            // Even the first fill is sliced: a single pass costs 136-240ms at focus entry, and
            // boxes appearing a moment after focus entry are cheaper than the hitch. Consumers
            // serve the existing (possibly empty) cache meanwhile.
            BeginSlicedRefresh();
            AdvanceSlicedRefresh();
        }

        internal static void Invalidate() => _nextRefreshAt = 0f;

        internal static void Clear()
        {
            CancelSlicedRefresh();
            _rendererTargets.Clear();
            _screenTargets.Clear();
            _screenIndexByRoot.Clear();
            _objectiveMarkers.Clear();
            _rendererIndexById.Clear();
            _nextRefreshAt = 0f;
            _nextStalePruneAt = 0f;
            _nextSyntheticSourceId = -1;
            _stableIds.Clear();
        }

        // Collector order matters: CollectObjectiveMarkers fills _objectiveMarkers,
        // which the later collectors read for objective classification.
        // A collector returns true when it is finished; returning false keeps it at
        // the head of the queue so it resumes on the next pass (see CollectItemTargets).
        private static readonly Func<bool>[] SlicedCollectors =
        {
            CollectObjectiveMarkers,
            CollectSystemTargets,
            CollectEntranceTargets,
            CollectCodedDevices,
            CollectContractObjectiveTargets,
            CollectPlayerTargets,
            CollectHostileTargets,
            CollectItemTargets,
        };

        private static void BeginSlicedRefresh()
        {
            _stagingRendererTargets.Clear();
            _stagingScreenTargets.Clear();
            _stagingRendererIndexById.Clear();
            _stagingScreenIndexByRoot.Clear();
            _pendingRoots.Clear();
            _pendingRootIndex = 0;
            _pendingCollectorIndex = 0;
            ClearPendingItemScan();
            _objectiveMarkers.Clear();
            _slicedRefreshActive = true;
        }

        private static void AdvanceSlicedRefresh()
        {
            if (!_slicedRefreshActive)
                return;

            // Running every collector in one pass costs 73-78ms, so each pass runs a single
            // collector; root renderer walks start only after the last one.
            if (_pendingCollectorIndex < SlicedCollectors.Length)
            {
                // A throwing collector leaves this true so it cannot wedge the rebuild.
                bool collectorComplete = true;
                _writeToStaging = true;
                _enqueueRootTargets = true;
                try
                {
                    collectorComplete = SlicedCollectors[_pendingCollectorIndex]();
                }
                finally
                {
                    _enqueueRootTargets = false;
                    _writeToStaging = false;
                    if (collectorComplete)
                        _pendingCollectorIndex++;
                }

                if (_pendingCollectorIndex >= SlicedCollectors.Length && !_loggedSlicedRefresh)
                {
                    _loggedSlicedRefresh = true;
                    SurveillanceBootstrap.Log?.LogWarning(
                        $"[LethalCCTV.Timing] target cache rebuild is sliced: one collector per pass " +
                        $"(items at {MaxItemsPerRefreshSlice} per pass), then " +
                        $"{_pendingRoots.Count} root(s) at {MaxRootsPerRefreshSlice} per pass (#279).");
                }
                return;
            }

            _writeToStaging = true;
            try
            {
                int end = Mathf.Min(_pendingRootIndex + MaxRootsPerRefreshSlice, _pendingRoots.Count);
                long deadline = System.Diagnostics.Stopwatch.GetTimestamp() +
                    (long)(System.Diagnostics.Stopwatch.Frequency * (RootSliceBudgetMs / 1000f));
                while (_pendingRootIndex < end)
                {
                    PendingRootWork work = _pendingRoots[_pendingRootIndex++];
                    // Only live roots are queued, so a missing one despawned while it waited.
                    if (work.Root == null) continue;
                    AddRootTarget(
                        work.Root,
                        work.Kind,
                        work.FallbackPosition,
                        work.FallbackRadius,
                        work.Label,
                        work.TryParentForRenderers);
                    if (System.Diagnostics.Stopwatch.GetTimestamp() >= deadline) break;
                }
            }
            finally
            {
                _writeToStaging = false;
            }

            if (_pendingRootIndex >= _pendingRoots.Count)
                CommitSlicedRefresh();
        }

        private static void CommitSlicedRefresh()
        {
            (_rendererTargets, _stagingRendererTargets) = (_stagingRendererTargets, _rendererTargets);
            (_screenTargets, _stagingScreenTargets) = (_stagingScreenTargets, _screenTargets);
            (_rendererIndexById, _stagingRendererIndexById) = (_stagingRendererIndexById, _rendererIndexById);
            (_screenIndexByRoot, _stagingScreenIndexByRoot) = (_stagingScreenIndexByRoot, _screenIndexByRoot);

            _stagingRendererTargets.Clear();
            _stagingScreenTargets.Clear();
            _stagingRendererIndexById.Clear();
            _stagingScreenIndexByRoot.Clear();
            _pendingRoots.Clear();
            _pendingRootIndex = 0;
            _pendingCollectorIndex = 0;
            ClearPendingItemScan();
            _slicedRefreshActive = false;
        }

        private static void CancelSlicedRefresh()
        {
            _stagingRendererTargets.Clear();
            _stagingScreenTargets.Clear();
            _stagingRendererIndexById.Clear();
            _stagingScreenIndexByRoot.Clear();
            _pendingRoots.Clear();
            _pendingRootIndex = 0;
            _pendingCollectorIndex = 0;
            ClearPendingItemScan();
            _slicedRefreshActive = false;
            _writeToStaging = false;
            _enqueueRootTargets = false;
        }

        // The snapshot keeps managed references to every grabbable in the level, so it
        // is released as soon as the rebuild that took it is done.
        private static void ClearPendingItemScan()
        {
            _pendingItems.Clear();
            _pendingItemSnapshotTaken = false;
            _pendingItemIndex = 0;
        }

        private static bool CollectSystemTargets()
        {
            MainframeSupport mainframe = MainframeSupport.Active;
            if (mainframe != null && mainframe.IsPhysicalMainframe)
                AddRootTarget(mainframe.gameObject, TargetKind.Objective, mainframe.transform.position, 1.0f,
                    "Mainframe");
            AddStashTargets();
            TryAddApparatusTargets();
            TryAddRadarBoosterTargets();
            return true;
        }

        private static bool CollectEntranceTargets()
        {
            CctvTargetRegistry.Entrances.Prune();
            for (int i = 0; i < CctvTargetRegistry.Entrances.Count; i++)
            {
                EntranceTeleport entrance = CctvTargetRegistry.Entrances[i];
                if (!entrance.gameObject.activeInHierarchy) continue;
                if (entrance.entranceId == 0 && !ShowMainEntranceTrackingBox())
                    continue;
                if (entrance.entranceId != 0 && !ShowFireExitTrackingBoxes())
                    continue;
                Vector3 position = entrance.entrancePoint != null ? entrance.entrancePoint.position : entrance.transform.position;
                AddRootTarget(
                    entrance.gameObject,
                    TargetKind.Objective,
                    position,
                    entrance.entranceId == 0 ? 1.25f : 0.95f,
                    entrance.entranceId == 0 ? "MAIN ENTRANCE" : "FIRE EXIT");
            }

            return true;
        }

        private static bool CollectCodedDevices()
        {
            CctvTargetRegistry.Devices.Prune();
            for (int i = 0; i < CctvTargetRegistry.Devices.Count; i++)
            {
                TerminalAccessibleObject device = CctvTargetRegistry.Devices[i];
                if (!device.gameObject.activeInHierarchy) continue;
                if (CctvDeviceCommands.TryDescribe(device, out string label))
                    AddRootTarget(device.gameObject, TargetKind.Device, device.transform.position, 0.6f, label);
            }
            return true;
        }

        private static bool CollectContractObjectiveTargets()
        {
            for (int i = 0; i < _objectiveMarkers.Count; i++)
            {
                ObjectiveMarkerInfo marker = _objectiveMarkers[i];
                if (marker.IsComplete) continue;
                if (!ShowApparatusTrackingBox() && IsApparatusMarker(marker))
                    continue;

                if (marker.IsArea)
                {
                    AddBoundsTarget(new Bounds(marker.Position, Vector3.one * 0.15f), TargetKind.Objective,
                        marker.Label, marker.Key, true, marker.Radius, marker.Target != null ? marker.Target.transform : null);
                }
                else if (marker.Target != null)
                {
                    AddRootTarget(
                        marker.Target.gameObject,
                        TargetKind.Objective,
                        marker.Position,
                        marker.Radius,
                        marker.Label,
                        tryParentForRenderers: false);
                }
                else
                {
                    AddBoundsTarget(
                        new Bounds(marker.Position, Vector3.one * Mathf.Max(0.7f, marker.Radius * 2f)),
                        TargetKind.Objective,
                        marker.Label, marker.Key);
                }
            }

            return true;
        }

        private static bool CollectPlayerTargets()
        {
            // No round, no players: allPlayerScripts is the authoritative roster whenever
            // StartOfRound exists, so there is no scene-scan fallback.
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null)
                return true;

            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = players[i];
                if (player == null || player.isPlayerDead) continue;
                if (!player.isPlayerControlled && !player.isHostPlayerObject) continue;
                if (player.gameObject == null || !player.gameObject.activeInHierarchy) continue;
                string label = !string.IsNullOrWhiteSpace(player.playerUsername) ? player.playerUsername : "PLAYER";
                AddScreenRootTarget(player.transform, default, TargetKind.Player, label, "PLAYER", Array.Empty<Renderer>());
                AddRendererTarget(player.thisPlayerModel, TargetKind.Player);
                AddRendererTarget(player.thisPlayerModelLOD1, TargetKind.Player);
                AddRendererTarget(player.thisPlayerModelLOD2, TargetKind.Player);
            }

            return true;
        }

        private static bool CollectHostileTargets()
        {
            List<EnemyAI> spawnedEnemies = RoundManager.Instance?.SpawnedEnemies;
            if (spawnedEnemies != null && spawnedEnemies.Count > 0)
            {
                for (int i = 0; i < spawnedEnemies.Count; i++)
                    AddHostileTarget(spawnedEnemies[i]);
                return true;
            }

            CctvTargetRegistry.Enemies.Prune();
            for (int i = 0; i < CctvTargetRegistry.Enemies.Count; i++)
                AddHostileTarget(CctvTargetRegistry.Enemies[i]);
            return true;
        }

        private static void AddHostileTarget(EnemyAI enemy)
        {
            if (enemy == null || enemy.isEnemyDead) return;
            if (enemy.isInsidePlayerShip || enemy.isOutside) return;
            if (enemy.gameObject == null || !enemy.gameObject.activeInHierarchy) return;
            TargetKind kind = IsObjectiveTarget(enemy, enemy.transform.position) ? TargetKind.Objective : TargetKind.Hostile;
            string label = EnemyDisplayNames.Resolve(enemy.enemyType != null ? enemy.enemyType.enemyName : null);
            if (label.Length == 0)
                label = enemy.GetType().Name;
            AddRootTarget(enemy.gameObject, kind, enemy.transform.position + Vector3.up, 1.0f, label);
        }

        // Sliced in two stages: one pass copies the registry snapshot and stops,
        // then later passes classify MaxItemsPerRefreshSlice entries each. The
        // snapshot ages by at most (count / MaxItemsPerRefreshSlice) passes, which
        // is the same order of staleness the one-collector-per-pass rebuild and the
        // MaxRootsPerRefreshSlice renderer walks already accept; results converge to
        // the same set at commit, and the 1s stale prune still drops dead targets.
        private static bool CollectItemTargets()
        {
            if (!_pendingItemSnapshotTaken)
            {
                _pendingItemSnapshotTaken = true;
                CctvTargetRegistry.Items.CopyActiveTo(_pendingItems);
                _pendingItemIndex = 0;
                if (_pendingItems.Count > 0)
                    return false;
            }

            int end = Mathf.Min(_pendingItemIndex + MaxItemsPerRefreshSlice, _pendingItems.Count);
            for (; _pendingItemIndex < end; _pendingItemIndex++)
            {
                GrabbableObject item = _pendingItems[_pendingItemIndex];
                // Items can be picked up, sold or destroyed between the snapshot and
                // the pass that classifies them, so re-check the Unity object here.
                if (item == null || item.gameObject == null) continue;
                if (item.isHeldByEnemy) continue;
                if (item.itemProperties == null) continue;
                if (item.isInShipRoom || item.isInElevator) continue;
                if (!item.isInFactory && !item.isHeld && !item.gameObject.activeInHierarchy) continue;

                bool isApparatus = item is LungProp;
                if (isApparatus && !ShowApparatusTrackingBox())
                    continue;
                bool objective = isApparatus
                    || IsObjectiveTarget(item, item.transform.position)
                    || IsRadarSystem(item.gameObject, item.GetType());
                TargetKind kind = objective ? TargetKind.Objective : TargetKind.Item;
                string label = item.itemProperties != null && !string.IsNullOrWhiteSpace(item.itemProperties.itemName)
                    ? item.itemProperties.itemName
                    : item.gameObject.name;
                AddRootTarget(item.gameObject, kind, item.transform.position, 0.45f, isApparatus ? "APPARATUS" : label);
            }

            if (_pendingItemIndex < _pendingItems.Count)
                return false;

            ClearPendingItemScan();
            return true;
        }

        private static void AddStashTargets()
        {
            CctvTargetRegistry.Stashes.Prune();
            for (int i = 0; i < CctvTargetRegistry.Stashes.Count; i++)
            {
                CompanyStashController stash = CctvTargetRegistry.Stashes[i];
                if (!stash.gameObject.activeInHierarchy) continue;
                AddRootTarget(
                    stash.gameObject,
                    TargetKind.Objective,
                    stash.transform.position,
                    1.0f,
                    stash.ResolveCctvOverlayLabel());
            }
        }

        private static void TryAddApparatusTargets()
        {
            if (!ShowApparatusTrackingBox())
                return;

            CctvTargetRegistry.Items.Prune();
            for (int i = 0; i < CctvTargetRegistry.Items.Count; i++)
            {
                if (!(CctvTargetRegistry.Items[i] is LungProp apparatus))
                    continue;
                if (!apparatus.gameObject.activeInHierarchy)
                    continue;
                if (apparatus.isInShipRoom || apparatus.isInElevator)
                    continue;

                AddRootTarget(
                    apparatus.gameObject,
                    TargetKind.Objective,
                    apparatus.transform.position,
                    0.85f,
                    "APPARATUS",
                    tryParentForRenderers: false);
            }
        }

        private static bool ShowMainEntranceTrackingBox()
        {
            return SurveillanceBootstrap.Config?.ShowMainEntranceTrackingBox?.Value ?? true;
        }

        private static bool ShowFireExitTrackingBoxes()
        {
            return SurveillanceBootstrap.Config?.ShowFireExitTrackingBoxes?.Value ?? true;
        }

        private static bool ShowApparatusTrackingBox()
        {
            return SurveillanceBootstrap.Config?.ShowApparatusTrackingBox?.Value ?? true;
        }

        private static bool IsApparatus(Component component)
        {
            if (component == null)
                return false;
            return component is LungProp
                || component.GetComponentInParent<LungProp>() != null
                || component.GetComponentInChildren<LungProp>(includeInactive: true) != null;
        }

        private static bool IsApparatusMarker(ObjectiveMarkerInfo marker)
        {
            return IsApparatus(marker.Target)
                || (!string.IsNullOrWhiteSpace(marker.Label)
                    && marker.Label.IndexOf("apparatus", StringComparison.OrdinalIgnoreCase) >= 0);
        }

        private static void TryAddRadarBoosterTargets()
        {
            CctvTargetRegistry.Items.Prune();
            for (int i = 0; i < CctvTargetRegistry.Items.Count; i++)
            {
                if (!(CctvTargetRegistry.Items[i] is RadarBoosterItem booster))
                    continue;
                if (!booster.gameObject.activeInHierarchy) continue;
                AddRootTarget(booster.gameObject, TargetKind.Objective, booster.transform.position, 0.9f, "RADAR");
            }
        }

        private static List<RendererTarget> BuildRendererTargets => _writeToStaging ? _stagingRendererTargets : _rendererTargets;
        private static List<ScreenTarget> BuildScreenTargets => _writeToStaging ? _stagingScreenTargets : _screenTargets;
        private static Dictionary<int, int> BuildRendererIndexById => _writeToStaging ? _stagingRendererIndexById : _rendererIndexById;
        private static Dictionary<int, int> BuildScreenIndexByRoot => _writeToStaging ? _stagingScreenIndexByRoot : _screenIndexByRoot;

        private static void AddRootTarget(
            GameObject root,
            TargetKind kind,
            Vector3 fallbackPosition,
            float fallbackRadius,
            string label = null,
            bool tryParentForRenderers = false)
        {
            if (_enqueueRootTargets && root != null)
            {
                _pendingRoots.Add(new PendingRootWork(
                    root, kind, fallbackPosition, fallbackRadius, label, tryParentForRenderers));
                return;
            }

            if (root == null)
            {
                AddBoundsTarget(new Bounds(fallbackPosition, Vector3.one * Mathf.Max(0.4f, fallbackRadius * 2f)), kind, label);
                return;
            }

            int rendererCount = AddRenderersAndResolveBounds(root, kind, out Bounds bounds, out Transform boundsRoot);
            if (rendererCount == 0 && tryParentForRenderers && root.transform != null && root.transform.parent != null)
                rendererCount = AddRenderersAndResolveBounds(root.transform.parent.gameObject, kind, out bounds, out boundsRoot);

            Transform screenRoot = rendererCount > 0 && boundsRoot != null ? boundsRoot : root.transform;
            Bounds screenBounds = rendererCount > 0
                ? bounds
                : new Bounds(fallbackPosition, Vector3.one * Mathf.Max(0.4f, fallbackRadius * 2f));
            Renderer[] collectedRenderers = rendererCount > 0 ? _scratchEligibleRenderers.ToArray() : Array.Empty<Renderer>();
            AddScreenRootTarget(screenRoot, screenBounds, kind, label, root.name, collectedRenderers);
        }

        private static int AddRenderersAndResolveBounds(GameObject root, TargetKind kind, out Bounds bounds, out Transform boundsRoot)
        {
            bounds = default;
            boundsRoot = root != null ? root.transform : null;
            bool hasBounds = false;
            int added = 0;
            _scratchEligibleRenderers.Clear();
            if (root == null) return 0;

            _scratchRenderers.Clear();
            root.GetComponentsInChildren(includeInactive: true, _scratchRenderers);
            for (int i = 0; i < _scratchRenderers.Count; i++)
            {
                Renderer renderer = _scratchRenderers[i];
                if (!IsEligibleRenderer(renderer)) continue;
                _scratchEligibleRenderers.Add(renderer);
                AddRendererTarget(renderer, kind);
                if (!hasBounds)
                {
                    bounds = renderer.bounds;
                    hasBounds = true;
                }
                else
                {
                    bounds.Encapsulate(renderer.bounds);
                }
                added++;
            }
            return added;
        }

        private static void AddRendererTarget(Renderer renderer, TargetKind kind)
        {
            if (renderer == null) return;
            List<RendererTarget> targets = BuildRendererTargets;
            Dictionary<int, int> indexById = BuildRendererIndexById;
            int id = renderer.GetInstanceID();
            if (indexById.TryGetValue(id, out int existingIndex))
            {
                RendererTarget target = targets[existingIndex];
                if (Priority(kind) > Priority(target.Kind))
                    targets[existingIndex] = new RendererTarget(renderer, kind);
                return;
            }

            indexById[id] = targets.Count;
            targets.Add(new RendererTarget(renderer, kind));
        }

        private static void AddScreenRootTarget(Transform root, Bounds bounds, TargetKind kind, string label, string fallbackName, Renderer[] precollectedRenderers = null)
        {
            List<ScreenTarget> targets = BuildScreenTargets;
            Dictionary<int, int> indexByRoot = BuildScreenIndexByRoot;
            int id = root != null ? root.gameObject.GetInstanceID() : _nextSyntheticSourceId--;
            string normalized = NormalizeLabel(label, fallbackName, kind);
            if (indexByRoot.TryGetValue(id, out int existingIndex))
            {
                ScreenTarget existing = targets[existingIndex];
                // The highest-priority producer owns the label AND tight geometry.
                if (Priority(kind) > Priority(existing.Kind))
                    targets[existingIndex] = new ScreenTarget(bounds, root, kind, id, normalized, precollectedRenderers: precollectedRenderers);
                return;
            }

            indexByRoot[id] = targets.Count;
            targets.Add(new ScreenTarget(bounds, root, kind, id, normalized, precollectedRenderers: precollectedRenderers));
        }

        private static void AddBoundsTarget(Bounds bounds, TargetKind kind, string label = null,
            string key = null, bool isArea = false, float radius = 1f, Transform root = null)
        {
            key = key ?? (label + ":" + bounds.center.ToString("F2"));
            if (!_stableIds.TryGetValue(key, out int id))
                _stableIds[key] = id = _nextSyntheticSourceId--;
            BuildScreenTargets.Add(new ScreenTarget(bounds, root, kind, id, NormalizeLabel(label, null, kind), isArea, radius));
        }

        private static bool CollectObjectiveMarkers()
        {
            if (!TryResolveObjectiveApi()) return true;

            try
            {
                object result = _getActiveMarkersMethod.Invoke(null, null);
                if (!(result is System.Collections.IEnumerable enumerable)) return true;

                foreach (object marker in enumerable)
                {
                    if (marker == null) continue;
                    bool complete = ReadMemberBool(marker, "IsComplete", false);
                    Vector3 position = ReadMemberVector3(marker, "Position", Vector3.zero);
                    if (float.IsNaN(position.x) || float.IsNaN(position.y) || float.IsNaN(position.z)) continue;

                    _objectiveMarkers.Add(new ObjectiveMarkerInfo(
                        ReadMemberString(marker, "Label", "OBJECTIVE"),
                        position,
                        ReadMemberFloat(marker, "Radius", 1.0f),
                        complete,
                        marker is ISpatialObjectiveMarker pose ? pose.Target as Component : ReadMemberComponent(marker, "Target"),
                        marker is ISpatialObjectiveMarker spatial ? spatial.Key : ReadMemberString(marker, "Key", null),
                        marker is ISpatialObjectiveMarker geometry && geometry.IsArea));
                }
            }
            catch (Exception ex)
            {
                if (Y4NGZCore.Diagnostics.LogGate.Once("LethalCCTV.TargetCache.objectiveMarkers", Y4NGZCore.Diagnostics.LogScope.Round))
                {
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] CCTV target cache could not read the Contracted objective markers; objective markers are missing from the CCTV target list this round; check that Contracted matches this LethalCCTV version.");
                    SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] CCTV target cache marker read failed: {ex}");
                }
            }

            return true;
        }

        private static bool TryResolveObjectiveApi()
        {
            if (_getActiveMarkersMethod != null)
                return true;

            // One attempt, memoized: Contracted is a soft BepInEx dependency of this
            // plugin, so its absence is already final here. Re-probing on a timer would cost a
            // Mono assembly-load probe every retry on a standalone install.
            if (_objectiveApiResolveAttempted)
                return false;
            _objectiveApiResolveAttempted = true;

            _objectiveApiType = CompanyAssemblyBridge.ResolveContractedType("Y4NGZCompany.Contracts._Shared.MoonContractObjectiveMarkerApi");
            _getActiveMarkersMethod = _objectiveApiType?.GetMethod("GetActiveMarkers", BindingFlags.Public | BindingFlags.Static);
            return _getActiveMarkersMethod != null;
        }

        private static bool IsObjectiveTarget(Component component, Vector3 position)
        {
            if (component == null) return IsNearObjectiveMarker(position);
            for (int i = 0; i < _objectiveMarkers.Count; i++)
            {
                ObjectiveMarkerInfo marker = _objectiveMarkers[i];
                if (marker.IsComplete) continue;
                if (marker.Target != null)
                {
                    if (ReferenceEquals(marker.Target, component)) return true;
                    if (component.transform != null && marker.Target.transform != null)
                    {
                        if (component.transform.IsChildOf(marker.Target.transform) || marker.Target.transform.IsChildOf(component.transform))
                            return true;
                    }
                }

                if (marker.Target != null || marker.IsArea) continue;
                float radius = Mathf.Max(marker.Radius, 0.8f) + 1.0f;
                if ((position - marker.Position).sqrMagnitude <= radius * radius)
                    return true;
            }
            return false;
        }

        private static bool IsNearObjectiveMarker(Vector3 position)
        {
            for (int i = 0; i < _objectiveMarkers.Count; i++)
            {
                ObjectiveMarkerInfo marker = _objectiveMarkers[i];
                if (marker.IsComplete) continue;
                if (marker.Target != null || marker.IsArea) continue;
                float radius = Mathf.Max(marker.Radius, 0.8f) + 1.0f;
                if ((position - marker.Position).sqrMagnitude <= radius * radius)
                    return true;
            }
            return false;
        }

        private static void PruneDestroyedTargetsIfDue(float now)
        {
            if (now < _nextStalePruneAt)
                return;

            _nextStalePruneAt = now + StalePruneIntervalSeconds;
            bool rendererIndexChanged = false;
            for (int i = _rendererTargets.Count - 1; i >= 0; i--)
            {
                if (_rendererTargets[i].Renderer != null)
                    continue;
                _rendererTargets.RemoveAt(i);
                rendererIndexChanged = true;
            }

            if (rendererIndexChanged)
            {
                _rendererIndexById.Clear();
                for (int i = 0; i < _rendererTargets.Count; i++)
                {
                    Renderer renderer = _rendererTargets[i].Renderer;
                    if (renderer != null)
                        _rendererIndexById[renderer.GetInstanceID()] = i;
                }
            }

            bool screenIndexChanged = false;
            for (int i = _screenTargets.Count - 1; i >= 0; i--)
            {
                ScreenTarget target = _screenTargets[i];
                if (!target.TracksRoot || target.Root != null)
                    continue;
                _screenTargets.RemoveAt(i);
                screenIndexChanged = true;
            }

            if (screenIndexChanged)
            {
                _screenIndexByRoot.Clear();
                for (int i = 0; i < _screenTargets.Count; i++)
                {
                    ScreenTarget target = _screenTargets[i];
                    if (target.TracksRoot && target.Root != null)
                        _screenIndexByRoot[target.Root.gameObject.GetInstanceID()] = i;
                }
            }
        }

        private static bool IsEligibleRenderer(Renderer renderer)
        {
            if (renderer == null || !renderer.enabled) return false;
            if (renderer is ParticleSystemRenderer) return false;
            if (renderer is LineRenderer) return false;
            if (renderer.gameObject == null) return false;
            string name = renderer.gameObject.name ?? string.Empty;
            if (name.StartsWith("LethalCCTVCamera_", StringComparison.OrdinalIgnoreCase)) return false;
            if (name.StartsWith("LethalCCTV_", StringComparison.OrdinalIgnoreCase)) return false;
            if (renderer.GetComponentInParent<Canvas>() != null) return false;

            if (renderer is SkinnedMeshRenderer skinned)
                return skinned.sharedMesh != null;

            if (renderer is MeshRenderer)
            {
                MeshFilter filter = renderer.GetComponent<MeshFilter>();
                return filter != null && filter.sharedMesh != null;
            }

            return false;
        }

        private static bool IsRadarSystem(GameObject root, Type type)
        {
            string typeName = type != null ? type.Name : string.Empty;
            string objectName = root != null ? root.name : string.Empty;
            return Contains(typeName, "Radar") || Contains(objectName, "Radar");
        }

        private static string NormalizeLabel(string label, string fallbackName, TargetKind kind)
        {
            string value = !string.IsNullOrWhiteSpace(label) ? label : fallbackName;
            if (string.IsNullOrWhiteSpace(value))
            {
                switch (kind)
                {
                    case TargetKind.Objective: value = "OBJECTIVE"; break;
                    case TargetKind.Player: value = "PLAYER"; break;
                    case TargetKind.Hostile: value = "HOSTILE"; break;
                    default: value = "ITEM"; break;
                }
            }

            value = value.Replace("(Clone)", string.Empty)
                .Replace("_", " ")
                .Replace("-", " ")
                .Trim();
            value = CollapseSpaces(value).ToUpperInvariant();
            if (value.Length > MaxLabelCharacters)
                value = value.Substring(0, MaxLabelCharacters);
            return value;
        }

        private static string CollapseSpaces(string text)
        {
            if (string.IsNullOrEmpty(text)) return string.Empty;
            System.Text.StringBuilder builder = null;
            bool wasSpace = false;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                bool isSpace = char.IsWhiteSpace(c);
                if (isSpace && wasSpace) continue;
                wasSpace = isSpace;
                if (builder != null)
                    builder.Append(isSpace ? ' ' : c);
                else if (isSpace && c != ' ')
                {
                    builder = new System.Text.StringBuilder(text.Length);
                    builder.Append(text, 0, i);
                    builder.Append(' ');
                }
            }
            return builder != null ? builder.ToString() : text;
        }

        private static int Priority(TargetKind kind)
        {
            switch (kind)
            {
                case TargetKind.Objective: return 4;
                case TargetKind.Player: return 3;
                case TargetKind.Hostile: return 2;
                default: return 1;
            }
        }

        private static bool Contains(string text, string needle)
        {
            return !string.IsNullOrEmpty(text)
                   && text.IndexOf(needle, StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static string ReadMemberString(object target, string name, string fallback)
        {
            return ReadMember(target, name, fallback);
        }

        private static float ReadMemberFloat(object target, string name, float fallback)
        {
            return ReadMember(target, name, fallback);
        }

        private static bool ReadMemberBool(object target, string name, bool fallback)
        {
            return ReadMember(target, name, fallback);
        }

        private static Vector3 ReadMemberVector3(object target, string name, Vector3 fallback)
        {
            return ReadMember(target, name, fallback);
        }

        private static Component ReadMemberComponent(object target, string name)
        {
            return ReadMember<Component>(target, name, null);
        }

        private static T ReadMember<T>(object target, string name, T fallback)
        {
            if (target == null)
                return fallback;

            try
            {
                Type type = target.GetType();
                PropertyInfo property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                object value = property != null
                    ? property.GetValue(target)
                    : type.GetField(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target);

                if (value == null)
                    return fallback;
                if (value is T typed)
                    return typed;

                return (T)Convert.ChangeType(value, typeof(T));
            }
            catch
            {
                return fallback;
            }
        }
    }
}
