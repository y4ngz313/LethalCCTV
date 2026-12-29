using System.Collections;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.ShipSystems.Surveillance;
namespace Y4NGZCompany.Facility.Security
{
    // Locates the vanilla red light-bar art that ships above interior fire
    // exits so alarm fixtures can wear it instead of the bundled siren box.
    // The bar is prefab art baked into the interior dungeon assets (no game
    // code references it), so the only reliable handle is a scene scan near
    // an inside fire exit after generation. Every surviving candidate is
    // logged (FIREEXIT_LIGHTBAR_SCAN) so a wrong heuristic pick can be
    // corrected from a single round's log.
    internal static class FireExitLightBarLocator
    {
        private const float ScanRadiusM = 8f;
        private const float MinHeightAboveExitM = 1.2f;
        private const float MaxHeightAboveExitM = 5f;
        // Relaxed second pass. The strict band above assumes the inside
        // teleport pad sits on the floor directly under the bar; interiors
        // that park the pad off to one side (or a step below/above the door)
        // push every renderer out of the band and the strict pass evaluates
        // literally nothing. Retrying wider is cheaper than falling back.
        private const float RelaxedScanRadiusM = 20f;
        private const float RelaxedMinHeightAboveExitM = 0.4f;
        private const float RelaxedMaxHeightAboveExitM = 6.5f;
        private const float MaxTemplateVolumeM3 = 1.25f;
        private const int MinAcceptScore = 4;
        private const int MaxScanLogLines = 40;
        private const string TemplateCacheHolderName = "LGU_CCTV_LightBarTemplateCache";
        // Vanilla fire-exit door art. Every interior that spawns a fire exit
        // — vanilla Factory included — instantiates the stock
        // `AlleyExitDoorContainer` prop, whose `Light` child IS the red bar
        // this locator wants. Anchoring on that name finds it without
        // depending on where the paired EntranceTeleport pad happens to sit,
        // which is what the proximity scan gets wrong on vanilla layouts.
        private const string VanillaDoorContainerToken = "alleyexitdoorcontainer";
        private const string VanillaLightChildToken = "light";
        private const string DungeonRootToken = "levelgenerationroot";

        private static GameObject _template;
        private static GameObject _templateCacheHolder;
        private static GameObject _cachedTemplate;
        private static bool _cachedTemplateIsProcedural;
        private static bool _cachedTemplateFromStockName;
        private static string _cachedTemplateInteriorName;
        private static bool _searched;
        // #1498 B5 - the narrowed stock scan's renderer buffer; cleared after every scan so it
        // holds no scene references between generations.
        private static readonly List<MeshRenderer> DungeonRenderers = new List<MeshRenderer>();
        // Every renderer under a loaded scene's root objects, inactive included. Held from the
        // prescan to the end of the lookup, so its passes share one collect. Walking the roots
        // costs a few ms; one FindObjectsOfType call measured 60 ms, because it visits every loaded object.
        private static readonly List<MeshRenderer> SceneRenderers = new List<MeshRenderer>();
        private static readonly List<MeshRenderer> RootRenderers = new List<MeshRenderer>();
        private static bool _sceneRenderersCollected;
        private const string SourceRoundCache = "source=round-cache";
        private const string SourceCrossRoundCache = "source=cross-round-scene-cache";
        private const string SourceStockProp = "source=vanilla-fireexit-prop";
        private const string SourceScan = "source=scan";
        private const string SourceFallback = "source=fallback";

        /// <summary>#1498 B5 - what the last <see cref="TryGetTemplate"/> served, for the alarm
        /// spawner's <c>InteriorAlarmSpawner.Spawn.Template</c> receipt. A constant string, so
        /// reading it allocates nothing.</summary>
        internal static string LastTemplateSource { get; private set; } = SourceFallback;

        /// <summary>#1478 K3 — the dungeon-generation boundary: SpawnForRegisteredCameras calls it
        /// once per generation, and the lookup result, fallback included, then serves every
        /// fixture of that generation, so the whole-scene renderer scans run at most once.</summary>
        /// <remarks>#1498 — the persistent clone and its provenance survive this boundary.
        /// Only stock art or a matching interior can bypass the next generation's scan.</remarks>
        internal static void ResetRound()
        {
            _template = null;
            _searched = false;
            _stockPrescanDone = false;
            _stockPrescanResult = null;
            _stockPrescanScanned = 0;
            DungeonRenderers.Clear();
            ReleaseSceneRenderers();
        }

        private static void ReleaseSceneRenderers()
        {
            _sceneRenderersCollected = false;
            SceneRenderers.Clear();
            RootRenderers.Clear();
        }

        private static List<GameObject> LoadedSceneRoots()
        {
            var roots = new List<GameObject>();
            for (int i = 0; i < SceneManager.sceneCount; i++)
            {
                Scene scene = SceneManager.GetSceneAt(i);
                if (scene.isLoaded)
                    roots.AddRange(scene.GetRootGameObjects());
            }
            return roots;
        }

        private static void CollectRoot(GameObject root)
        {
            if (root == null) return;
            root.GetComponentsInChildren(includeInactive: true, RootRenderers);
            SceneRenderers.AddRange(RootRenderers);
            RootRenderers.Clear();
        }

        /// <summary>The scene's renderers: the prescan's collect, or one made now.</summary>
        private static List<MeshRenderer> CollectedSceneRenderers()
        {
            if (_sceneRenderersCollected)
                return SceneRenderers;
            SceneRenderers.Clear();
            List<GameObject> roots = LoadedSceneRoots();
            for (int i = 0; i < roots.Count; i++)
                CollectRoot(roots[i]);
            _sceneRenderersCollected = true;
            return SceneRenderers;
        }

        /// <summary>
        /// #1478 K3 — counts the inside (exit-side) teleports in CctvTargetRegistry.Entrances,
        /// which the EntranceTeleport.Awake and NetworkObject spawn patches keep live, so a poll
        /// allocates nothing. With <paramref name="allowSceneScan"/> a registry miss is confirmed
        /// by one scene scan whose teleports are registered, covering any a hook missed.
        /// </summary>
        internal static bool HasAnyInsideTeleport(bool allowSceneScan, out int totalCount, out int insideCount)
        {
            CountRegisteredTeleports(out totalCount, out insideCount);
            if (insideCount > 0 || !allowSceneScan)
                return insideCount > 0;

            EntranceTeleport[] teleports = Object.FindObjectsOfType<EntranceTeleport>(includeInactive: true);
            for (int i = 0; i < teleports.Length; i++)
                CctvTargetRegistry.Entrances.Add(teleports[i]);
            CountRegisteredTeleports(out totalCount, out insideCount);
            return insideCount > 0;
        }

        private static void CountRegisteredTeleports(out int totalCount, out int insideCount)
        {
            CctvTargetRegistry.RegistrySet<EntranceTeleport> entrances = CctvTargetRegistry.Entrances;
            entrances.Prune();
            totalCount = entrances.Count;
            insideCount = 0;
            for (int i = 0; i < entrances.Count; i++)
            {
                if (!entrances[i].isEntranceToBuilding)
                    insideCount++;
            }
        }

        internal static GameObject TryGetTemplate()
        {
            if (_searched)
            {
                LastTemplateSource = SourceRoundCache;
                return _template;
            }
            _searched = true;
            try
            {
                _template = FindTemplate();
            }
            finally
            {
                ReleaseSceneRenderers();
            }
            return _template;
        }

        // #1498 B7 - Playtest 6 measured the cold stock scan at 15.81 ms for 10421 renderers (every
        // renderer's native name is read) inside one coroutine step. The spawner now runs the
        // scan through PrescanStockLightBar, a few hundred renderers per slice, and FindTemplate
        // consumes its finished result. The synchronous callers (BuildClone without a prescan,
        // tests) still get the one-call scan.
        private static bool _stockPrescanDone;
        private static GameObject _stockPrescanResult;
        private static int _stockPrescanScanned;
        private static bool _cloneWarmed;

        /// <summary>True once <see cref="WarmCloneAndFrame"/> has run in this process; the clone
        /// path is JIT-compiled and its first use no longer costs a hitch.</summary>
        internal static bool CloneWarmed => _cloneWarmed;

        /// <summary>
        /// Runs the stock-lamp scan across frames: one native collect of the dungeon's
        /// renderers, then name checks until <paramref name="sliceBudgetMs"/> is spent per
        /// frame. Without a hit there it goes on through the loaded scenes, root by root, and
        /// keeps those renderers for the proximity pass. Yields between slices; the caller advances it once per frame. Does nothing when
        /// the template is already known or served from the cross-round cache.
        /// </summary>
        internal static IEnumerator PrescanStockLightBar(double sliceBudgetMs)
        {
            if (_searched || CanServeFromSceneCache(out _))
                yield break;
            Transform dungeonRoot = ResolveDungeonRoot();
            if (dungeonRoot == null)
                yield break;

            DungeonRenderers.Clear();
            long childStartedAt = CctvChildTiming.Start();
            dungeonRoot.GetComponentsInChildren(includeInactive: true, DungeonRenderers);
            int total = DungeonRenderers.Count;
            CctvChildTiming.Record("FireExitLightBarLocator.Template.StockScan.Collect", childStartedAt, total);
            yield return null;

            long sliceTicks = (long)(sliceBudgetMs * System.Diagnostics.Stopwatch.Frequency / 1000.0);
            var scan = new StockScan();
            int slices = 0;
            while (true)
            {
                childStartedAt = CctvChildTiming.Start();
                long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + sliceTicks;
                bool done = scan.Step(DungeonRenderers, deadline);
                slices++;
                CctvChildTiming.Record("FireExitLightBarLocator.Template.StockScan.Slice", childStartedAt, scan.Cursor);
                if (done)
                    break;
                yield return null;
            }

            DungeonRenderers.Clear();
            if (scan.Best == null)
            {
                yield return null;
                SceneRenderers.Clear();
                List<GameObject> roots = LoadedSceneRoots();
                scan = new StockScan();
                int nextRoot = 0;
                while (true)
                {
                    childStartedAt = CctvChildTiming.Start();
                    long deadline = System.Diagnostics.Stopwatch.GetTimestamp() + sliceTicks;
                    bool visited = scan.Step(SceneRenderers, deadline);
                    while (visited && nextRoot < roots.Count && System.Diagnostics.Stopwatch.GetTimestamp() < deadline)
                    {
                        CollectRoot(roots[nextRoot++]);
                        visited = scan.Step(SceneRenderers, deadline);
                    }
                    CctvChildTiming.Record("FireExitLightBarLocator.Template.SceneScan.Slice", childStartedAt, scan.Cursor);
                    if (visited && nextRoot >= roots.Count)
                        break;
                    yield return null;
                }
                _sceneRenderersCollected = true;
                total += SceneRenderers.Count;
            }

            _stockPrescanResult = scan.Best;
            _stockPrescanScanned = total;
            _stockPrescanDone = true;
        }

        /// <summary>
        /// One frame that pays the first clone's one-time cost (instantiate, component strip,
        /// material instancing, bar frame) on a throwaway clone, so the first camera tile that
        /// mounts a bar measures like the later ones (Playtest 6: 18.62 ms against ~1 ms).
        /// The clone and its material instances are destroyed here.
        /// </summary>
        internal static void WarmCloneAndFrame()
        {
            if (_cloneWarmed)
                return;
            _cloneWarmed = true;

            long childStartedAt = CctvChildTiming.Start();
            GameObject clone = BuildClone();
            childStartedAt = CctvChildTiming.Record("FireExitLightBarLocator.Warm.Clone", childStartedAt);
            TryComputeBarFrame(out _, out _, out _, out _);
            CctvChildTiming.Record("FireExitLightBarLocator.Warm.Frame", childStartedAt);
            if (clone == null)
                return;
            // BuildClone returns it active; nothing may render it before the end-of-frame destroy.
            clone.SetActive(false);

            // BuildClone instanced every material; they belong to this throwaway clone.
            MeshRenderer[] renderers = clone.GetComponentsInChildren<MeshRenderer>(includeInactive: true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Material[] materials = renderers[i] != null ? renderers[i].sharedMaterials : null;
                if (materials == null) continue;
                for (int m = 0; m < materials.Length; m++)
                {
                    if (materials[m] != null)
                        Object.Destroy(materials[m]);
                }
            }
            Object.Destroy(clone);
        }

        // Clone carries only render geometry: scripts, colliders, and lights
        // are stripped (InteriorAlarmFixture adds its own light/audio), and
        // materials are instanced so the alarm's emissive pulse can never
        // touch the shared vanilla material used by the real fire exits.
        internal const string AlarmInstanceMaterialSuffix = "_AlarmInstance";

        internal static GameObject BuildClone()
        {
            GameObject template = TryGetTemplate();
            if (template == null) return null;

            GameObject clone = Object.Instantiate(template);
            clone.name = "LGU_CCTV_WallAlarm";
            clone.transform.localScale = template.transform.lossyScale;

            // Keep render geometry AND the bar's own vanilla light (plus its
            // HDRP light data) so the fixture can drive the authentic glow
            // instead of bolting on a synthetic point light; strip only
            // scripts, colliders, and audio.
            Component[] components = clone.GetComponentsInChildren<Component>(includeInactive: true);
            for (int i = 0; i < components.Length; i++)
            {
                Component component = components[i];
                if (component == null) continue;
                if (component is Transform || component is MeshFilter || component is MeshRenderer) continue;
                if (component is Light) continue;
                if (component.GetType().Name == "HDAdditionalLightData") continue;
                Object.Destroy(component);
            }

            MeshRenderer[] renderers = clone.GetComponentsInChildren<MeshRenderer>(includeInactive: true);
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer renderer = renderers[i];
                if (renderer == null) continue;
                Material[] materials = renderer.sharedMaterials;
                if (materials == null) continue;
                for (int m = 0; m < materials.Length; m++)
                {
                    if (materials[m] != null)
                        materials[m] = new Material(materials[m]) { name = $"{materials[m].name}{AlarmInstanceMaterialSuffix}" };
                }
                renderer.sharedMaterials = materials;
            }

            clone.SetActive(true);
            return clone;
        }

        internal static void DestroyCloneMaterials(GameObject root)
        {
            if (root == null) return;

            MeshRenderer[] renderers = root.GetComponentsInChildren<MeshRenderer>(includeInactive: true);
            List<Material> destroyed = null;
            for (int i = 0; i < renderers.Length; i++)
            {
                MeshRenderer renderer = renderers[i];
                if (renderer == null) continue;
                Material[] materials = renderer.sharedMaterials;
                if (materials == null) continue;
                bool changed = false;
                for (int m = 0; m < materials.Length; m++)
                {
                    Material mat = materials[m];
                    if (mat == null) continue;
                    if (!mat.name.EndsWith(AlarmInstanceMaterialSuffix, System.StringComparison.Ordinal))
                        continue;

                    materials[m] = null;
                    changed = true;
                    destroyed ??= new List<Material>(4);
                    if (!destroyed.Contains(mat))
                        destroyed.Add(mat);
                }

                if (changed)
                    renderer.sharedMaterials = materials;
            }

            if (destroyed != null)
            {
                for (int i = 0; i < destroyed.Count; i++)
                {
                    if (destroyed[i] != null)
                        Object.Destroy(destroyed[i]);
                }
            }
        }

        internal static void DestroyClone(GameObject root)
        {
            if (root == null) return;
            DestroyCloneMaterials(root);
            Object.Destroy(root);
        }

        // Bar frame in template-local space, world-scaled: thin axis is the
        // wall normal, up axis the vertical, and half sizes let the spawner
        // seat the bar flush above a doorway. Encapsulates EVERY MeshFilter
        // in the template hierarchy — multi-mesh templates (cage + lens)
        // undersized the bar when only the first mesh was measured, which
        // sank seated bars into doorframes. Fails on near-cubic meshes
        // where the axis ranking would be arbitrary.
        internal static bool TryComputeBarFrame(out Vector3 thinAxisLocal, out Vector3 upAxisLocal, out Vector3 halfSize, out Vector3 visualCenterLocal)
        {
            thinAxisLocal = Vector3.forward;
            upAxisLocal = Vector3.up;
            halfSize = new Vector3(0.5f, 0.12f, 0.08f);
            visualCenterLocal = default;

            GameObject template = TryGetTemplate();
            if (template == null) return false;
            MeshFilter[] filters = template.GetComponentsInChildren<MeshFilter>(includeInactive: true);
            Bounds combined = default;
            bool hasBounds = false;
            for (int i = 0; i < filters.Length; i++)
            {
                MeshFilter filter = filters[i];
                Mesh mesh = filter != null ? filter.sharedMesh : null;
                if (mesh == null) continue;

                // Child-mesh bounds mapped into template-local space via the
                // child's local pose relative to the template root.
                Matrix4x4 childToTemplate = template.transform.worldToLocalMatrix * filter.transform.localToWorldMatrix;
                Bounds meshBounds = mesh.bounds;
                Vector3 c = meshBounds.center;
                Vector3 e = meshBounds.extents;
                for (int corner = 0; corner < 8; corner++)
                {
                    Vector3 local = new Vector3(
                        c.x + ((corner & 1) == 0 ? -e.x : e.x),
                        c.y + ((corner & 2) == 0 ? -e.y : e.y),
                        c.z + ((corner & 4) == 0 ? -e.z : e.z));
                    Vector3 inTemplate = childToTemplate.MultiplyPoint3x4(local);
                    if (!hasBounds)
                    {
                        combined = new Bounds(inTemplate, Vector3.zero);
                        hasBounds = true;
                    }
                    else
                    {
                        combined.Encapsulate(inTemplate);
                    }
                }
            }
            if (!hasBounds) return false;

            Vector3 scale = template.transform.lossyScale;
            Vector3 extents = new Vector3(
                Mathf.Abs(combined.extents.x * scale.x),
                Mathf.Abs(combined.extents.y * scale.y),
                Mathf.Abs(combined.extents.z * scale.z));

            int longAxis = 0, thinAxis = 0;
            for (int i = 1; i < 3; i++)
            {
                if (extents[i] > extents[longAxis]) longAxis = i;
                if (extents[i] < extents[thinAxis]) thinAxis = i;
            }
            if (longAxis == thinAxis || extents[longAxis] < extents[thinAxis] * 1.6f)
                return false;
            int midAxis = 3 - longAxis - thinAxis;

            thinAxisLocal = AxisVector(thinAxis);
            upAxisLocal = AxisVector(midAxis);
            halfSize = new Vector3(extents[longAxis], extents[midAxis], extents[thinAxis]);
            visualCenterLocal = combined.center;
            return true;
        }

        private static Vector3 AxisVector(int axis)
        {
            switch (axis)
            {
                case 0: return Vector3.right;
                case 1: return Vector3.up;
                default: return Vector3.forward;
            }
        }

        private static GameObject FindTemplate()
        {
            // Stock hits need no flow lookup or native name reads.
            if (CanServeFromSceneCache(out string interiorName))
            {
                LastTemplateSource = SourceCrossRoundCache;
                CctvModuleConfig.Log?.LogInfo(
                    "[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_TEMPLATE source=cross-round-scene-cache.");
                return _cachedTemplate;
            }

            // 1. Name-anchored lookup for the stock fire-exit door lamp. This
            //    is position-independent, so it survives interiors where the
            //    inside teleport pad is nowhere near the door art.
            // #1498 B5 - the cold lookup measured 136.6 ms as one body in Test 3; each part
            // (stock scan, geometric fallbacks, clone) now has its own child timer.
            long childStartedAt = CctvChildTiming.Start();
            GameObject vanilla = FindVanillaFireExitLightBar(out int stockScanned);
            CctvChildTiming.Record("FireExitLightBarLocator.Template.StockScan", childStartedAt, stockScanned);
            if (vanilla != null)
            {
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_TEMPLATE source=vanilla-fireexit-prop path='{vanilla.transform.GetHierarchyPath()}'.");
                childStartedAt = CctvChildTiming.Start();
                CacheSceneTemplate(vanilla, fromStockName: true, interiorName);
                CctvChildTiming.Record("FireExitLightBarLocator.Template.Clone", childStartedAt);
                LastTemplateSource = SourceStockProp;
                return vanilla;
            }

            // 2. Proximity scan for interiors whose fire-exit art is bespoke.
            LastTemplateSource = SourceFallback;
            childStartedAt = CctvChildTiming.Start();
            List<Vector3> fireExits = FindInsideFireExitPositions();
            childStartedAt = CctvChildTiming.Record("FireExitLightBarLocator.Template.FireExits", childStartedAt, fireExits.Count);
            if (fireExits.Count == 0)
                return ResolveFallbackTemplate("no inside-side teleports and no vanilla fire-exit door prop in scene");

            int evaluated = ScanForBestCandidate(
                fireExits, ScanRadiusM, MinHeightAboveExitM, MaxHeightAboveExitM,
                out GameObject best, out int bestScore);
            childStartedAt = CctvChildTiming.Record("FireExitLightBarLocator.Template.GeometricStrict", childStartedAt, evaluated);
            string pass = "strict";
            if (best == null || bestScore < MinAcceptScore)
            {
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_SCAN_SUMMARY pass=strict evaluated={evaluated} best={bestScore} need={MinAcceptScore}.");
                int relaxedEvaluated = ScanForBestCandidate(
                    fireExits, RelaxedScanRadiusM, RelaxedMinHeightAboveExitM, RelaxedMaxHeightAboveExitM,
                    out GameObject relaxedBest, out int relaxedScore);
                CctvChildTiming.Record("FireExitLightBarLocator.Template.GeometricRelaxed", childStartedAt, relaxedEvaluated);
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_SCAN_SUMMARY pass=relaxed evaluated={relaxedEvaluated} best={relaxedScore} need={MinAcceptScore}.");
                if (relaxedBest != null && relaxedScore >= MinAcceptScore)
                {
                    best = relaxedBest;
                    bestScore = relaxedScore;
                    pass = "relaxed";
                }
                else
                {
                    // Zero evaluated candidates in BOTH passes means the gate
                    // never even saw geometry: either the interior has not
                    // spawned yet, or the teleport pads are not in it.
                    bool nothingEvaluated = evaluated == 0 && relaxedEvaluated == 0;
                    string reason = !HasInteriorGeometry()
                        ? "scan ran before interior geometry existed (no LevelGenerationRoot renderers)"
                        : nothingEvaluated
                            ? $"scan gate matched no renderer near {fireExits.Count} inside teleport(s) (positions are not in the interior)"
                            : $"scan found no candidate at score {MinAcceptScore} (best={Mathf.Max(bestScore, relaxedScore)})";
                    return ResolveFallbackTemplate(reason);
                }
            }

            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_TEMPLATE source=scan-{pass} score={bestScore} path='{best.transform.GetHierarchyPath()}'.");
            childStartedAt = CctvChildTiming.Start();
            CacheSceneTemplate(best, fromStockName: false, interiorName);
            CctvChildTiming.Record("FireExitLightBarLocator.Template.Clone", childStartedAt);
            LastTemplateSource = SourceScan;
            return best;
        }

        private static string ResolveCurrentDungeonFlowName()
        {
            try
            {
                var flow = RoundManager.Instance?.dungeonGenerator?.Generator?.DungeonFlow;
                string flowName = flow != null ? flow.name : null;
                return string.IsNullOrWhiteSpace(flowName) ? null : flowName;
            }
            catch
            {
                // An unknown flow must not compare equal to another unknown interior.
                return null;
            }
        }

        // Returns the number of renderers that actually passed the geometric
        // gate and were scored, so a zero-candidate scan can be told apart
        // from a scan that found only weak candidates.
        private static int ScanForBestCandidate(
            List<Vector3> fireExits,
            float radiusM,
            float minHeightM,
            float maxHeightM,
            out GameObject best,
            out int bestScore)
        {
            best = null;
            bestScore = 0;
            float bestPlanar = float.MaxValue;
            int logged = 0;
            int evaluated = 0;

            List<MeshRenderer> renderers = CollectedSceneRenderers();
            for (int r = 0; r < renderers.Count; r++)
            {
                MeshRenderer renderer = renderers[r];
                if (renderer == null || !renderer.enabled) continue;

                Vector3 center = renderer.bounds.center;
                float planar = float.MaxValue;
                float heightAbove = 0f;
                for (int e = 0; e < fireExits.Count; e++)
                {
                    Vector3 exit = fireExits[e];
                    float dy = center.y - exit.y;
                    if (dy < minHeightM || dy > maxHeightM) continue;
                    float d = Vector2.Distance(new Vector2(center.x, center.z), new Vector2(exit.x, exit.z));
                    if (d < planar)
                    {
                        planar = d;
                        heightAbove = dy;
                    }
                }
                if (planar > radiusM || !renderer.gameObject.activeInHierarchy) continue;

                string path = renderer.transform.GetHierarchyPath();
                string lowerPath = path.ToLowerInvariant();
                if (IsOwnAsset(lowerPath)) continue;

                evaluated++;
                int score = ScoreCandidate(renderer, lowerPath);
                if (logged < MaxScanLogLines)
                {
                    Vector3 size = renderer.bounds.size;
                    CctvModuleConfig.Log?.LogInfo(
                        $"[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_SCAN score={score} dist={planar:0.0}m dy={heightAbove:0.0}m size=({size.x:0.00},{size.y:0.00},{size.z:0.00}) path='{path}'");
                    logged++;
                }

                if (score > bestScore || (score == bestScore && score > 0 && planar < bestPlanar))
                {
                    bestScore = score;
                    bestPlanar = planar;
                    best = renderer.gameObject;
                }
            }

            return evaluated;
        }

        // The stock fire-exit door lamp, found by prefab name rather than by
        // proximity. Inactive renderers are included: the door prop can be
        // parented under a deactivated blocker on some flows, and the mesh
        // data (which is all BuildClone and TryComputeBarFrame need) is valid
        // either way. Prefers a candidate carrying its own Light so the
        // fixture can drive the authentic glow.
        //
        // #1498 B5 - the stock door art lives under the generated dungeon root (the door
        // connectors of its tiles), so that subtree, inactive included, is scanned first; the
        // scene-wide sweep (the prescan's, when it ran) follows only when it holds no lamp. Names are matched without lowering a
        // copy of each one.
        private static GameObject FindVanillaFireExitLightBar(out int scanned)
        {
            scanned = 0;
            if (_stockPrescanDone)
            {
                // The spawner already ran the whole scan across frames (PrescanStockLightBar).
                scanned = _stockPrescanScanned;
                GameObject prescanned = _stockPrescanResult;
                _stockPrescanDone = false;
                _stockPrescanResult = null;
                return prescanned;
            }

            Transform dungeonRoot = ResolveDungeonRoot();
            if (dungeonRoot != null)
            {
                dungeonRoot.GetComponentsInChildren(includeInactive: true, DungeonRenderers);
                scanned = DungeonRenderers.Count;
                GameObject narrowed = PickVanillaFireExitLightBar(DungeonRenderers);
                DungeonRenderers.Clear();
                if (narrowed != null)
                    return narrowed;
            }

            List<MeshRenderer> renderers = CollectedSceneRenderers();
            scanned += renderers.Count;
            return PickVanillaFireExitLightBar(renderers);
        }

        private static Transform ResolveDungeonRoot()
        {
            RoundManager roundManager = RoundManager.Instance;
            DunGen.RuntimeDungeon runtime = roundManager != null ? roundManager.dungeonGenerator : null;
            DunGen.Dungeon dungeon = runtime != null && runtime.Generator != null ? runtime.Generator.CurrentDungeon : null;
            return dungeon != null ? dungeon.transform : null;
        }

        private static GameObject PickVanillaFireExitLightBar(IReadOnlyList<MeshRenderer> renderers)
        {
            var scan = new StockScan();
            scan.Step(renderers, long.MaxValue);
            return scan.Best;
        }

        /// <summary>The stock-lamp name scan as a resumable cursor, so it can run a slice per frame.</summary>
        private sealed class StockScan
        {
            internal int Cursor;
            internal GameObject Best;
            private bool _bestHasLight;
            private int _matches;

            /// <summary>Visits renderers until <paramref name="deadline"/> (a Stopwatch timestamp,
            /// checked every 32 renderers); true once every renderer has been visited.</summary>
            internal bool Step(IReadOnlyList<MeshRenderer> renderers, long deadline)
            {
                while (Cursor < renderers.Count)
                {
                    if ((Cursor & 31) == 0 && System.Diagnostics.Stopwatch.GetTimestamp() >= deadline)
                        return false;
                    Visit(renderers[Cursor++]);
                }
                return true;
            }

            private void Visit(MeshRenderer renderer)
            {
                if (renderer == null) return;

                string name = renderer.name;
                if (name == null || name.IndexOf(VanillaLightChildToken, System.StringComparison.OrdinalIgnoreCase) < 0) return;
                if (!HasAncestorNameContaining(renderer.transform, VanillaDoorContainerToken)) return;

                string path = renderer.transform.GetHierarchyPath();
                if (IsOwnAsset(path.ToLowerInvariant())) return;

                _matches++;
                bool hasLight = renderer.GetComponentInChildren<Light>(includeInactive: true) != null;
                if (_matches <= MaxScanLogLines)
                {
                    CctvModuleConfig.Log?.LogInfo(
                        $"[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_VANILLA_MATCH light={hasLight} active={renderer.gameObject.activeInHierarchy} path='{path}'");
                }

                if (Best == null || (hasLight && !_bestHasLight))
                {
                    Best = renderer.gameObject;
                    _bestHasLight = hasLight;
                }
            }
        }

        /// <summary>The cross-round cache hit rule: stock art is interior-independent, but a bespoke
        /// bar must not override another interior's geometry merely because it was visited first.
        /// <paramref name="interiorName"/> is read only when the rule needs it.</summary>
        private static bool CanServeFromSceneCache(out string interiorName)
        {
            bool hasSceneCache = _cachedTemplate != null && !_cachedTemplateIsProcedural;
            interiorName = hasSceneCache && _cachedTemplateFromStockName
                ? null
                : ResolveCurrentDungeonFlowName();
            // #1498 — stock art is interior-independent, but a bespoke bar must not
            // override another interior's geometry merely because it was visited first.
            return hasSceneCache && (_cachedTemplateFromStockName ||
                (!string.IsNullOrEmpty(interiorName) && _cachedTemplateInteriorName == interiorName));
        }

        private static bool IsOwnAsset(string lowerPath) =>
            lowerPath.Contains("lethalcctv") || lowerPath.Contains("lgu_cctv");

        // Ancestor-name probe that avoids allocating a full hierarchy path
        // for every renderer in the scene.
        private static bool HasAncestorNameContaining(Transform transform, string lowerToken)
        {
            for (Transform current = transform; current != null; current = current.parent)
            {
                string name = current.name;
                if (name != null && name.IndexOf(lowerToken, System.StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            return false;
        }

        // Classifies a failed scan for its log line only: whether the interior had spawned
        // when the lookup ran.
        private static bool HasInteriorGeometry()
        {
            List<MeshRenderer> renderers = CollectedSceneRenderers();
            for (int i = 0; i < renderers.Count; i++)
            {
                MeshRenderer renderer = renderers[i];
                if (renderer == null || !renderer.gameObject.activeInHierarchy) continue;
                if (HasAncestorNameContaining(renderer.transform, DungeonRootToken))
                    return true;
            }
            return false;
        }

        private static GameObject ResolveFallbackTemplate(string reason)
        {
            if (_cachedTemplate != null)
            {
                string cacheKind = _cachedTemplateIsProcedural ? "procedural" : "cross-round scene";
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_FALLBACK using {cacheKind} cache ({reason}).");
                return _cachedTemplate;
            }

            GameObject procedural = BuildProceduralTemplate();
            if (procedural != null)
            {
                _cachedTemplate = procedural;
                _cachedTemplateIsProcedural = true;
                _cachedTemplateFromStockName = false;
                _cachedTemplateInteriorName = null;
                CctvModuleConfig.Log?.LogWarning(
                    $"[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_FALLBACK using procedural light bar because {reason}.");
            }

            return procedural;
        }

        private static void CacheSceneTemplate(GameObject source, bool fromStockName, string interiorName)
        {
            if (source == null)
                return;

            GameObject holder = EnsureTemplateCacheHolder();
            if (holder == null)
                return;

            GameObject cached = Object.Instantiate(source, holder.transform, false);
            if (cached == null)
                return;

            cached.name = "SceneLightBarTemplate";
            cached.transform.localPosition = Vector3.zero;
            cached.transform.localRotation = Quaternion.identity;
            cached.transform.localScale = source.transform.lossyScale;
            cached.SetActive(false);

            if (_cachedTemplate != null)
                Object.Destroy(_cachedTemplate);

            _cachedTemplate = cached;
            _cachedTemplateIsProcedural = false;
            _cachedTemplateFromStockName = fromStockName;
            _cachedTemplateInteriorName = interiorName;
            CctvModuleConfig.Log?.LogInfo(
                "[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_CACHE stored scene template for later rounds.");
        }

        private static GameObject BuildProceduralTemplate()
        {
            GameObject holder = EnsureTemplateCacheHolder();
            if (holder == null)
                return null;

            GameObject root = new GameObject("ProceduralLightBarTemplate");
            root.transform.SetParent(holder.transform, worldPositionStays: false);

            GameObject housing = GameObject.CreatePrimitive(PrimitiveType.Cube);
            housing.name = "Housing";
            housing.transform.SetParent(root.transform, worldPositionStays: false);
            housing.transform.localScale = new Vector3(0.9f, 0.18f, 0.12f);
            AssignProceduralMaterial(
                housing.GetComponent<MeshRenderer>(),
                "HDRP/Lit",
                new Color(0.055f, 0.06f, 0.065f, 1f),
                Color.black,
                "LGU_CCTV_ProceduralAlarmHousing");

            GameObject lens = GameObject.CreatePrimitive(PrimitiveType.Cube);
            lens.name = "RedLens";
            lens.transform.SetParent(root.transform, worldPositionStays: false);
            // The spawner maps the bar's -thin axis into the room (vanilla
            // glow face convention), so the lens must protrude on -z.
            lens.transform.localPosition = new Vector3(0f, 0f, -0.07f);
            lens.transform.localScale = new Vector3(0.78f, 0.085f, 0.025f);
            AssignProceduralMaterial(
                lens.GetComponent<MeshRenderer>(),
                "HDRP/Unlit",
                new Color(0.45f, 0.01f, 0.005f, 1f),
                new Color(3.5f, 0.015f, 0.008f, 1f),
                "LGU_CCTV_ProceduralAlarmLens");

            root.SetActive(false);
            return root;
        }

        private static GameObject EnsureTemplateCacheHolder()
        {
            if (_templateCacheHolder != null)
                return _templateCacheHolder;

            _templateCacheHolder = new GameObject(TemplateCacheHolderName);
            Object.DontDestroyOnLoad(_templateCacheHolder);
            _templateCacheHolder.SetActive(false);
            return _templateCacheHolder;
        }

        private static void AssignProceduralMaterial(
            MeshRenderer renderer,
            string preferredShaderName,
            Color baseColor,
            Color emissiveColor,
            string materialName)
        {
            if (renderer == null)
                return;

            Shader shader = Shader.Find(preferredShaderName);
            if (shader == null)
                shader = Shader.Find(emissiveColor.maxColorComponent > 0f ? "Unlit/Color" : "Standard");
            if (shader == null)
                return;

            var material = new Material(shader) { name = materialName };
            if (material.HasProperty("_BaseColor")) material.SetColor("_BaseColor", baseColor);
            if (material.HasProperty("_Color")) material.SetColor("_Color", baseColor);
            if (material.HasProperty("_UnlitColor")) material.SetColor("_UnlitColor", baseColor);
            if (material.HasProperty("_EmissiveColor")) material.SetColor("_EmissiveColor", emissiveColor);
            if (material.HasProperty("_EmissiveColorLDR")) material.SetColor("_EmissiveColorLDR", emissiveColor);
            renderer.sharedMaterial = material;
        }

        private static int ScoreCandidate(MeshRenderer renderer, string lowerPath)
        {
            int score = 0;
            string lowerName = (renderer.name ?? string.Empty).ToLowerInvariant();
            if (lowerName.Contains("light") || lowerPath.Contains("light")) score += 3;
            if (lowerName.Contains("red") || lowerPath.Contains("red")) score += 2;
            if (lowerPath.Contains("exit") || lowerPath.Contains("fire")) score += 1;

            Vector3 size = renderer.bounds.size;
            float widest = Mathf.Max(size.x, size.z);
            float volume = Mathf.Max(0.0001f, size.x * size.y * size.z);
            if (widest > size.y * 2.2f) score += 2;
            if (volume <= MaxTemplateVolumeM3) score += 1;
            if (HasRedEmissiveMaterial(renderer)) score += 2;
            if (renderer.GetComponentInChildren<Light>() != null) score += 1;
            return score;
        }

        private static bool HasRedEmissiveMaterial(MeshRenderer renderer)
        {
            Material[] materials = renderer.sharedMaterials;
            if (materials == null) return false;
            for (int i = 0; i < materials.Length; i++)
            {
                Material material = materials[i];
                if (material == null) continue;
                if ((material.name ?? string.Empty).ToLowerInvariant().Contains("red")) return true;
                if (material.HasProperty("_EmissiveColor"))
                {
                    Color emissive = material.GetColor("_EmissiveColor");
                    if (emissive.r > 0.2f && emissive.r > 2f * Mathf.Max(emissive.g, emissive.b)) return true;
                }
            }
            return false;
        }

        private static List<Vector3> FindInsideFireExitPositions()
        {
            var result = new List<Vector3>();
            EntranceTeleport[] teleports = Object.FindObjectsOfType<EntranceTeleport>(includeInactive: true);
            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_TELEPORT_SCAN total={teleports.Length} includeInactive=true.");

            for (int i = 0; i < teleports.Length; i++)
            {
                EntranceTeleport teleport = teleports[i];
                if (teleport == null || teleport.entranceId == 0) continue;
                // The inside variant of a fire exit teleports you OUT of the
                // building; that is the one standing under the vanilla bar.
                if (teleport.isEntranceToBuilding) continue;
                result.Add(teleport.transform.position);
            }

            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_TELEPORT_PREFERRED insideNonzeroId={result.Count}.");
            if (result.Count > 0)
                return result;

            for (int i = 0; i < teleports.Length; i++)
            {
                EntranceTeleport teleport = teleports[i];
                if (teleport == null || teleport.isEntranceToBuilding) continue;
                result.Add(teleport.transform.position);
            }

            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.CctvSecurity] FIREEXIT_LIGHTBAR_TELEPORT_FALLBACK allInside={result.Count}.");
            return result;
        }
    }
}
