using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using DunGen;
using GameNetcodeStuff;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Core.Compat;
using LethalCompanyInputUtils.Api;
using LethalCompanyInputUtils.BindingPathEnums;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Networking;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Experience.UITheme;
using Y4NGZCore.Modules.Hud;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class MonitorFocus
    {
        // The lobby prewarm runs as a job of slices this long, one slice per unfocused frame.
        // A slice always does at least one unit. A unit is one bounded snapshot (the single
        // Canvas snapshot, the HUD-scoped TMP and Graphic collections), one visit, or one
        // replayed candidate, so only the snapshots can overrun the budget on their own; the
        // replay that adds the CanvasGroups is sliced under the same budget.
        private const double FOCUS_HUD_PREWARM_STEP_BUDGET_MS = 3.0;

        // Phase indices of the scene-scan job, for the per-scan split of the prewarm log.
        // CreateFocusHudScanPhases builds them in this order.
        private const int FOCUS_HUD_PHASE_FIELDS = 0;
        private const int FOCUS_HUD_PHASE_CANVAS_SIBLINGS = 1;
        private const int FOCUS_HUD_PHASE_CURSOR = 2;
        private const int FOCUS_HUD_PHASE_PROMPT_CANVASES = 3;
        private const int FOCUS_HUD_PHASE_PROMPT_TEXTS = 4;
        private const int FOCUS_HUD_PHASE_CHROME_CONTAINER = 5;
        private const int FOCUS_HUD_PHASE_CHROME_CANVAS = 6;
        private const int FOCUS_HUD_PHASE_SCREEN_SPACE = 7;

        private static readonly FocusHudScanReplaySink _focusHudSceneScanSink = new FocusHudScanReplaySink();
        private static readonly FocusHudScanReplaySink _focusHudRefreshSink = new FocusHudScanReplaySink();
        // Owns the scene-scan completion state: the batched prewarm and the focus-time
        // full-scan fallback both run here, so _focusHudSceneScanCompleted mirrors IsCompleted.
        private static readonly CctvHudScanJob<FocusHudScanCandidate> _focusHudSceneScanJob =
            new CctvHudScanJob<FocusHudScanCandidate>(
                CreateFocusHudScanPhases(includeSceneScans: true), CctvHudScanStopwatchClock.Instance, _focusHudSceneScanSink);
        // The in-focus refresh (HUD fields, canvas siblings, cursor) has its own phase
        // instances and replay sink, so it can never touch the scene-scan job's snapshots,
        // state or rollback window.
        private static readonly CctvHudScanJob<FocusHudScanCandidate> _focusHudRefreshJob =
            new CctvHudScanJob<FocusHudScanCandidate>(
                CreateFocusHudScanPhases(includeSceneScans: false), CctvHudScanStopwatchClock.Instance, _focusHudRefreshSink);
        private static int _focusHudPrewarmSteppedFrame = -1;
        // The HUDManager a batched prewarm began under. A pass still running when the
        // scene unloads holds the old scene's snapshots; publishing them in the next lobby
        // would latch the scan completed without that lobby's prompt/chrome/screen targets.
        private static HUDManager _focusHudPrewarmHud;

        /// <summary>
        /// Starts the one-shot HUD scene scans (Resources.FindObjectsOfTypeAll +
        /// full-hierarchy Graphic walks) ahead of the first focus so the enter frame skips
        /// them, and runs the first slice; TickFocusHudScanRearm runs one slice per unfocused
        /// frame after that. Collection only — nothing is dimmed here, and the
        /// CanvasGroups are added only when the finished scan is published.
        /// </summary>
        internal static void PrewarmFocusHudScan()
        {
            if (_focusHudSceneScanCompleted)
                return;
            AbandonFocusHudPrewarmFromOtherScene();
            if (!_focusHudSceneScanJob.IsRunning)
            {
                // The publish needs an unfocused, undimmed cache; a focus in progress has
                // already run the full scan itself.
                if (IsFocused || _focusHudDimActive)
                    return;
                _focusHudSceneScanJob.Begin();
                _focusHudPrewarmHud = HUDManager.Instance;
            }

            StepFocusHudPrewarm();
        }

        /// <summary>
        /// Shutdown cancels an in-flight prewarm. Abandon aborts a replay in progress,
        /// so the CanvasGroups it added and its list entries are rolled back using the indices
        /// the sink recorded; a completed scan is left alone (its cache is the focus cleanup's).
        /// </summary>
        private static void CancelFocusHudPrewarm()
        {
            _focusHudSceneScanJob.Abandon();
            _focusHudPrewarmHud = null;
        }

        /// <summary>
        /// Drops an in-flight prewarm whose HUDManager is no longer the live one, so
        /// the old scene's snapshot is never stepped or published; the next
        /// PrewarmFocusHudScan starts a fresh pass.
        /// </summary>
        private static void AbandonFocusHudPrewarmFromOtherScene()
        {
            if (_focusHudSceneScanJob.IsRunning && !ReferenceEquals(_focusHudPrewarmHud, HUDManager.Instance))
                _focusHudSceneScanJob.Abandon();
        }

        private static void StepFocusHudPrewarm()
        {
            // One slice per frame, even when the station warmup and the tick both ask.
            int frame = Time.frameCount;
            if (frame == _focusHudPrewarmSteppedFrame)
                return;

            // Replaying into the live cache is only safe while nothing is dimmed. Focus
            // begin abandons the job itself; this covers a slice asked for while focused.
            if (IsFocused || _focusHudDimActive)
            {
                _focusHudPrewarmSteppedFrame = frame;
                _focusHudSceneScanJob.Abandon();
                return;
            }

            // A slice is one heavy ship-setup stage. Another stage owning this frame
            // leaves the job where it is; the next unfocused tick asks again.
            if (!ShipStageGate.TryBegin(out long gateStartedAt))
                return;
            _focusHudPrewarmSteppedFrame = frame;

            try
            {
                if (_focusHudSceneScanJob.Step(FOCUS_HUD_PREWARM_STEP_BUDGET_MS) != CctvHudScanStepResult.Published)
                    return;
                _focusHudSceneScanCompleted = true;
                LogFocusHudPrewarmCompleted();
            }
            catch (Exception ex)
            {
                _focusHudSceneScanJob.Abandon();
                if (Y4NGZCore.Diagnostics.LogGate.Once("LethalCCTV.FocusHud.prewarm", Y4NGZCore.Diagnostics.LogScope.Round))
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Focus HUD scan prewarm threw; the first focus of the round runs the full HUD scan on the enter frame.");
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Focus HUD scan prewarm failed (will scan on first focus): {ex.Message}");
            }
            finally
            {
                ShipStageGate.End(ShipStageGate.FocusHudPrewarm, gateStartedAt, didWork: true);
            }
        }

        private static void LogFocusHudPrewarmCompleted()
        {
            CctvHudScanJob<FocusHudScanCandidate> job = _focusHudSceneScanJob;
            // Warning only when the scan's summed work exceeds 20 ms; Info only with
            // Performance Timing Logging on; otherwise no line and nothing is formatted.
            double scanTotalMs = job.TicksToMilliseconds(job.WorkTicks);
            CctvLogTier tier = CctvDiagnosticLogPolicy.FocusProbe(scanTotalMs, SurveillanceBootstrap.PerformanceTimingEnabled);
            if (tier == CctvLogTier.None)
                return;

            // The sub-scans are reported so the owner of the cost is visible without a second
            // profiling round. The scan spans frames, so total is the summed snapshot+visit
            // work; the replay is sliced too, so publish.replay is its summed cost and maxStep
            // is the worst single frame of the whole prewarm, replay included.
            SurveillanceBootstrap.LogAt(
                SurveillanceBootstrap.Log,
                tier,
                $"[LethalCCTV][EntryPerf] PrewarmFocusHudScan total={scanTotalMs:F1}ms " +
                $"steps={job.Steps} maxStep={job.TicksToMilliseconds(job.MaxStepTicks):F1}ms " +
                $"publish.replay={job.TicksToMilliseconds(job.PublishTicks):F1}ms " +
                $"hudFields={FocusHudScanPhaseMs(FOCUS_HUD_PHASE_FIELDS, FOCUS_HUD_PHASE_FIELDS):F1} " +
                $"canvasSiblings={FocusHudScanPhaseMs(FOCUS_HUD_PHASE_CANVAS_SIBLINGS, FOCUS_HUD_PHASE_CANVAS_SIBLINGS):F1} " +
                $"cursor={FocusHudScanPhaseMs(FOCUS_HUD_PHASE_CURSOR, FOCUS_HUD_PHASE_CURSOR):F1} " +
                $"prompts={FocusHudScanPhaseMs(FOCUS_HUD_PHASE_PROMPT_CANVASES, FOCUS_HUD_PHASE_PROMPT_TEXTS):F1} " +
                $"prompt.canvas.snapshot={FocusHudScanPhaseSnapshotMs(FOCUS_HUD_PHASE_PROMPT_CANVASES, FOCUS_HUD_PHASE_PROMPT_CANVASES):F1} " +
                $"prompt.canvas.visit={FocusHudScanPhaseVisitMs(FOCUS_HUD_PHASE_PROMPT_CANVASES, FOCUS_HUD_PHASE_PROMPT_CANVASES):F1} " +
                $"prompt.text.snapshot={FocusHudScanPhaseSnapshotMs(FOCUS_HUD_PHASE_PROMPT_TEXTS, FOCUS_HUD_PHASE_PROMPT_TEXTS):F1} " +
                $"prompt.text.visit={FocusHudScanPhaseVisitMs(FOCUS_HUD_PHASE_PROMPT_TEXTS, FOCUS_HUD_PHASE_PROMPT_TEXTS):F1} " +
                $"namedChrome={FocusHudScanPhaseMs(FOCUS_HUD_PHASE_CHROME_CONTAINER, FOCUS_HUD_PHASE_CHROME_CANVAS):F1} " +
                $"namedChrome.snapshot={FocusHudScanPhaseSnapshotMs(FOCUS_HUD_PHASE_CHROME_CONTAINER, FOCUS_HUD_PHASE_CHROME_CANVAS):F1} " +
                $"namedChrome.visit={FocusHudScanPhaseVisitMs(FOCUS_HUD_PHASE_CHROME_CONTAINER, FOCUS_HUD_PHASE_CHROME_CANVAS):F1} " +
                $"screenSpace={FocusHudScanPhaseMs(FOCUS_HUD_PHASE_SCREEN_SPACE, FOCUS_HUD_PHASE_SCREEN_SPACE):F1} " +
                $"(groups={_focusHudDimTargets.Count}).");
        }

        private static double FocusHudScanPhaseMs(int firstPhase, int lastPhase)
        {
            long ticks = 0;
            for (int phase = firstPhase; phase <= lastPhase; phase++)
                ticks += _focusHudSceneScanJob.GetPhaseTicks(phase);
            return _focusHudSceneScanJob.TicksToMilliseconds(ticks);
        }

        private static double FocusHudScanPhaseSnapshotMs(int firstPhase, int lastPhase)
        {
            long ticks = 0;
            for (int phase = firstPhase; phase <= lastPhase; phase++)
                ticks += _focusHudSceneScanJob.GetPhaseSnapshotTicks(phase);
            return _focusHudSceneScanJob.TicksToMilliseconds(ticks);
        }

        private static double FocusHudScanPhaseVisitMs(int firstPhase, int lastPhase)
        {
            long ticks = 0;
            for (int phase = firstPhase; phase <= lastPhase; phase++)
                ticks += _focusHudSceneScanJob.GetPhaseTicks(phase) - _focusHudSceneScanJob.GetPhaseSnapshotTicks(phase);
            return _focusHudSceneScanJob.TicksToMilliseconds(ticks);
        }

        private static void ApplyFocusHudDimming(bool force)
        {
            PumpFocusHudPendingDestroy();
            float now = Time.unscaledTime;
            bool hasCachedTargets = _focusHudDimTargets.Count > 0;
            if (!force && hasCachedTargets && now < _nextFocusHudDimRefreshAt)
            {
                ApplyStoredFocusHudDimTargets();
                EntryPerfMark("HudDim.apply-stored");
                return;
            }

            // The scene-scan job decides. A completed prewarm is reused; a prewarm
            // still in flight is abandoned and the full scan runs here.
            bool includeSceneScans = force &&
                _focusHudSceneScanJob.ResolveFocusBegin() == FocusBeginScan.RunFullScan;
            _nextFocusHudDimRefreshAt = now + FOCUS_PLAYER_HUD_REFRESH_INTERVAL;
            CollectFocusHudDimTargets(includeSceneScans);
            if (includeSceneScans)
                _focusHudSceneScanCompleted = true;
            ApplyStoredFocusHudDimTargets();
            EntryPerfMark("HudDim.apply-stored");
            _focusHudDimActive = _focusHudDimTargets.Count > 0;
        }

        /// <summary>
        /// The synchronous scan: the same phases and visits as the batched prewarm, run with
        /// no deadline, and the candidates replayed into the live cache before returning.
        /// Without scene scans only the HUD fields, canvas siblings and cursor run.
        /// </summary>
        private static void CollectFocusHudDimTargets(bool includeSceneScans)
        {
            CctvHudScanJob<FocusHudScanCandidate> job = includeSceneScans ? _focusHudSceneScanJob : _focusHudRefreshJob;
            job.Begin();
            job.RunToCompletion();
        }

        private static CctvHudScanPhase<FocusHudScanCandidate>[] CreateFocusHudScanPhases(bool includeSceneScans)
        {
            if (!includeSceneScans)
            {
                return new CctvHudScanPhase<FocusHudScanCandidate>[]
                {
                    new HudFieldsScanPhase(),
                    new CanvasSiblingsScanPhase(),
                    new CursorScanPhase(),
                };
            }

            // Order matters: replay order decides which target wins an ancestor overlap
            // (HasRegisteredFocusHudAncestor). The prompt-canvas and screen-space phases
            // share one Canvas snapshot.
            var canvasSnapshot = new FocusHudCanvasSnapshot();
            var promptCanvases = new PromptCanvasesScanPhase(canvasSnapshot);
            return new CctvHudScanPhase<FocusHudScanCandidate>[]
            {
                new HudFieldsScanPhase(),                 // FOCUS_HUD_PHASE_FIELDS
                new CanvasSiblingsScanPhase(),            // FOCUS_HUD_PHASE_CANVAS_SIBLINGS
                new CursorScanPhase(),                    // FOCUS_HUD_PHASE_CURSOR
                promptCanvases,                           // FOCUS_HUD_PHASE_PROMPT_CANVASES
                new PromptTextsScanPhase(promptCanvases), // FOCUS_HUD_PHASE_PROMPT_TEXTS
                new NamedChromeScanPhase(hudContainer: true),  // FOCUS_HUD_PHASE_CHROME_CONTAINER
                new NamedChromeScanPhase(hudContainer: false), // FOCUS_HUD_PHASE_CHROME_CANVAS
                new ScreenSpaceScanPhase(canvasSnapshot), // FOCUS_HUD_PHASE_SCREEN_SPACE
            };
        }

        private static void ReplayFocusHudScanCandidate(FocusHudScanCandidate candidate)
        {
            // Unity-null: a batched candidate may have been destroyed since the frame
            // that staged it.
            if (candidate.Transform != null)
                AddFocusHudDimTarget(candidate.Transform, candidate.PreferParent);
        }

        /// <summary>
        /// Undoes a replay that was abandoned or faulted part-way. Everything the
        /// replay registered (entries from the given list position on) leaves the live cache
        /// and every CanvasGroup it added waits for destruction. The groups go through the
        /// hold's pending list rather than DestroyImmediate, because a group the replay
        /// reclaimed may still be fading in or held by Monitor Takeover; a focus-time full
        /// scan in this same frame finds a waiting group and reclaims it as ours, so it is
        /// never recorded as not added by us.
        /// </summary>
        private static void RollBackFocusHudReplay(int dimStart)
        {
            for (int i = _focusHudDimTargets.Count - 1; i >= dimStart && i >= 0; i--)
            {
                FocusHudDimTarget target = _focusHudDimTargets[i];
                if (target != null)
                {
                    _focusHudDimTargetIds.Remove(target.InstanceId);
                    if (target.AddedByUs)
                        _focusHudHold.QueueDestroy(target.Group);
                }
                _focusHudDimTargets.RemoveAt(i);
            }
        }

        private static void StageFocusHudDimTarget(CctvHudScanJob<FocusHudScanCandidate> job, Component component, bool preferParent)
        {
            if (component == null) return;
            StageFocusHudDimTarget(job, component.transform, preferParent);
        }

        private static void StageFocusHudDimTarget(CctvHudScanJob<FocusHudScanCandidate> job, Transform transform, bool preferParent)
        {
            if (transform == null) return;
            job.Stage(new FocusHudScanCandidate { Transform = transform, PreferParent = preferParent });
        }

        private static Transform ResolveHudCanvasSiblingRoot(HUDManager hud)
        {
            if (hud == null)
                return null;

            Transform hudContainer = ResolveHudTransform(hud, "HUDContainer");
            return hudContainer != null && hudContainer.parent != null
                ? hudContainer.parent
                : (hud.playerScreenTexture != null && hud.playerScreenTexture.canvas != null
                    ? hud.playerScreenTexture.canvas.transform
                    : null);
        }

        private readonly struct FocusHudDimField
        {
            internal readonly string Name;
            internal readonly bool PreferParent;

            internal FocusHudDimField(string name, bool preferParent)
            {
                Name = name;
                PreferParent = preferParent;
            }
        }

        // HUDManager members dimmed by reflection, in scan order (replay order matters for
        // ancestor overlaps). Item slots prefer their parent frame.
        private static readonly FocusHudDimField[] FocusHudDimFields =
        {
            new FocusHudDimField("weightCounter", false),
            new FocusHudDimField("healthText", false),
            new FocusHudDimField("batteryInventoryNumber", false),
            new FocusHudDimField("utilitySlotKeyText", false),
            new FocusHudDimField("holdingTwoHandedItem", false),
            new FocusHudDimField("totalValueText", false),
            new FocusHudDimField("statusEffectText", false),
            new FocusHudDimField("clockNumber", false),
            new FocusHudDimField("buildModeControlTip", false),
            new FocusHudDimField("healthMeter", false),
            new FocusHudDimField("sprintMeterUI", false),
            new FocusHudDimField("batteryIcon", false),
            new FocusHudDimField("batteryMeter", false),
            new FocusHudDimField("PTTIcon", false),
            new FocusHudDimField("holdInteractionFillAmount", false),
            new FocusHudDimField("itemOnlySlotIconFrame", true),
            new FocusHudDimField("itemOnlySlotIcon", true),
            new FocusHudDimField("itemSlotIconFrames", true),
            new FocusHudDimField("itemSlotIcons", true),
            new FocusHudDimField("itemSlotNumbers", true),
            new FocusHudDimField("inventorySlotIcons", true),
            new FocusHudDimField("HUDContainer", false),
        };

        private static void StageHudFieldTargets(CctvHudScanJob<FocusHudScanCandidate> job, HUDManager hud, string fieldName, bool preferParent)
        {
            if (hud == null || string.IsNullOrEmpty(fieldName)) return;

            try
            {
                FieldInfo field = hud.GetType().GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (field != null)
                {
                    StageFocusHudDimValue(job, field.GetValue(hud), preferParent);
                    return;
                }

                PropertyInfo property = hud.GetType().GetProperty(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                if (property != null && property.GetIndexParameters().Length == 0)
                {
                    StageFocusHudDimValue(job, property.GetValue(hud), preferParent);
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Focus HUD dim field '{fieldName}' skipped: {ex.Message}");
            }
        }

        private static void StageFocusHudDimValue(CctvHudScanJob<FocusHudScanCandidate> job, object value, bool preferParent)
        {
            if (value == null) return;

            if (value is Component component)
            {
                StageFocusHudDimTarget(job, component, preferParent);
                return;
            }

            if (value is GameObject gameObject)
            {
                StageFocusHudDimTarget(job, gameObject.transform, preferParent);
                return;
            }

            if (value is IEnumerable enumerable && !(value is string))
            {
                foreach (object item in enumerable)
                {
                    StageFocusHudDimValue(job, item, preferParent);
                }
            }
        }

        // The overlay is bound by canvas name because LethalCCTV only soft-depends on the
        // owning plugin. The first token is the Y4NGZUI canvas; the second matches the
        // Y4NGZInteractive overlay canvas.
        private static readonly string[] PromptOverlayCanvasNameTokens =
        {
            "Y4NGZUI_PromptOverlayCanvas",
            "Y4NGZInteractive_PromptOverlayCanvas",
        };

        private static bool NameContainsPromptOverlayToken(string name)
        {
            if (string.IsNullOrEmpty(name))
                return false;

            foreach (string token in PromptOverlayCanvasNameTokens)
            {
                if (name.IndexOf(token, StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }

            return false;
        }

        private static Transform ResolveHudTransform(HUDManager hud, string fieldName)
        {
            if (hud == null || string.IsNullOrEmpty(fieldName)) return null;

            try
            {
                FieldInfo field = hud.GetType().GetField(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                object value = field != null ? field.GetValue(hud) : null;
                if (value == null)
                {
                    PropertyInfo property = hud.GetType().GetProperty(fieldName, BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
                    if (property != null && property.GetIndexParameters().Length == 0)
                        value = property.GetValue(hud);
                }

                if (value is Transform transform) return transform;
                if (value is Component component) return component.transform;
                if (value is GameObject gameObject) return gameObject.transform;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Focus HUD transform '{fieldName}' skipped: {ex.Message}");
            }

            return null;
        }

        private static Transform FindNamedAncestor(Transform transform, string nameToken)
        {
            Transform current = transform;
            while (current != null)
            {
                string objectName = current.gameObject != null ? current.gameObject.name : string.Empty;
                if (objectName.IndexOf(nameToken, StringComparison.OrdinalIgnoreCase) >= 0)
                    return current;
                current = current.parent;
            }

            return null;
        }

        private static void AddFocusHudDimTarget(Transform transform, bool preferParent)
        {
            if (transform == null) return;

            Transform candidate = preferParent && transform.parent != null
                ? transform.parent
                : transform;
            if (WouldDimPlayerScreenTexture(candidate) && !WouldDimPlayerScreenTexture(transform))
            {
                candidate = transform;
            }
            if (ShouldSkipFocusHudDimTarget(candidate))
                return;
            if (HasRegisteredFocusHudAncestor(candidate))
                return;

            CanvasGroup group = candidate.GetComponent<CanvasGroup>();
            bool added = group == null;
            if (added)
                group = candidate.gameObject.AddComponent<CanvasGroup>();
            if (group == null) return;

            int id = group.GetInstanceID();
            if (!_focusHudDimTargetIds.Add(id))
                return;

            // A group CCTV added that still waits to be destroyed is ours again.
            if (!added)
                added = _focusHudHold.Reclaim(group);

            _focusHudDimTargets.Add(new FocusHudDimTarget
            {
                Group = group,
                Element = added ? null : ResolveFocusHudElement(group),
                InstanceId = id,
                AddedByUs = added,
            });
        }

        /// <summary>
        /// The vanilla element whose group <paramref name="group"/> is, else null. HUDManager
        /// lerps every element's group toward its targetAlpha each frame, so the focus holds such a
        /// group instantly and re-asserts it every frame instead of fading it (CctvFocusHudHold).
        /// Read once, when the target is cached.
        /// </summary>
        private static HUDElement ResolveFocusHudElement(CanvasGroup group)
        {
            HUDManager hud = HUDManager.Instance;
            HUDElement[] elements = hud != null ? hud.HUDElements : null;
            if (elements == null)
                return null;

            for (int i = 0; i < elements.Length; i++)
            {
                HUDElement element = elements[i];
                if (element != null && ReferenceEquals(element.canvasGroup, group))
                    return element;
            }

            return null;
        }

        private static bool HasRegisteredFocusHudAncestor(Transform transform)
        {
            if (transform == null) return true;

            for (int i = 0; i < _focusHudDimTargets.Count; i++)
            {
                CanvasGroup group = _focusHudDimTargets[i]?.Group;
                if (group == null) continue;
                Transform existing = group.transform;
                if (existing != null && transform != existing && transform.IsChildOf(existing))
                    return true;
            }

            return false;
        }

        private static bool ShouldSkipFocusHudDimTarget(Transform transform)
        {
            if (transform == null || transform.gameObject == null) return true;
            Transform focusControlsOverlay = CCTVFocusControlsOverlay.RootTransform;
            if (CctvFocusHudHold.TouchesProtected(transform, focusControlsOverlay))
                return true;
            HUDManager hud = HUDManager.Instance;
            Animator endgameStats = hud != null ? hud.endgameStatsAnimator : null;
            if (CctvFocusHudHold.IsRoundEndPresentation(transform, endgameStats != null ? endgameStats.transform : null))
                return true;

            return WouldDimPlayerScreenTexture(transform);
        }

        private static bool WouldDimPlayerScreenTexture(Transform transform)
        {
            HUDManager hud = HUDManager.Instance;
            return hud != null && hud.playerScreenTexture != null
                && CctvFocusHudHold.TouchesProtected(transform, hud.playerScreenTexture.transform);
        }

        // The one shared "Hide HUD at stations" setting, which lives in Y4NGZUI and is published through
        // Core's StationHudHideSignal. True while Y4NGZUI is absent. Read every focused frame.
        private static bool IsFocusHudHideEnabled => StationHudHideSignal.HideAtStations;

        /// <summary>
        /// Takes, or re-asserts, the focus hold on every cached target: element groups instantly,
        /// the rest with the transition fade, a timed re-assert joining the fade-out the first take
        /// began. With [Hide HUD] At Stations off nothing is taken, and a hold taken before it went off
        /// is released here, so the setting applies while seated.
        /// </summary>
        private static void ApplyStoredFocusHudDimTargets()
        {
            bool hide = IsFocusHudHideEnabled;
            float fade = HudTransitionFade.Seconds;
            if (!hide && _focusHudHold.IsHolding)
                _focusHudHold.ReleaseAll(fade);

            for (int i = _focusHudDimTargets.Count - 1; i >= 0; i--)
            {
                FocusHudDimTarget target = _focusHudDimTargets[i];
                if (target?.Group == null)
                {
                    if (target != null) _focusHudDimTargetIds.Remove(target.InstanceId);
                    _focusHudDimTargets.RemoveAt(i);
                    continue;
                }

                _focusHudHold.Take(target.Group, target.Element, hide, fade);
            }
        }

        private static void RestoreFocusHudDimming()
        {
            // Ahead of the gate below, so a hold still up while unfocused is let go on
            // the next unfocused frame even when no exit reached the focus cleanup (a teleport
            // raises no ForceExit).
            if (_focusHudHold.IsHolding)
                _focusHudHold.ReleaseAll(HudTransitionFade.Seconds);

            // Called every unfocused frame from TickFrameCore. The gate keeps it from
            // clearing the prewarmed scan cache (and resetting
            // _focusHudSceneScanCompleted) once per frame, which would discard every
            // prewarm immediately. Only restore when dimming was
            // actually applied; a prewarm-only cache must survive untouched.
            if (!_focusHudDimActive)
                return;

            // The release above fades the HUD back in; a group CCTV added waits until nothing
            // holds it and that fade has landed (PumpFocusHudPendingDestroy).
            for (int i = 0; i < _focusHudDimTargets.Count; i++)
            {
                FocusHudDimTarget target = _focusHudDimTargets[i];
                if (target != null && target.AddedByUs)
                    _focusHudHold.QueueDestroy(target.Group);
            }

            _focusHudDimTargets.Clear();
            _focusHudDimTargetIds.Clear();
            _nextFocusHudDimRefreshAt = 0f;
            _focusHudDimActive = false;
            _focusHudSceneScanCompleted = false;
            // The job is the completion state; forget it with the cache.
            _focusHudSceneScanJob.Reset();
            // The reset above would make every RE-entry pay the ~80ms scene scans
            // (prompt-overlays + named-chrome + screen-space) inside the enter frame, and the
            // prewarm only covers the first entry after station spawn. Re-run the prewarm on
            // a quiet unfocused frame instead.
            _focusHudScanRearmAt = Time.unscaledTime + 1f;
        }

        // DestroyImmediate, so a scan later in the same frame cannot find a group that is
        // already on its way out and cache it as one CCTV did not add.
        private static readonly Action<CanvasGroup> DestroyFocusHudGroupNow =
            group => UnityEngine.Object.DestroyImmediate(group);

        private static readonly Action<CanvasGroup> DestroyFocusHudGroup =
            group => UnityEngine.Object.Destroy(group);

        /// <summary>
        /// Every unfocused frame, and on focused frames through ApplyFocusHudDimming:
        /// destroys each CCTV-added group nothing holds once its fade-in has landed.
        /// </summary>
        private static void PumpFocusHudPendingDestroy()
        {
            if (_focusHudHold.PendingDestroyCount > 0)
                _focusHudHold.PumpPendingDestroy(DestroyFocusHudGroupNow);
        }

        /// <summary>
        /// Shutdown. Nothing pumps after this, so the hold lets go at once and every
        /// CCTV-added group still waiting is destroyed now, except one another holder still holds.
        /// </summary>
        private static void ShutdownFocusHudHold()
        {
            _focusHudHold.ReleaseAllInstant();
            _focusHudHold.DestroyAllPendingNow(DestroyFocusHudGroup);
        }

        private static float _focusHudScanRearmAt;

        /// <summary>Called from TickFrameCore while unfocused; runs one slice of a
        /// prewarm in flight, and re-runs the HUD scene-scan prewarm shortly after
        /// each focus exit so the next entry finds the scan already completed.</summary>
        private static void TickFocusHudScanRearm()
        {
            AbandonFocusHudPrewarmFromOtherScene();
            if (_focusHudSceneScanJob.IsRunning)
                StepFocusHudPrewarm();
            if (_focusHudScanRearmAt <= 0f || Time.unscaledTime < _focusHudScanRearmAt)
                return;
            _focusHudScanRearmAt = 0f;
            PrewarmFocusHudScan();
        }

        // What a scan visit stages; replayed in order through AddFocusHudDimTarget when
        // the scan is published.
        private struct FocusHudScanCandidate
        {
            internal Transform Transform;
            internal bool PreferParent;
        }

        private struct FocusHudTransformNameAdapter : ICctvHudNameNodeAdapter<Transform>
        {
            public bool IsNull(Transform node) => node == null;
            public string GetName(Transform node) => node.name;
            public Transform GetParent(Transform node) => node.parent;
            public int GetKey(Transform node) => node.GetInstanceID();
        }

        /// <summary>Replays staged candidates into the live cache one at a time. The
        /// cache positions at BeginReplay bound the rollback of an abandoned replay.</summary>
        private sealed class FocusHudScanReplaySink : ICctvHudScanSink<FocusHudScanCandidate>
        {
            private int _dimStart;

            public void BeginReplay()
            {
                _dimStart = _focusHudDimTargets.Count;
            }

            public void Replay(FocusHudScanCandidate candidate) => ReplayFocusHudScanCandidate(candidate);

            public void CompleteReplay() => EntryPerfMark("HudScan.publish");

            public void AbortReplay() => RollBackFocusHudReplay(_dimStart);
        }

        /// <summary>The one Canvas snapshot a scene scan takes; the prompt-canvas
        /// phase fills it and the screen-space phase reads and releases it.</summary>
        private sealed class FocusHudCanvasSnapshot
        {
            internal Canvas[] Canvases;
        }

        private abstract class FocusHudScanPhase : CctvHudScanPhase<FocusHudScanCandidate>
        {
            // Closes the focus-enter perf bucket of the scan step; null for the
            // first half of a scan that is split over two phases.
            private readonly string _perfMark;

            protected FocusHudScanPhase(string perfMark)
            {
                _perfMark = perfMark;
            }

            internal override void OnCompleted()
            {
                if (_perfMark != null)
                    EntryPerfMark(_perfMark);
            }
        }

        // The scene scans isolate faults: an exception logs, skips the
        // rest of that scan, and the next scan still runs.
        private abstract class FocusHudSceneScanPhase : FocusHudScanPhase
        {
            private readonly string _scanLabel;

            protected FocusHudSceneScanPhase(string perfMark, string scanLabel) : base(perfMark)
            {
                _scanLabel = scanLabel;
            }

            internal bool Faulted { get; private set; }

            internal sealed override int Snapshot()
            {
                Faulted = false;
                try
                {
                    return SnapshotCore();
                }
                catch (Exception ex)
                {
                    Fault(ex);
                    return 0;
                }
            }

            internal sealed override void Visit(CctvHudScanJob<FocusHudScanCandidate> job, int index)
            {
                if (Faulted)
                    return;
                try
                {
                    VisitCore(job, index);
                }
                catch (Exception ex)
                {
                    Fault(ex);
                }
            }

            protected abstract int SnapshotCore();
            protected abstract void VisitCore(CctvHudScanJob<FocusHudScanCandidate> job, int index);

            private void Fault(Exception ex)
            {
                Faulted = true;
                SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Focus HUD {_scanLabel} scan skipped: {ex.Message}");
            }
        }

        private sealed class HudFieldsScanPhase : FocusHudScanPhase
        {
            private HUDManager _hud;
            private TextMeshProUGUI[] _controlTipLines;

            internal HudFieldsScanPhase() : base("HudScan.hud-fields") { }

            internal override int Snapshot()
            {
                _hud = HUDManager.Instance;
                if (_hud == null)
                    return 0;
                _controlTipLines = _hud.controlTipLines;
                return FocusHudDimFields.Length + (_controlTipLines != null ? _controlTipLines.Length : 0);
            }

            internal override void Visit(CctvHudScanJob<FocusHudScanCandidate> job, int index)
            {
                if (_hud == null)
                    return;
                if (index < FocusHudDimFields.Length)
                {
                    FocusHudDimField field = FocusHudDimFields[index];
                    StageHudFieldTargets(job, _hud, field.Name, field.PreferParent);
                    return;
                }

                StageFocusHudDimTarget(job, _controlTipLines[index - FocusHudDimFields.Length], preferParent: false);
            }

            internal override void Release()
            {
                _hud = null;
                _controlTipLines = null;
            }
        }

        private sealed class CanvasSiblingsScanPhase : FocusHudScanPhase
        {
            private Transform _canvasRoot;

            internal CanvasSiblingsScanPhase() : base("HudScan.canvas-siblings") { }

            internal override int Snapshot()
            {
                _canvasRoot = ResolveHudCanvasSiblingRoot(HUDManager.Instance);
                return _canvasRoot != null ? _canvasRoot.childCount : 0;
            }

            internal override void Visit(CctvHudScanJob<FocusHudScanCandidate> job, int index)
            {
                // A batched pass may visit frames after the snapshot.
                if (_canvasRoot == null || index >= _canvasRoot.childCount)
                    return;
                StageFocusHudDimTarget(job, _canvasRoot.GetChild(index), preferParent: false);
            }

            internal override void Release()
            {
                _canvasRoot = null;
            }
        }

        private sealed class CursorScanPhase : FocusHudScanPhase
        {
            private PlayerControllerB _player;

            internal CursorScanPhase() : base("HudScan.cursor") { }

            internal override int Snapshot()
            {
                _player = _focusedPlayer != null
                    ? _focusedPlayer
                    : (GameNetworkManager.Instance != null ? GameNetworkManager.Instance.localPlayerController : null);
                return _player != null ? 1 : 0;
            }

            internal override void Visit(CctvHudScanJob<FocusHudScanCandidate> job, int index)
            {
                if (_player == null)
                    return;
                StageFocusHudDimTarget(job, _player.cursorTip, preferParent: false);
                StageFocusHudDimTarget(job, _player.cursorIcon, preferParent: false);
            }

            internal override void Release()
            {
                _player = null;
            }
        }

        private sealed class PromptCanvasesScanPhase : FocusHudSceneScanPhase
        {
            private readonly FocusHudCanvasSnapshot _snapshot;

            internal PromptCanvasesScanPhase(FocusHudCanvasSnapshot snapshot) : base(perfMark: null, scanLabel: "prompt dim")
            {
                _snapshot = snapshot;
            }

            protected override int SnapshotCore()
            {
                _snapshot.Canvases = null;
                _snapshot.Canvases = Resources.FindObjectsOfTypeAll<Canvas>();
                return _snapshot.Canvases != null ? _snapshot.Canvases.Length : 0;
            }

            protected override void VisitCore(CctvHudScanJob<FocusHudScanCandidate> job, int index)
            {
                Canvas canvas = _snapshot.Canvases[index];
                if (canvas == null || canvas.gameObject == null || !canvas.gameObject.activeInHierarchy)
                    return;
                if (NameContainsPromptOverlayToken(canvas.gameObject.name))
                    StageFocusHudDimTarget(job, canvas.transform, preferParent: false);
            }

            // The snapshot outlives this phase on purpose: the screen-space phase reuses it
            // and releases it (the job releases every phase when a pass is abandoned).
        }

        /// <summary>
        /// The prompt fallback: a TMP text under an overlay root that has no Canvas of its own
        /// (so the canvas phase cannot see it) stages its nearest named ancestor. Scoped
        /// to the descendants of the HUD canvas root instead of every loaded
        /// TextMeshProUGUI. A prompt canvas found by name is already staged by the canvas
        /// phase, which covers every text under it, so it needs no text walk of its own.
        /// </summary>
        private sealed class PromptTextsScanPhase : FocusHudSceneScanPhase
        {
            private readonly PromptCanvasesScanPhase _canvases;
            private readonly List<TextMeshProUGUI> _texts = new List<TextMeshProUGUI>(128);
            // Answers "self or an ancestor is named like a prompt root" per node, so siblings
            // share ancestor reads; the named root is only resolved for texts that match.
            private readonly Dictionary<int, bool> _nameMemo = new Dictionary<int, bool>();

            internal PromptTextsScanPhase(PromptCanvasesScanPhase canvases)
                : base("HudScan.prompt-overlays", "prompt dim")
            {
                _canvases = canvases;
            }

            protected override int SnapshotCore()
            {
                // A canvas fault skips the texts: one fault covers both phases.
                if (_canvases.Faulted)
                    return 0;

                _nameMemo.Clear();
                Transform root = ResolveHudCanvasSiblingRoot(HUDManager.Instance);
                if (root == null)
                    return 0;

                root.GetComponentsInChildren(true, _texts);
                return _texts.Count;
            }

            protected override void VisitCore(CctvHudScanJob<FocusHudScanCandidate> job, int index)
            {
                TextMeshProUGUI text = _texts[index];
                if (text == null || text.gameObject == null || !text.gameObject.activeInHierarchy)
                    return;

                Transform textTransform = text.transform;
                if (!CctvHudDimPrewarm.AnyAncestorNameContainsToken(
                        textTransform, PromptOverlayCanvasNameTokens, default(FocusHudTransformNameAdapter), _nameMemo))
                    return;

                foreach (string token in PromptOverlayCanvasNameTokens)
                {
                    Transform promptRoot = FindNamedAncestor(textTransform, token);
                    if (promptRoot != null)
                    {
                        StageFocusHudDimTarget(job, promptRoot, preferParent: false);
                        return;
                    }
                }
            }

            internal override void Release()
            {
                _texts.Clear();
                _nameMemo.Clear();
            }
        }

        private sealed class NamedChromeScanPhase : FocusHudSceneScanPhase
        {
            private readonly bool _hudContainer;
            private readonly List<Graphic> _graphics = new List<Graphic>(256);

            internal NamedChromeScanPhase(bool hudContainer)
                : base(hudContainer ? null : "HudScan.named-chrome", "named chrome")
            {
                _hudContainer = hudContainer;
            }

            protected override int SnapshotCore()
            {
                HUDManager hud = HUDManager.Instance;
                if (hud == null)
                    return 0;

                Transform root = _hudContainer
                    ? ResolveHudTransform(hud, "HUDContainer")
                    : (hud.playerScreenTexture != null && hud.playerScreenTexture.canvas != null
                        ? hud.playerScreenTexture.canvas.transform
                        : null);
                if (root == null)
                    return 0;

                root.GetComponentsInChildren(true, _graphics);
                return _graphics.Count;
            }

            protected override void VisitCore(CctvHudScanJob<FocusHudScanCandidate> job, int index)
            {
                Graphic graphic = _graphics[index];
                if (graphic == null || graphic.gameObject == null)
                    return;

                Transform transform = graphic.transform;
                if (transform == null)
                    return;
                if (ShouldSkipFocusHudDimTarget(transform))
                    return;

                // Name walk with a per-pass memo instead of building the full path
                // string per Graphic.
                if (!CctvHudDimPrewarm.AnyAncestorNameContainsToken(
                        transform, FocusHudNameTokens, default(FocusHudTransformNameAdapter), job.NameMatchMemo))
                    return;

                StageFocusHudDimTarget(job, transform, preferParent: false);
            }

            internal override void Release()
            {
                _graphics.Clear();
            }
        }

        private sealed class ScreenSpaceScanPhase : FocusHudSceneScanPhase
        {
            private readonly FocusHudCanvasSnapshot _snapshot;
            private Canvas[] _canvases;
            private readonly List<Graphic> _graphics = new List<Graphic>(64);

            internal ScreenSpaceScanPhase(FocusHudCanvasSnapshot snapshot) : base("HudScan.screen-space", "screen-space")
            {
                _snapshot = snapshot;
            }

            // No Canvas snapshot of its own; it walks the one the prompt-canvas
            // phase took earlier in this pass (a canvas destroyed since fails the null check,
            // active/render mode are read at visit time).
            protected override int SnapshotCore()
            {
                _canvases = _snapshot.Canvases;
                return _canvases != null ? _canvases.Length : 0;
            }

            protected override void VisitCore(CctvHudScanJob<FocusHudScanCandidate> job, int index)
            {
                Canvas canvas = _canvases[index];
                if (canvas == null || canvas.gameObject == null || !canvas.gameObject.activeInHierarchy)
                    return;
                if (canvas.renderMode != RenderMode.ScreenSpaceOverlay && canvas.renderMode != RenderMode.ScreenSpaceCamera)
                    return;

                Transform root = canvas.transform;
                if (!ShouldSkipFocusHudDimTarget(root))
                {
                    StageFocusHudDimTarget(job, root, preferParent: false);
                    return;
                }

                // The root encloses a protected UI, so each Graphic under it is hidden through
                // a CanvasGroup on its own object (CCTV adds one where there is none) and joins the
                // shared hold. The replay's skip rules keep every protected root and its ancestors out.
                canvas.GetComponentsInChildren(true, _graphics);
                for (int i = 0; i < _graphics.Count; i++)
                {
                    StageFocusHudDimTarget(job, _graphics[i], preferParent: false);
                }
                _graphics.Clear();
            }

            internal override void Release()
            {
                _canvases = null;
                _snapshot.Canvases = null;
                _graphics.Clear();
            }
        }
    }
}
