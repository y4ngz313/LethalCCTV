using System.Collections.Generic;
using DunGen;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Facility.Mainframe;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// #1741 Y1: the tile reaction at a camera lock, on every peer. The host's lock
    /// (<see cref="CctvSecurityCameraState.SightingLockUntil"/>, copied into every client's state
    /// from the carrier's sighting list) is edge-detected here by the same code on host and clients.
    /// A new lock flickers the camera tile's powered lights for
    /// <see cref="CctvTripTileReactionModel.FlickerSeconds"/> and holds the nearest light bar (the
    /// camera's tile or a doorway neighbour) steady red until the lock ends. The first tick after a
    /// round reset or the carrier's arrival, and a camera's first sighting on this peer, adopt a
    /// running lock without the flicker: the bar shows red for the remainder only. A lock whose bar
    /// is not built yet (a late joiner's bars spawn over several frames after its cameras register)
    /// picks its bar when one registers, while the lock runs.
    ///
    /// The flicker reuses the siren blackout's light path (<see cref="CctvSecurityLightPulse"/>): the
    /// same capture of enable, intensity and animator "on", restored exactly. It is skipped while a
    /// pulse holds the lights, the siren runs, or the facility power is off; the pulse and vanilla's
    /// TurnOnAllLights end it with an exact restore first (<see cref="EndFlicker"/>), so neither
    /// captures a flickered-off light. Allocates only at a lock edge.
    /// </summary>
    internal static class CctvTripTileReaction
    {
        // #1741 Y1 N1: vanilla's TurnOnAllLights switches the powered-light animators over ~0.1-0.15 s
        // (RoundManager.turnOnLights); a flicker captured inside that sweep would record lights it had
        // not reached yet and write them back in the old state.
        private const float LightsSwitchSettleSeconds = 0.5f;

        // Per camera index: the last lock this peer reacted to (or saw, for a camera's first tick).
        private static readonly Dictionary<int, float> ReactedLocks = new Dictionary<int, float>();
        private static readonly List<BarLock> BarLocks = new List<BarLock>();
        private static readonly CctvTripTileReactionModel.CaptureLedger<Light, CctvSecurityLightPulse.LightState> FlickerLights =
            new CctvTripTileReactionModel.CaptureLedger<Light, CctvSecurityLightPulse.LightState>();
        private static readonly CctvTripTileReactionModel.CaptureLedger<Animator, CctvSecurityLightPulse.AnimatorState> FlickerAnimators =
            new CctvTripTileReactionModel.CaptureLedger<Animator, CctvSecurityLightPulse.AnimatorState>();
        private static readonly List<CctvTripTileReactionModel.BarCandidate> BarCandidates =
            new List<CctvTripTileReactionModel.BarCandidate>();
        private static readonly List<InteriorAlarmFixture> BarCandidateFixtures = new List<InteriorAlarmFixture>();
        private static readonly HashSet<int> NeighbourTileIds = new HashSet<int>();
        // Locks whose camera had no registered bar to pick yet; retried when the bar registry changes.
        private static readonly List<PendingBar> PendingBars = new List<PendingBar>();
        private static int _pendingBarsVersion = -1;

        // Local unscaled time of the flicker's start; -1 when none runs.
        private static float _flickerStartedAt = -1f;
        // The animator phase last written: -1 none yet, 0 off, 1 on.
        private static int _flickerPhase = -1;
        private static bool _adoptPending = true;
        private static MainframeSupport _seenCarrier;
        // Local unscaled time of the last lights switch that went through; -1 none yet.
        private static float _lightsSwitchedAt = -1f;

        /// <summary>Every peer, every frame, from <see cref="CctvSupportTickDriver"/>.</summary>
        internal static void Tick()
        {
            TickFlicker(Time.unscaledTime);

            MainframeSupport carrier = MainframeSupport.Active;
            if (!ReferenceEquals(carrier, _seenCarrier))
            {
                _seenCarrier = carrier;
                // A late joiner's carrier arrives with the host's running locks already in it.
                if (carrier != null)
                    _adoptPending = true;
            }

            bool adoptAll = _adoptPending;
            _adoptPending = false;

            IReadOnlyList<CctvSecurityCameraState> cameras = CctvSecurityCameraRegistry.RegisteredCameras;
            float serverNow = CctvSecurityDirector.SecurityTimeSeconds();
            TickBarLocks(cameras, serverNow);
            TickPendingBars(cameras, serverNow);

            for (int i = 0; i < cameras.Count; i++)
            {
                CctvSecurityCameraState state = cameras[i];
                if (state == null)
                    continue;

                int index = state.CameraIndex;
                float lockUntil = state.SightingLockUntil;
                bool seen = ReactedLocks.TryGetValue(index, out float reacted);
                CctvTripTileReactionModel.LockEdge edge =
                    CctvTripTileReactionModel.ClassifyLock(seen, reacted, lockUntil, serverNow, adoptAll);
                if (!seen || edge != CctvTripTileReactionModel.LockEdge.None)
                    ReactedLocks[index] = lockUntil;
                if (edge != CctvTripTileReactionModel.LockEdge.None)
                    BeginReaction(state, lockUntil, flicker: edge == CctvTripTileReactionModel.LockEdge.React);
            }
        }

        /// <summary>
        /// Every peer: ends a running flicker now and writes every captured light and animator back
        /// to its pre-flicker state. Called first by every pulse capture or restore and by vanilla's
        /// TurnOnAllLights (SecurityShutdownPatches). No-op when no flicker runs.
        /// </summary>
        internal static void EndFlicker()
        {
            if (_flickerStartedAt < 0f)
                return;

            _flickerStartedAt = -1f;
            _flickerPhase = -1;
            for (int i = 0; i < FlickerAnimators.Count; i++)
            {
                CctvSecurityLightPulse.AnimatorState saved = FlickerAnimators.StateAt(i);
                if (saved.Animator != null)
                    CctvSecurityLightPulse.SetAnimatorOn(saved.Animator, saved.WasOn);
            }

            for (int i = 0; i < FlickerLights.Count; i++)
            {
                CctvSecurityLightPulse.LightState saved = FlickerLights.StateAt(i);
                if (saved.Light == null)
                    continue;

                CctvSecurityLightPulse.WriteIntensity(saved.Light, saved.Intensity);
                saved.Light.enabled = saved.WasEnabled;
            }

            FlickerAnimators.Clear();
            FlickerLights.Clear();
        }

        /// <summary>Every peer, from the TurnOnAllLights guard (SecurityShutdownPatches) when a lights
        /// switch goes through: vanilla's animator sweep is starting, so no flicker captures for
        /// <see cref="LightsSwitchSettleSeconds"/>.</summary>
        internal static void NoteLightsSwitching()
        {
            _lightsSwitchedAt = Time.unscaledTime;
        }

        /// <summary>Every peer, round boundary: restores the lights and every bar now and forgets
        /// every lock, so the next round's first tick adopts.</summary>
        internal static void ResetRound()
        {
            EndFlicker();
            IReadOnlyList<InteriorAlarmFixture> bars = InteriorAlarmFixture.RegisteredFixtures;
            for (int i = 0; i < bars.Count; i++)
            {
                if (bars[i] != null)
                    bars[i].EndTripRed();
            }

            BarLocks.Clear();
            PendingBars.Clear();
            _pendingBarsVersion = -1;
            ReactedLocks.Clear();
            _adoptPending = true;
            _seenCarrier = null;
        }

        private static void BeginReaction(CctvSecurityCameraState state, float lockUntil, bool flicker)
        {
            CCTVCamera camera = state.CameraComponent as CCTVCamera;
            if (camera == null)
                return;

            // A tile-less feed (a drone lens) has no room to react; its lens alone shows the lock.
            Tile tile = camera.OwningTile;
            if (tile == null)
                return;

            Vector3 cameraPosition = state.Transform != null ? state.Transform.position : camera.transform.position;
            RemovePendingBar(state.CameraIndex);
            bool hasBar = TryHoldBar(state.CameraIndex, tile, cameraPosition, lockUntil);
            if (!hasBar)
            {
                PendingBars.Add(new PendingBar(state.CameraIndex, lockUntil));
                // The registry was just searched; the next retry waits for it to change.
                _pendingBarsVersion = InteriorAlarmFixture.RegistryVersion;
            }

            bool flickered = flicker && CanFlicker() && BeginFlicker(tile);
            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.CctvSecurity] TRIP_TILE_REACTION camera={state.Label} adopted={!flicker} " +
                $"flicker={flickered} lights={FlickerLights.Count} animators={FlickerAnimators.Count} bar={hasBar}");
        }

        // Picks the nearest bar and holds it red until the lock ends; false when none qualifies.
        private static bool TryHoldBar(int cameraIndex, Tile tile, Vector3 cameraPosition, float lockUntil)
        {
            InteriorAlarmFixture bar = PickBar(tile, cameraPosition);
            if (bar == null)
                return false;

            bar.ShowTripRed(lockUntil);
            BarLocks.Add(new BarLock(cameraIndex, lockUntil, bar));
            return true;
        }

        // A lock still waiting for its bar retries each time a bar joins or leaves the registry, and
        // is dropped once its lock ends, changes (a new lock is its own edge) or is cleared.
        private static void TickPendingBars(IReadOnlyList<CctvSecurityCameraState> cameras, float serverNow)
        {
            if (PendingBars.Count == 0)
                return;

            int version = InteriorAlarmFixture.RegistryVersion;
            bool retry = version != _pendingBarsVersion;
            _pendingBarsVersion = version;
            for (int i = PendingBars.Count - 1; i >= 0; i--)
            {
                PendingBar pending = PendingBars[i];
                CctvSecurityCameraState state = FindState(cameras, pending.CameraIndex);
                if (state == null || serverNow >= pending.LockUntil || state.SightingLockUntil != pending.LockUntil)
                {
                    PendingBars.RemoveAt(i);
                    continue;
                }

                if (!retry)
                    continue;

                CCTVCamera camera = state.CameraComponent as CCTVCamera;
                Tile tile = camera != null ? camera.OwningTile : null;
                if (tile == null)
                {
                    PendingBars.RemoveAt(i);
                    continue;
                }

                Vector3 cameraPosition = state.Transform != null ? state.Transform.position : camera.transform.position;
                if (!TryHoldBar(pending.CameraIndex, tile, cameraPosition, pending.LockUntil))
                    continue;

                PendingBars.RemoveAt(i);
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts.CctvSecurity] TRIP_TILE_REACTION_BAR camera={state.Label} late=true");
            }
        }

        private static void RemovePendingBar(int cameraIndex)
        {
            for (int i = PendingBars.Count - 1; i >= 0; i--)
            {
                if (PendingBars[i].CameraIndex == cameraIndex)
                    PendingBars.RemoveAt(i);
            }
        }

        // The flicker would fight a pulse's blackout or relight a room the power keeps dark. A
        // running siren starts its blackout on the next director tick (TrackAlarmBlackoutState), so
        // a lock whose trip sounded the alarm leaves the lights to it as well.
        private static bool CanFlicker()
        {
            if (CctvSecurityLightPulse.HoldsLights || CctvSecurityDirector.IsTimedAlarmActive ||
                !SecurityShutdownService.FacilityPowerOn)
                return false;
            if (_lightsSwitchedAt >= 0f && Time.unscaledTime - _lightsSwitchedAt < LightsSwitchSettleSeconds)
                return false;
            if (RoundManager.Instance == null)
                return false;
            return !SecurityShutdownService.KeepsLightsOff;
        }

        // Captures the tile's powered lights and animators (a light already held keeps its first
        // capture) and starts the schedule over; false when the tile has none.
        private static bool BeginFlicker(Tile tile)
        {
            RoundManager round = RoundManager.Instance;
            Transform tileRoot = tile.transform;

            List<Animator> animators = round.allPoweredLightsAnimators;
            if (animators != null)
            {
                for (int i = 0; i < animators.Count; i++)
                {
                    Animator animator = animators[i];
                    if (animator == null || !animator.transform.IsChildOf(tileRoot) || FlickerAnimators.Contains(animator))
                        continue;
                    FlickerAnimators.Capture(animator,
                        new CctvSecurityLightPulse.AnimatorState(animator, CctvSecurityLightPulse.ReadAnimatorOn(animator)));
                }
            }

            List<Light> lights = round.allPoweredLights;
            if (lights != null)
            {
                for (int i = 0; i < lights.Count; i++)
                {
                    Light light = lights[i];
                    if (light == null || !light.transform.IsChildOf(tileRoot) || FlickerLights.Contains(light))
                        continue;
                    if (CctvSecurityLightPulse.IsAlarmLight(light))
                        continue;
                    FlickerLights.Capture(light, CctvSecurityLightPulse.CaptureLight(light));
                }
            }

            if (FlickerLights.Count == 0 && FlickerAnimators.Count == 0)
                return false;

            _flickerStartedAt = Time.unscaledTime;
            _flickerPhase = -1;
            TickFlicker(_flickerStartedAt);
            return true;
        }

        private static void TickFlicker(float now)
        {
            if (_flickerStartedAt < 0f)
                return;

            float elapsed = now - _flickerStartedAt;
            if (elapsed >= CctvTripTileReactionModel.FlickerSeconds)
            {
                EndFlicker();
                return;
            }

            bool on = CctvTripTileReactionModel.LightsOnAt(elapsed);
            int phase = on ? 1 : 0;
            if (phase != _flickerPhase)
            {
                _flickerPhase = phase;
                for (int i = 0; i < FlickerAnimators.Count; i++)
                {
                    CctvSecurityLightPulse.AnimatorState saved = FlickerAnimators.StateAt(i);
                    if (saved.Animator != null)
                        CctvSecurityLightPulse.SetAnimatorOn(saved.Animator, on && saved.WasOn);
                }
            }

            // Every frame, as the pulse reasserts its blackout: a light's animator may switch it
            // back on inside an off phase.
            for (int i = 0; i < FlickerLights.Count; i++)
            {
                CctvSecurityLightPulse.LightState saved = FlickerLights.StateAt(i);
                if (saved.Light == null)
                    continue;

                bool enabled = on && saved.WasEnabled;
                if (saved.Light.enabled != enabled)
                    saved.Light.enabled = enabled;
            }
        }

        // The red ends on the bar's own server clock at the lock's end. A lock the host clears
        // early (security off, the camera broken or rotated out, a meltdown, a round clear) ends the
        // red with it, unless another running lock holds the same bar.
        private static void TickBarLocks(IReadOnlyList<CctvSecurityCameraState> cameras, float serverNow)
        {
            for (int i = BarLocks.Count - 1; i >= 0; i--)
            {
                BarLock entry = BarLocks[i];
                if (entry.Bar == null || serverNow >= entry.LockUntil)
                {
                    BarLocks.RemoveAt(i);
                    // A bar destroyed mid-lock (the spawner's respawn pass rebuilds every bar) hands
                    // the running lock back to the bar retry.
                    if (entry.Bar == null && serverNow < entry.LockUntil &&
                        CurrentLockUntil(cameras, entry.CameraIndex) == entry.LockUntil)
                    {
                        RemovePendingBar(entry.CameraIndex);
                        PendingBars.Add(new PendingBar(entry.CameraIndex, entry.LockUntil));
                    }
                    continue;
                }

                if (CurrentLockUntil(cameras, entry.CameraIndex) == entry.LockUntil)
                    continue;

                BarLocks.RemoveAt(i);
                if (!IsBarHeld(entry.Bar))
                    entry.Bar.EndTripRed();
            }
        }

        private static float CurrentLockUntil(IReadOnlyList<CctvSecurityCameraState> cameras, int cameraIndex)
        {
            CctvSecurityCameraState state = FindState(cameras, cameraIndex);
            return state != null ? state.SightingLockUntil : 0f;
        }

        private static CctvSecurityCameraState FindState(IReadOnlyList<CctvSecurityCameraState> cameras, int cameraIndex)
        {
            for (int i = 0; i < cameras.Count; i++)
            {
                CctvSecurityCameraState state = cameras[i];
                if (state != null && state.CameraIndex == cameraIndex)
                    return state;
            }

            return null;
        }

        private static bool IsBarHeld(InteriorAlarmFixture bar)
        {
            for (int i = 0; i < BarLocks.Count; i++)
            {
                if (ReferenceEquals(BarLocks[i].Bar, bar))
                    return true;
            }

            return false;
        }

        // The nearest bar in the camera's tile or a tile joined to it through a used doorway.
        private static InteriorAlarmFixture PickBar(Tile cameraTile, Vector3 cameraPosition)
        {
            IReadOnlyList<InteriorAlarmFixture> fixtures = InteriorAlarmFixture.RegisteredFixtures;
            if (fixtures.Count == 0)
                return null;

            NeighbourTileIds.Clear();
            List<Doorway> doorways = cameraTile.UsedDoorways;
            if (doorways != null)
            {
                for (int i = 0; i < doorways.Count; i++)
                {
                    Doorway doorway = doorways[i];
                    if (doorway == null || doorway.ConnectedDoorway == null)
                        continue;
                    Tile neighbour = doorway.ConnectedDoorway.Tile;
                    if (neighbour != null)
                        NeighbourTileIds.Add(neighbour.GetInstanceID());
                }
            }

            BarCandidates.Clear();
            BarCandidateFixtures.Clear();
            for (int i = 0; i < fixtures.Count; i++)
            {
                InteriorAlarmFixture fixture = fixtures[i];
                if (fixture == null)
                    continue;
                Tile tile = fixture.OwningTile;
                if (tile == null)
                    continue;

                Vector3 position = fixture.transform.position;
                BarCandidates.Add(new CctvTripTileReactionModel.BarCandidate(
                    new CctvTripTileReactionModel.Point3(position.x, position.y, position.z), tile.GetInstanceID()));
                BarCandidateFixtures.Add(fixture);
            }

            int pick = CctvTripTileReactionModel.PickNearestBar(
                new CctvTripTileReactionModel.Point3(cameraPosition.x, cameraPosition.y, cameraPosition.z),
                cameraTile.GetInstanceID(), NeighbourTileIds, BarCandidates);
            InteriorAlarmFixture bar = pick >= 0 ? BarCandidateFixtures[pick] : null;
            BarCandidates.Clear();
            BarCandidateFixtures.Clear();
            NeighbourTileIds.Clear();
            return bar;
        }

        private readonly struct BarLock
        {
            public readonly int CameraIndex;
            public readonly float LockUntil;
            public readonly InteriorAlarmFixture Bar;

            public BarLock(int cameraIndex, float lockUntil, InteriorAlarmFixture bar)
            {
                CameraIndex = cameraIndex;
                LockUntil = lockUntil;
                Bar = bar;
            }
        }

        private readonly struct PendingBar
        {
            public readonly int CameraIndex;
            public readonly float LockUntil;

            public PendingBar(int cameraIndex, float lockUntil)
            {
                CameraIndex = cameraIndex;
                LockUntil = lockUntil;
            }
        }
    }
}
