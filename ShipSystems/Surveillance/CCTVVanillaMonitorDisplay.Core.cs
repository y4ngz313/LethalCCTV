using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;
using TMPro;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class CCTVVanillaMonitorDisplay
    {
        private const string LowerLeftRootName = "LethalCCTV_LowerLeftCCTVOverlay";
        private const string RigRootName = "LethalCCTV_VanillaMonitorRenderRig";
        // Lower-left large monitor: Cube.001 slot 1, driven by StartOfRound.mapScreen.
        // Lower-right large monitor: Cube.001 slot 2. The separate SingleScreen mesh
        // is the small hydraulics/power monitor above the door controls and must stay vanilla.

        private const int UiRenderLayer = 31;
        private const int MonitorWidth = 768;
        // Matches the 4:3 feed and the vanilla monitor face, so the typography is not
        // compressed horizontally.
        private const int MonitorHeight = 576;
        private const int MonitorRenderScale = 2;
        private const int MonitorRenderWidth = MonitorWidth * MonitorRenderScale;
        private const int MonitorRenderHeight = MonitorHeight * MonitorRenderScale;
        private const float RadarImageRotationDegrees = 0f;
        private const float RadarImageScale = 1.0f;
        // The radar RawImage's logical size on the right monitor. The layout and the operator's
        // directional pick both read it, so the pick measures angles and distances as the player sees them.
        internal const float RadarDisplayHeight = (MonitorHeight - 18f - HeatStripBottom - HeatStripHeight - 6f) * RadarImageScale;
        internal const float RadarDisplayWidth =
            (MonitorHeight - 18f - HeatStripBottom - HeatStripHeight - 6f) * (MonitorWidth - 36f) / (MonitorHeight - 36f) * RadarImageScale;
        private const float ProbeIntervalSeconds = 1.0f;

        private static GameObject _rigRoot;
        private static RenderTexture _leftRenderTexture;
        private static RenderTexture _rightRenderTexture;
        private static Camera _leftCamera;
        private static Camera _rightCamera;
        private static RawImage[] _slotImages;
        private static RawImage _rightRadarImage;
        private static TextMeshProUGUI _rightRadarLabel;
        private static Image _rightHeatStrip;
        private static TextMeshProUGUI _rightHeatStateLabel;
        private static Image[] _rightHeatPips;
        private static Image[] _rightHeatPipEdges;
        private static bool _rightHeatStripSubscribed;

        private static GameObject _lowerLeftRoot;
        private static RawImage _lowerLeftImage;
        private static TextMeshProUGUI _leftCameraLabel;
        private static TextMeshProUGUI _leftPageLabel;
        private static Image _leftSwitchFlashImage;
        private static GameObject _leftReticleRoot;
        private static RectTransform _leftTerminalOverlayRoot;
        private static float _leftSwitchFlashStartedAt;
        private static float _leftSwitchFlashUntil;
        private static string _lastLeftCameraLabel;
        private static string _lastLeftPageLabel;

        // === Screen furniture ===
        // Clock, REC light, framing brackets, status readout and the signal-lost
        // plate. Everything here is composited OUTSIDE the baked feed RT, so none of
        // it picks up the night-vision shader's scanlines or barrel warp — it reads
        // as the DVR's own on-screen display sitting over the picture, which is what
        // a real security monitor looks like.
        private static TextMeshProUGUI _leftClockLabel;
        private static TextMeshProUGUI _leftRecLabel;
        private static TextMeshProUGUI _leftStatusLabel;
        private static GameObject _leftSignalLostRoot;
        private static RawImage _leftSignalLostStatic;
        private static TextMeshProUGUI _leftSignalLostLabel;
        private static Texture2D _signalLostNoiseTexture;
        private static int _signalLostStaticStep;
        private static string _lastLeftClockText;
        private static string _lastLeftStatusText;
        private static string _lastLeftSignalLostText;
        private static bool _lastLeftRecOn;
        private static bool _lastLeftSignalLost;
        // A 1 Hz cycle, lit for the first 55% of it. Sampled from Time.unscaledTime,
        // so it keeps the same phase across a pause and never accumulates drift.
        private const float RecBlinkPeriodSeconds = 1.0f;
        private const float RecBlinkOnFraction = 0.55f;

        // Bind-once screen takeovers (see ScreenBinding). Both visible lower ship
        // monitors are material slots on Cube.001 in the current vanilla wall:
        // lower-left is the map slot, lower-right is the non-map ShipScreen slot.
        private static readonly ScreenBinding _lowerLeftBinding = new ScreenBinding("lower-left");
        private static readonly ScreenBinding _lowerRightBinding = new ScreenBinding("lower-right");
        private static readonly ScreenBinding _lowerRightAuxBinding = new ScreenBinding("lower-right-aux");

        private static bool _suppressionCaptured;
        private static bool _levelDescriptionWasEnabled;
        private static bool _videoReelWasEnabled;
        private static bool _videoReelWasPlaying;
        private static bool _mapScreenWasEnabled;
        private static RawImage _mapScreenRawImage;
        private static Texture _mapScreenRawImageTexture;
        private static Graphic[] _lowerLeftSuppressedGraphics;
        private static bool[] _lowerLeftSuppressedGraphicStates;

        private static bool _cctvModeActive;
        private static float _nextProbeAt;
        // Per-frame Tick reduces to cheap comparisons; everything heavy runs on
        // these cadences. Maintenance = scene lookups / binding / suppression;
        // compositor = the two rig camera renders + blit (a CCTV-monitor refresh
        // rate, intentionally well below the game framerate), paced and bounded by
        // CctvRenderScheduler.
        private const float BindMaintenanceIntervalSeconds = 1.0f;
        private const float DriverRediscoveryIntervalSeconds = 30f;
        private const float FocusedCompositorPassiveIntervalSeconds = 1f / 24f;
        private const float FocusedCompositorInteractiveIntervalSeconds = 1f / 24f;
        private const float RightFocusedCompositorIntervalSeconds = 0.25f;
        private const float RightFocusedIdleCompositorIntervalSeconds = 0.5f;
        private const float VisibleAmbientCompositorIntervalSeconds = 0.5f;
        // Cheap ownership reassertion must run every frame. The vanilla lower-left
        // monitor UI can repaint in Update, and leaving even a short gap lets the
        // map/video feed flash over CCTV. Expensive compositor renders stay on the
        // throttled cadence below.
        private const float ReassertIntervalSeconds = 1.0f;
        private const float FullSuppressionIntervalSeconds = 0.20f;
        private const float FastMaterialVerifyIntervalSeconds = 0.20f;
        private static float _nextBindMaintenanceAt;
        private static StartOfRound _driverSnapshotRound;
        // The round-owned driver registry. Every ManualCameraRenderer the bindings can
        // match, in InstanceID order (the first match wins when several drivers match). Built
        // once per round on a ship-stage gate frame (or on first need), refreshed only by the
        // events that can create a driver, and rescanned natively only when a cached reference
        // is genuinely lost. Arrays are replaced, never edited, so a pending rediscovery batch
        // that still holds the previous array stays valid.
        private static ManualCameraRenderer[] _driverRegistry = Array.Empty<ManualCameraRenderer>();
        private static bool _driverRegistryBuilt;
        private static bool _driverScanPending;
        private static bool _driverScanIsFallback;
        private static int _driverScanNotBeforeFrame;
        private static bool _driverRegistryWasObservable;
        private static int _driverRegistryGateWaitFrames;
        // The fallback is rate limited so an empty or churning ship cannot rescan every frame.
        private const float DriverFallbackMinIntervalSeconds = 5f;
        // Longest the bind maintenance waits for a free ship-stage gate frame before the first
        // need builds the registry itself.
        private const int DriverRegistryGateWaitFramesMax = 90;
        private static int _driverRegistryLastStepFrame = -1;
        // Next time the registry is diffed against the scene so a newly created or activated
        // driver is reached; set by every native scan (30 s).
        private static float _driverSafetyScanAt;
        private const float DriverSafetyScanIntervalSeconds = 30f;
        // The DriverSnapshot.Query / DriverRegistry.Rebuild receipts' query number and
        // the time of the previous native query (also paces the lost-reference fallback).
        // Process-wide and never reset, so the gap spans rounds.
        private static int _driverSnapshotQueryNumber;
        private static float _driverSnapshotLastQueryAt = -1f;
        private static ManualCameraRenderer[] _rediscoverySnapshot;
        private static int _driverRediscoveryMask;
        private static int _driverRediscoveryFrame = -1;
        private static float _driverRediscoveryStartedAt;
        // Tick's view of the frame that last requested a compositor render; the render
        // callbacks run later in the frame (CctvRenderScheduler.Pump) and read these.
        private static bool _scheduledMonitorVisible;
        private static bool _scheduledAllowRadarWork;
        private static float _nextReassertAt;
        private static float _nextFullSuppressionAt;
        private static float _nextFastMaterialVerifyAt;
        private static bool _forceFastMaterialVerify;
        private static bool _compositorDirty = true;
        private static bool _rightCompositorDirty = true;
        private static float _lastCompositorRenderAt;
        private static bool _wasMonitorVisible;
        private static bool _bindMaintenancePending;
        private static long _suppressedUnobservedBindMaintenancePasses;
        private static float _nextBindMaintenanceSuppressionReportAt;
        private static bool _bindMaintenanceGateLogged;
        private static bool _bindMaintenanceResumeLogged;
        // Proof the observability gate in ShouldRequestCompositor fires: a nonzero count is
        // the repaints that would have run where nobody could see them.
        private static long _suppressedUnobservedRepaints;
        private static float _nextSuppressionReportAt;
        private const float SuppressionReportIntervalSeconds = 30f;
        private static bool _powerBlanked;
        private static bool _targetOutlinesActive;
        private static bool _diagnosticsDumped;
        private static bool _loggedWaitingForTarget;
        private static bool _loggedCreated;
        private static bool _loggedLeftMissing;
        private static bool _loggedRightMissing;
        private static bool _loggedPinningMapVideo;
        private static bool _loggedMapCameraFrozenOff;
        private const float LeftSwitchFlashDurationSeconds = 0.075f;
        private const float LeftSwitchTotalDurationSeconds = 0.18f;

        private static void ResetDriverDiscovery()
        {
            _driverRegistry = Array.Empty<ManualCameraRenderer>();
            _driverRegistryBuilt = false;
            _driverScanPending = false;
            _driverScanIsFallback = false;
            _driverScanNotBeforeFrame = 0;
            _driverRegistryWasObservable = false;
            _driverRegistryGateWaitFrames = 0;
            _rediscoverySnapshot = null;
            _driverRediscoveryMask = 0;
            _driverRediscoveryFrame = -1;
            _driverRediscoveryStartedAt = 0f;
        }

        private static void EnsureDriverDiscoveryRound()
        {
            StartOfRound round = StartOfRound.Instance;
            if (ReferenceEquals(_driverSnapshotRound, round))
                return;
            _driverSnapshotRound = round;
            ResetDriverDiscovery();
            _lowerLeftBinding.Restore();
            _lowerRightBinding.Restore();
            _lowerRightAuxBinding.Restore();
            _nextBindMaintenanceAt = 0f;
        }

        /// <summary>Drops the in-flight rediscovery batch; the registry itself is untouched.</summary>
        private static void DropDriverRediscoveryBatch()
        {
            _rediscoverySnapshot = null;
            _driverRediscoveryMask = 0;
            _driverRediscoveryStartedAt = 0f;
        }

        private enum DriverScanKind
        {
            /// <summary>The once-per-round build on a free ship-stage gate frame.</summary>
            Build,
            /// <summary>A caller needed the registry before the build stage ran.</summary>
            FirstNeed,
            /// <summary>A GI wall rebuild repointed a driver under a binding.</summary>
            Event,
            /// <summary>A cached driver reference was lost (destroyed) or the registry is empty.</summary>
            Fallback,
        }

        /// <summary>
        /// The drivers the bindings can match, in InstanceID order. No scene scan on this path
        /// once the round's registry is built; a lost reference only schedules the fallback scan
        /// for a later frame (see <see cref="StepDriverRegistry"/>) and the lost entries are
        /// pruned from what this call returns.
        /// </summary>
        private static ManualCameraRenderer[] GetDriverSnapshot()
        {
            EnsureDriverDiscoveryRound();
            if (!_driverRegistryBuilt)
            {
                ScanDriverRegistry(DriverScanKind.FirstNeed);
                return _driverRegistry;
            }

            ManualCameraRenderer[] registry = _driverRegistry;
            if (registry.Length == 0)
            {
                NoteDriverLost();
                return registry;
            }

            for (int i = 0; i < registry.Length; i++)
            {
                if (registry[i] != null)
                    continue;
                PruneLostDrivers();
                NoteDriverLost();
                break;
            }
            return _driverRegistry;
        }

        private static void PruneLostDrivers()
        {
            ManualCameraRenderer[] registry = _driverRegistry;
            int alive = 0;
            for (int i = 0; i < registry.Length; i++)
            {
                if (registry[i] != null)
                    alive++;
            }

            if (alive == registry.Length)
                return;

            var pruned = new ManualCameraRenderer[alive];
            int at = 0;
            for (int i = 0; i < registry.Length; i++)
            {
                if (registry[i] != null)
                    pruned[at++] = registry[i];
            }
            _driverRegistry = pruned;
        }

        private static void ScheduleDriverScan(bool fallback)
        {
            if (!_driverRegistryBuilt)
                return; // The build stage or the first need scans anyway.
            _driverScanPending = true;
            _driverScanIsFallback |= fallback;
            // Never the frame that noticed it: that may be the first visible compositor frame.
            int notBefore = Time.frameCount + 1;
            if (notBefore > _driverScanNotBeforeFrame)
                _driverScanNotBeforeFrame = notBefore;
        }

        private static void NoteDriverLost() => ScheduleDriverScan(fallback: true);

        /// <summary>
        /// A GI wall rebuild repointed a driver under a binding: put the known driver in the
        /// registry now (no scan) and rebuild the registry on a later hidden gate frame.
        /// </summary>
        private static void NoteDriverRepointed(ManualCameraRenderer driver)
        {
            if (!_driverRegistryBuilt || driver == null)
                return;
            RegisterKnownDriver(driver);
            ScheduleDriverScan(fallback: false);
        }

        private static void RegisterKnownDriver(ManualCameraRenderer driver)
        {
            if (driver == null || !driver.gameObject.activeInHierarchy)
                return;

            ManualCameraRenderer[] registry = _driverRegistry;
            int id = driver.GetInstanceID();
            int insertAt = registry.Length;
            for (int i = 0; i < registry.Length; i++)
            {
                ManualCameraRenderer known = registry[i];
                if (known == null)
                    continue;
                if (ReferenceEquals(known, driver))
                    return;
                if (insertAt == registry.Length && known.GetInstanceID() > id)
                    insertAt = i;
            }

            var grown = new ManualCameraRenderer[registry.Length + 1];
            Array.Copy(registry, 0, grown, 0, insertAt);
            grown[insertAt] = driver;
            Array.Copy(registry, insertAt, grown, insertAt + 1, registry.Length - insertAt);
            _driverRegistry = grown;
        }

        /// <summary>
        /// The one native scene query. InstanceID order decides which driver wins when
        /// several match.
        /// </summary>
        private static void ScanDriverRegistry(DriverScanKind kind)
        {
            bool fallback = kind == DriverScanKind.Fallback;
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            long receiptStartedAt = CctvChildTiming.Start();
            ManualCameraRenderer[] found;
            try
            {
                found = UnityEngine.Object.FindObjectsByType<ManualCameraRenderer>(
                    FindObjectsInactive.Exclude, FindObjectsSortMode.InstanceID);
            }
            catch { found = Array.Empty<ManualCameraRenderer>(); }
            if (fallback)
            {
                RecordBindMaintenanceStep(
                    "CCTVVanillaMonitorDisplay.BindMaintenance.DriverSnapshot", startedAt);
            }

            bool membershipChanged = _driverRegistryBuilt && !SameDrivers(_driverRegistry, found);
            int frame = Time.frameCount;
            _driverRegistry = found;
            _driverRegistryBuilt = true;
            _driverScanPending = false;
            _driverScanIsFallback = false;
            _driverRegistryGateWaitFrames = 0;
            // One receipt per native query (elapsed, driver count, query number, gap
            // since the previous query), so a capture can prove how rarely the scene is scanned.
            _driverSnapshotQueryNumber++;
            float now = Time.unscaledTime;
            if (receiptStartedAt != 0L)
            {
                string sinceLast = _driverSnapshotLastQueryAt < 0f
                    ? "first"
                    : $"{now - _driverSnapshotLastQueryAt:0.0}s";
                if (fallback)
                {
                    CctvChildTiming.RecordReceipt(
                        "CCTVVanillaMonitorDisplay.DriverSnapshot.Query", receiptStartedAt, found.Length,
                        $"batch={_driverSnapshotQueryNumber} frame={frame} sinceLast={sinceLast}");
                }
                else
                {
                    CctvChildTiming.RecordReceipt(
                        "CCTVVanillaMonitorDisplay.DriverRegistry.Rebuild", receiptStartedAt, found.Length,
                        $"reason={kind} batch={_driverSnapshotQueryNumber} frame={frame} sinceLast={sinceLast}");
                }
            }
            _driverSnapshotLastQueryAt = now;
            _driverSafetyScanAt = now + DriverSafetyScanIntervalSeconds;

            // A driver the bindings have not seen yet: let the next maintenance pass match it
            // instead of waiting out the 30 s rediscovery cadence.
            if (membershipChanged)
            {
                _lowerLeftBinding.MarkDriverRediscoveryDue();
                _lowerRightBinding.MarkDriverRediscoveryDue();
                _lowerRightAuxBinding.MarkDriverRediscoveryDue();
                _nextBindMaintenanceAt = 0f;
            }
        }

        private static bool SameDrivers(ManualCameraRenderer[] a, ManualCameraRenderer[] b)
        {
            if (a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (!ReferenceEquals(a[i], b[i]))
                    return false;
            }
            return true;
        }

        private static bool TryRunDriverScanStage(DriverScanKind kind)
        {
            if (!ShipStageGate.TryBegin(out long gateStartedAt))
                return false;
            ScanDriverRegistry(kind);
            ShipStageGate.End(ShipStageGate.DriverRegistry, gateStartedAt, didWork: true);
            return true;
        }

        /// <summary>
        /// Per-tick registry upkeep, before the bind maintenance. Builds the round's registry on
        /// its own ship-stage gate frame; runs a pending rebuild or fallback on a later gate frame
        /// and never on the first observable frame. Returns whether the bind maintenance may run
        /// this frame (it waits out the build frame and, up to a cap, a busy gate).
        /// </summary>
        private static bool StepDriverRegistry(bool observable)
        {
            // Any frame after one that did not step the registry (power blackout, purchase loss,
            // CCTV mode off, early return in Tick) counts as first observable too: the cached
            // observation from before the gap says nothing about the frame the player sees next.
            bool steppedLastFrame = _driverRegistryLastStepFrame == Time.frameCount - 1;
            _driverRegistryLastStepFrame = Time.frameCount;
            bool firstObservable = observable && (!_driverRegistryWasObservable || !steppedLastFrame);
            _driverRegistryWasObservable = observable;

            if (!_driverRegistryBuilt)
            {
                if (TryRunDriverScanStage(DriverScanKind.Build))
                    return false;
                // Gate busy with another ship stage; past the cap the first need builds it.
                return ++_driverRegistryGateWaitFrames > DriverRegistryGateWaitFramesMax;
            }

            // Safety diff scan: a driver created or activated after the build is in no
            // cache, so the registry rescans on a 30 s cadence while the monitor wall is
            // observable, on a gate frame that is not the first observable one, and the
            // scan's diff makes the bindings match any newcomer. While unobserved (player
            // outdoors or inside the facility) both scheduling and execution wait so the
            // ~20 ms FindObjectsByType query never hitches movement away from the ship (#2166).
            if (CctvUnmannedPerfPolicy.ShouldScheduleDriverSafetyScan(
                _driverScanPending, observable, Time.unscaledTime, _driverSafetyScanAt))
            {
                ScheduleDriverScan(fallback: false);
            }

            if (!CctvUnmannedPerfPolicy.ShouldRunPendingDriverScan(
                _driverScanPending, observable, firstObservable, Time.frameCount, _driverScanNotBeforeFrame))
            {
                return true;
            }

            if (_driverScanIsFallback &&
                _driverSnapshotLastQueryAt >= 0f &&
                Time.unscaledTime - _driverSnapshotLastQueryAt < DriverFallbackMinIntervalSeconds)
                return true;

            return !TryRunDriverScanStage(
                _driverScanIsFallback ? DriverScanKind.Fallback : DriverScanKind.Event);
        }

        private static void QueueDriverRediscovery(float now)
        {
            // Keep a pending batch's snapshot through look-away frames. When any
            // screen is due, rediscover every bound screen from one fresh scene snapshot.
            if (_driverRediscoveryMask != 0 ||
                (!_lowerLeftBinding.IsDriverRediscoveryDue(now) &&
                 !_lowerRightBinding.IsDriverRediscoveryDue(now) &&
                 !_lowerRightAuxBinding.IsDriverRediscoveryDue(now)))
                return;

            // Registry lookups only: the scene is never scanned here.
            _rediscoverySnapshot = GetDriverSnapshot();
            _driverRediscoveryStartedAt = now;
            _driverRediscoveryMask =
                (_lowerLeftBinding.IsBound ? 1 : 0) |
                (_lowerRightBinding.IsBound ? 2 : 0) |
                (_lowerRightAuxBinding.IsBound ? 4 : 0);
        }

        private static bool StepDriverRediscovery()
        {
            if (_driverRediscoveryMask == 0 || _driverRediscoveryFrame == Time.frameCount)
                return false;
            _driverRediscoveryFrame = Time.frameCount;
            int bit = (_driverRediscoveryMask & 1) != 0 ? 1 :
                (_driverRediscoveryMask & 2) != 0 ? 2 : 4;
            ScreenBinding binding = bit == 1 ? _lowerLeftBinding :
                bit == 2 ? _lowerRightBinding : _lowerRightAuxBinding;
            string timer = bit == 1 ? "CCTVVanillaMonitorDisplay.BindMaintenance.RediscoverDrivers.lowerLeft" :
                bit == 2 ? "CCTVVanillaMonitorDisplay.BindMaintenance.RediscoverDrivers.lowerRight" :
                "CCTVVanillaMonitorDisplay.BindMaintenance.RediscoverDrivers.lowerRightAux";
            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            bool changed = binding.RediscoverDrivers(_driverRediscoveryStartedAt, _rediscoverySnapshot);
            RecordBindMaintenanceStep(timer, startedAt);
            _driverRediscoveryMask &= ~bit;
            if (_driverRediscoveryMask == 0)
                _rediscoverySnapshot = null;
            return changed;
        }

        // One owned screen slot: bind-once material takeover with cheap re-assertion,
        // following LGUMonitorTakeover's save/override/restore pattern scoped to a
        // single renderer+slot. sharedMaterials is used throughout — the .materials
        // getter instantiates every slot and allocates a fresh array per call, which
        // is exactly the per-frame churn this avoids. Saves/restores only its own
        // slot so multiple bindings can coexist on one renderer (left + aux share
        // Cube.001).
        private sealed class ScreenBinding
        {
            private readonly string _label;
            private readonly System.Collections.Generic.List<(ManualCameraRenderer driver, bool wasEnabled)> _disabledDrivers =
                new System.Collections.Generic.List<(ManualCameraRenderer, bool)>();
            private MeshRenderer _renderer;
            private int _materialIndex = -1;
            private Material _savedSlotMaterial;
            private Material _runtimeMaterial;
            private Material[] _ownedSharedMaterials;
            private readonly List<Material> _scratchSharedMaterials = new List<Material>(8);
            private float _nextDriverRediscoveryAt;
            // Set when this binding owns a screen on GeneralImprovements'
            // replacement monitor wall instead of a slot on the vanilla Cube.001.
            // Changes three things: the runtime material is synthesized rather than
            // cloned from GI's blank-screen material, driver suppression also matches
            // the specific ManualCameraRenderer GI pointed at the screen, and material
            // reassertion stands down whenever GI reports its wall unpowered.
            private bool _isGeneralImprovementsScreen;
            // Set when the GI screen this binding owns is GI's MAP screen
            // (Monitors/BigMiddle/MScreen), which is not one of MonitorsAPI.AllMonitors and
            // therefore has no GI adoption path. See StandDownForGeneralImprovementsPower.
            private bool _isGeneralImprovementsMapScreen;
            private ManualCameraRenderer _identityDriver;

            internal ScreenBinding(string label)
            {
                _label = label;
            }

            internal bool IsBound => _renderer != null && _materialIndex >= 0;
            internal MeshRenderer Renderer => _renderer;
            internal int MaterialIndex => _materialIndex;
            internal bool IsGeneralImprovementsScreen => _isGeneralImprovementsScreen;
            internal bool IsGeneralImprovementsMapScreen => _isGeneralImprovementsScreen && _isGeneralImprovementsMapScreen;

            /// <summary>
            /// True while GI owns this screen's power state and currently has it off. GI's
            /// <c>Monitors.TogglePower(false)</c> writes its blank-screen material over every
            /// screen on the wall; re-applying ours at the 0.2s verify cadence would fight
            /// that toggle forever and leave one screen lit in a dark wall. Driver
            /// suppression keeps running either way — it is not a material write.
            ///
            /// The MAP screen is explicitly excluded. <c>Monitors.TogglePower</c> walks
            /// <c>MonitorsAPI.AllMonitors</c> only, and <c>_mapRenderer</c> is not in it, so
            /// <c>MonitorsAPI.PoweredOn</c> says nothing about the map surface. GI repaints it
            /// from a different place entirely — the <c>SwitchScreenOn</c> prefix calling
            /// <c>Monitors.UpdateMapMaterial(on ? onScreenMat : offScreenMat)</c>, a bare
            /// <c>sharedMaterial</c> write with no OverwrittenMaterial adoption behind it. So
            /// standing down there would hand our feed's surface to GI's map material and
            /// never take it back. While we own the map screen we always re-assert; the 0.2s
            /// FastMaterialVerify pass (ReassertFast) sees slot 0 no longer holding our
            /// runtime material and rewrites the owned array, and the 1s Reassert is the
            /// backstop. The button prefix in CCTVMonitorModePatches keeps the common case
            /// from happening at all.
            /// </summary>
            private bool StandDownForGeneralImprovementsPower =>
                _isGeneralImprovementsScreen &&
                !_isGeneralImprovementsMapScreen &&
                !GeneralImprovementsMonitorCompat.MonitorsPoweredOn();

            /// <summary>
            /// Ship-wide Contracted presentations own every visible monitor
            /// surface. CCTV keeps its producer cameras quiescent but performs
            /// no material writes until the coordinated scope closes.
            /// </summary>
            private static bool StandDownForCoordinatedPresentation =>
                CCTVShipSystemsBridge.IsExternalMonitorTakeoverActive() ||
                CCTVShipSystemsBridge.IsQuotaPresentationActive();

            internal bool OwnsDriver(ManualCameraRenderer driver)
            {
                if (driver == null)
                    return false;

                for (int i = 0; i < _disabledDrivers.Count; i++)
                {
                    if (_disabledDrivers[i].driver == driver)
                        return true;
                }

                if (_identityDriver != null && driver == _identityDriver)
                    return true;

                return IsBound && (driver.mesh == _renderer || driver.mesh2 == _renderer);
            }

            internal bool Bind(
                MeshRenderer renderer,
                int materialIndex,
                Texture texture,
                bool generalImprovementsScreen = false,
                ManualCameraRenderer identityDriver = null,
                bool generalImprovementsMapScreen = false)
            {
                EnsureDriverDiscoveryRound();
                if (renderer == null || texture == null || materialIndex < 0)
                    return false;
                if (_renderer == renderer && _materialIndex == materialIndex)
                {
                    _isGeneralImprovementsMapScreen = generalImprovementsScreen && generalImprovementsMapScreen;

                    // GI rebuilds MonitorGroup on every StartOfRound.Start, so a screen's
                    // driver can be repointed under a binding that is otherwise unchanged.
                    if (identityDriver != null && _identityDriver != identityDriver)
                    {
                        _identityDriver = identityDriver;
                        DropDriverRediscoveryBatch();
                        NoteDriverRepointed(identityDriver);
                        TrackIdentityDriver();
                        _nextDriverRediscoveryAt = 0f;
                    }
                    return Reassert();
                }

                DropDriverRediscoveryBatch();
                Restore();

                Material[] materials = renderer.sharedMaterials;
                if (materialIndex >= materials.Length || materials[materialIndex] == null)
                    return false;

                // A slot the quota ceremony currently holds must not be captured
                // as an "original" — restoring it later would write a material the
                // ceremony has since destroyed. Bind maintenance retries within a
                // second of the scope closing.
                if (IsCeremonyHeldMaterial(materials[materialIndex]))
                    return false;

                _renderer = renderer;
                _materialIndex = materialIndex;
                _isGeneralImprovementsScreen = generalImprovementsScreen;
                _isGeneralImprovementsMapScreen = generalImprovementsScreen && generalImprovementsMapScreen;
                _identityDriver = identityDriver;
                _savedSlotMaterial = materials[materialIndex];
                _runtimeMaterial = generalImprovementsScreen
                    ? CreateGeneralImprovementsScreenMaterial(_label, _savedSlotMaterial)
                    : new Material(_savedSlotMaterial)
                    {
                        name = _savedSlotMaterial.name + "_LethalCCTV_" + _label
                    };
                ApplyTextureToMaterial(_runtimeMaterial, texture);
                materials[materialIndex] = _runtimeMaterial;
                _ownedSharedMaterials = materials;
                renderer.sharedMaterials = materials;

                DisableDrivers(GetDriverSnapshot());
                ScheduleNextDriverRediscovery(Time.unscaledTime);
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] CCTV {_label} monitor bound to {GetPath(renderer.transform)} materialIndex={materialIndex}" +
                    (generalImprovementsScreen
                        ? _isGeneralImprovementsMapScreen
                            ? " (GeneralImprovements MAP screen)"
                            : " (GeneralImprovements screen)"
                        : string.Empty) +
                    "; hydraulic door monitor untouched.");
                return true;
            }

            /// <summary>
            /// Builds the material CCTV paints onto a GeneralImprovements screen.
            ///
            /// The vanilla path clones the slot material because the Cube.001 slots already
            /// carry the ShipScreen unlit setup CCTV wants. GI's screens instead sit on its
            /// own blank-screen / text-render materials, whose shader and keyword state are
            /// an implementation detail of GI's asset bundle — cloning one and hoping
            /// <c>_UnlitColorMap</c> exists is exactly the guess OpenBodyCams avoids. Build a
            /// plain HDRP/Unlit emissive material instead, the same shape OpenBodyCams uses
            /// for its own monitor output, and only fall back to cloning if HDRP/Unlit cannot
            /// be resolved at all.
            /// </summary>
            private static Material CreateGeneralImprovementsScreenMaterial(string label, Material fallbackTemplate)
            {
                Shader unlit = Shader.Find("HDRP/Unlit");

                if (unlit == null)
                {
                    SurveillanceBootstrap.Log?.LogWarning(
                        "[LethalCCTV] HDRP/Unlit was not found; falling back to cloning the GeneralImprovements " +
                        $"screen material for the {label} monitor.");
                    return new Material(fallbackTemplate)
                    {
                        name = fallbackTemplate.name + "_LethalCCTV_" + label
                    };
                }

                var material = new Material(unlit) { name = "LethalCCTV_" + label + "_GIScreen" };
                if (material.HasProperty("_AlbedoAffectEmissive"))
                    material.SetFloat("_AlbedoAffectEmissive", 1f);
                if (material.HasProperty("_EmissiveColor"))
                    material.SetColor("_EmissiveColor", Color.white);
                return material;
            }

            // 1 Hz maintenance: put our material back if vanilla stole the slot, and
            // keep the already-known drivers off. No scene scans on this path.
            internal bool Reassert()
            {
                if (!IsBound || _runtimeMaterial == null)
                    return false;

                if (StandDownForCoordinatedPresentation || StandDownForGeneralImprovementsPower)
                {
                    DisableTrackedDriverCameras();
                    return false;
                }

                Material[] materials = _renderer.sharedMaterials;
                if (_materialIndex >= materials.Length)
                    return false;

                bool changed = false;
                if (materials[_materialIndex] != _runtimeMaterial &&
                    !IsCeremonyHeldMaterial(materials[_materialIndex]))
                {
                    materials[_materialIndex] = _runtimeMaterial;
                    _renderer.sharedMaterials = materials;
                    _ownedSharedMaterials = materials;
                    changed = true;
                }

                for (int i = 0; i < _disabledDrivers.Count; i++)
                {
                    ManualCameraRenderer driver = _disabledDrivers[i].driver;
                    if (driver == null)
                        continue;
                    if (driver.enabled)
                    {
                        driver.enabled = false;
                        changed = true;
                    }
                    changed |= DisableDriverCamera(driver);
                }

                return changed;
            }

            internal void ReassertFast(bool verifyMaterial)
            {
                if (!IsBound || _runtimeMaterial == null)
                    return;

                if (StandDownForCoordinatedPresentation || StandDownForGeneralImprovementsPower)
                {
                    DisableTrackedDriverCameras();
                    return;
                }

                if (verifyMaterial && !IsRuntimeMaterialStillAssigned(out Material currentSlotMaterial))
                {
                    // The quota ceremony borrowed this slot; leave its clone in
                    // place and keep only the driver suppression running (the
                    // ceremony suspends the producer itself and wants it off).
                    if (IsCeremonyHeldMaterial(currentSlotMaterial))
                    {
                        DisableTrackedDriverCameras();
                        return;
                    }

                    if (_ownedSharedMaterials != null &&
                        _materialIndex >= 0 &&
                        _materialIndex < _ownedSharedMaterials.Length &&
                        _ownedSharedMaterials[_materialIndex] == _runtimeMaterial)
                    {
                        try { _renderer.sharedMaterials = _ownedSharedMaterials; }
                        catch
                        {
                            Reassert();
                            return;
                        }
                    }
                    else
                    {
                        Reassert();
                        return;
                    }
                }

                DisableTrackedDriverCameras();
            }

            private bool IsRuntimeMaterialStillAssigned(out Material currentSlotMaterial)
            {
                currentSlotMaterial = null;
                if (!IsBound || _runtimeMaterial == null)
                    return false;

                _scratchSharedMaterials.Clear();
                _renderer.GetSharedMaterials(_scratchSharedMaterials);
                if (_materialIndex < 0 || _materialIndex >= _scratchSharedMaterials.Count)
                    return false;

                currentSlotMaterial = _scratchSharedMaterials[_materialIndex];
                return currentSlotMaterial == _runtimeMaterial;
            }

            private void DisableTrackedDriverCameras()
            {
                for (int i = 0; i < _disabledDrivers.Count; i++)
                {
                    ManualCameraRenderer driver = _disabledDrivers[i].driver;
                    if (driver == null)
                    {
                        _disabledDrivers.RemoveAt(i--);
                        _nextDriverRediscoveryAt = 0f;
                        _nextBindMaintenanceAt = 0f;
                        DropDriverRediscoveryBatch();
                        NoteDriverLost();
                        continue;
                    }
                    if (driver.enabled)
                        driver.enabled = false;
                    DisableDriverCamera(driver);
                }
            }

            /// <summary>Makes the next maintenance pass match this screen against the registry.</summary>
            internal void MarkDriverRediscoveryDue()
            {
                _nextDriverRediscoveryAt = 0f;
            }

            internal bool IsDriverRediscoveryDue(float now)
            {
                return IsBound && (_nextDriverRediscoveryAt <= 0f || now >= _nextDriverRediscoveryAt);
            }

            internal bool RediscoverDrivers(float batchStartedAt, ManualCameraRenderer[] cameras)
            {
                if (!IsBound)
                    return false;

                // All screens share the batch deadline despite stepping on different frames.
                ScheduleNextDriverRediscovery(batchStartedAt);
                return DisableDrivers(cameras);
            }

            private void ScheduleNextDriverRediscovery(float now)
            {
                _nextDriverRediscoveryAt = now + DriverRediscoveryIntervalSeconds;
            }

            // Disable EVERY ManualCameraRenderer that paints this renderer (via mesh
            // or mesh2) — a single survivor reasserts its camera RT on the very next
            // Update and wins (TakeoverManager pass E lesson). Scan runs only at bind
            // time and on the slow rediscovery cadence. The hydraulic door monitor's
            // MCR never matches our renderers.
            private bool DisableDrivers(ManualCameraRenderer[] cameras)
            {
                // On GeneralImprovements' wall the mesh-identity sweep below is not
                // enough on its own. GI repoints the ExternalCam/InternalCam driver's `mesh`
                // at the new screen while building MonitorGroup, so whether the sweep sees it
                // depends on winning a race with GI's rebuild. The compat bridge resolves the
                // same driver from GI's assignment for this screen index instead, by scene
                // identity ("Cameras/FrontDoorSecurityCam/SecurityCamera" /
                // "Cameras/ShipCamera"). Tracking it here puts it through the same
                // disable/restore bookkeeping as a mesh-matched driver.
                bool changed = TrackIdentityDriver();

                for (int i = 0; i < cameras.Length; i++)
                {
                    ManualCameraRenderer camera = cameras[i];
                    if (camera == null || (camera.mesh != _renderer && camera.mesh2 != _renderer))
                        continue;

                    bool alreadyTracked = false;
                    for (int j = 0; j < _disabledDrivers.Count; j++)
                    {
                        if (_disabledDrivers[j].driver == camera)
                        {
                            alreadyTracked = true;
                            break;
                        }
                    }

                    if (alreadyTracked)
                    {
                        changed |= DisableDriver(camera);
                        continue;
                    }

                    _disabledDrivers.Add((camera, camera.enabled));
                    changed = true;
                    changed |= DisableDriver(camera);
                    SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] Disabled ManualCameraRenderer on {GetPath(camera.transform)} while CCTV owns the {_label} monitor.");
                }

                return changed;
            }

            /// <summary>
            /// Adds the GI-resolved driver for this screen to the tracked set, if it is not
            /// already there through a mesh match. Returns true if anything changed.
            /// </summary>
            private bool TrackIdentityDriver()
            {
                ManualCameraRenderer driver = _identityDriver;
                if (driver == null)
                    return false;

                for (int i = 0; i < _disabledDrivers.Count; i++)
                {
                    if (_disabledDrivers[i].driver == driver)
                        return DisableDriver(driver);
                }

                _disabledDrivers.Add((driver, driver.enabled));
                DisableDriver(driver);
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] Disabled ManualCameraRenderer on {GetPath(driver.transform)} by driver identity " +
                    $"while CCTV owns the {_label} GeneralImprovements screen.");
                return true;
            }

            private static bool DisableDriver(ManualCameraRenderer driver)
            {
                if (driver == null)
                    return false;

                bool changed = false;
                if (driver.enabled)
                {
                    driver.enabled = false;
                    changed = true;
                }

                return changed | DisableDriverCamera(driver);
            }

            // Disabling an MCR component freezes whatever Camera.enabled state its
            // Update last wrote. Frozen-TRUE means an extra full HDRP render EVERY
            // frame for a screen we now own — seen as the vanilla MapCamera left
            // rendering through the whole CCTV focus session. The
            // re-enabled MCR re-manages cam.enabled itself on the first Update after
            // Restore, so no saved state is needed here.
            private static bool DisableDriverCamera(ManualCameraRenderer driver)
            {
                if (driver == null)
                    return false;

                bool changed = false;
                try
                {
                    if (driver.cam != null && driver.cam.enabled)
                    {
                        driver.cam.enabled = false;
                        changed = true;
                        SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] Disabled frozen-on camera '{driver.cam.name}' of suppressed ManualCameraRenderer {GetPath(driver.transform)}.");
                    }
                    if (driver.mapCamera != null && driver.mapCamera != driver.cam && driver.mapCamera.enabled)
                    {
                        driver.mapCamera.enabled = false;
                        changed = true;
                        SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] Disabled frozen-on map camera '{driver.mapCamera.name}' of suppressed ManualCameraRenderer {GetPath(driver.transform)}.");
                    }
                }
                catch { }
                return changed;
            }

            internal bool Restore()
            {
                bool changed = false;
                if (_renderer != null && _savedSlotMaterial != null)
                {
                    Material[] materials = _renderer.sharedMaterials;
                    if (_materialIndex >= 0 &&
                        _materialIndex < materials.Length &&
                        materials[_materialIndex] == _runtimeMaterial)
                    {
                        materials[_materialIndex] = _savedSlotMaterial;
                        _renderer.sharedMaterials = materials;
                        changed = true;
                    }
                }

                for (int i = 0; i < _disabledDrivers.Count; i++)
                {
                    var (driver, wasEnabled) = _disabledDrivers[i];
                    if (driver != null)
                    {
                        if (driver.enabled != wasEnabled)
                            changed = true;
                        driver.enabled = wasEnabled;
                    }
                }
                _disabledDrivers.Clear();

                if (_runtimeMaterial != null)
                {
                    UnityEngine.Object.Destroy(_runtimeMaterial);
                    changed = true;
                }
                _runtimeMaterial = null;
                _renderer = null;
                _materialIndex = -1;
                _savedSlotMaterial = null;
                _ownedSharedMaterials = null;
                _nextDriverRediscoveryAt = 0f;
                _isGeneralImprovementsScreen = false;
                _isGeneralImprovementsMapScreen = false;
                _identityDriver = null;
                return changed;
            }
        }

    }
}
