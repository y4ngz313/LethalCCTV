using System;
using System.Collections;
using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.AI;
using UnityEngine.Rendering.HighDefinition;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Facility.Cameras.Placement;
using Y4NGZCompany.Facility.Shared;

namespace Y4NGZCompany.Facility.Security.Drone
{
    /// <summary>
    /// The Security Drone. The host owns it for its whole life and runs the state machine
    /// and the flight: the NavMeshAgent stays disabled (<see cref="SecurityDroneAgentEnablePatch"/>)
    /// and the transform moves by hand, replicated by EnemyAI's serverPosition and yaw sync. The hunt
    /// rules are <see cref="SecurityDroneHunt"/>'s and the charge and zap timing <see cref="SecurityDroneZap"/>'s;
    /// the drone measures their inputs and applies the answers. Every peer drives its own presentation
    /// (animator, spotlight, lens aim and sweep, flinch wobble, hover loop, lost and hit beeps and the CCTV feed)
    /// from seven server-written NetworkVariables, so a late joiner rebuilds it from the spawn payload. The charge,
    /// its cancel, the zap, the spotted beep and the launch sounds are five ClientRpc one-shots: a late joiner gets
    /// none of them and shows no charge, beam or light.
    /// </summary>
    public sealed class SecurityDroneAI : EnemyAI
    {
        internal const float AIIntervalSeconds = 0.2f;
        internal const ulong NoTarget = ulong.MaxValue;

        private const float HomeArrivalMeters = 0.35f;
        private const float ProgressStepMeters = 1f;
        private const float DirectFlightRangeMeters = 12f;
        private const float PathRefreshSeconds = 0.5f;
        private const float CornerReachedMeters = 0.75f;
        private const float CeilingClearanceMeters = 0.4f;
        private const float MinFloorClearanceMeters = 1.2f;
        private const float CeilingProbeExtraMeters = 4f;
        private const float LookAheadMeters = 1f;
        private const float FloorProbeMeters = 40f;
        private const float NavSampleRadiusMeters = 4f;
        private const float DoorRetrySeconds = 1.5f;
        private const float BlockedRepathSeconds = 2f;
        // #1878 C7: a stagger push stops for good once the floor below its next step is over 1 m from the NavMesh.
        private const float StaggerNavSampleMeters = 1f;
        // 1 m from the launch point to the opening inside the bay's 0.6 s open lead.
        private const float DockSpeed = 1.8f;
        private const float YawTurnDegreesPerSecond = 270f;
        private const float GimbalTurnDegreesPerSecond = 220f;
        private const float FeedFieldOfView = 70f;
        private const float DefaultFeedFarClipMeters = 120f;
        // #1878 C6: the death beat and blast. The lens flash star holds 0.85, the Shock clip's settle value, while lit.
        private const float DeathLensFlashScale = 0.85f;
        private const int SparkParticlesPerBurst = 8;
        private const string SparksObjectName = "SecurityDroneSparks";
        private const string BeamObjectName = "SecurityDroneZapBeam";
        private const string ZapLightObjectName = "SecurityDroneZapLight";
        private const string BodyGlowObjectName = "SecurityDroneBodyGlow";
        // The zap light sits this far in front of the lens.
        private const float ZapLightForwardMeters = 0.1f;
        // #1878 C7: the hit reaction. The sound is the camera hit LethalCCTV already ships (CctvBreakableCamera); a hit's
        // sparks leave the body's struck side, a quarter metre toward the attacker.
        private const string HitAudioFileName = "cctv_camera_hit.wav";
        private const float HitSoundVolume = 0.7f;
        private const float HitSparkOffsetMeters = 0.25f;
        private const string DebrisObjectName = "SecurityDroneDebris";
        // The BloodFX gib recipe (BloodFXGibPieces): layer 12 PhysicsObject, which never touches players (3),
        // items (6), nav surfaces (15) or enemies (19); the include/exclude masks and priority match it.
        private const int DebrisLayer = 12;
        private const int DebrisIncludeLayers = (1 << 24) | (1 << 25) | (1 << 28) | (1 << 29);
        private const int DebrisExcludeLayers = (1 << 9) | (1 << 20) | (1 << 30);
        private const int DebrisLayerOverridePriority = 1;
        private const float DebrisMinColliderMeters = 0.03f;
        private const float DebrisSpinRadians = 12f;
        private const float DebrisMaxAngularSpeed = 20f;
        private const float DebrisDirectionJitter = 0.4f;
        private const int MaxPathCorners = 32;
        // #1878 C9: the host scratch arrays' size (Max Alive is at most 4) and the ring leader id of a drone not on a ring.
        private const int ScratchCapacity = 8;
        private const ulong NoRingLeader = ulong.MaxValue;
        // A host frame that moved the drone less than this leaves it at rest (#1878 C9 rest sync).
        private const float RestMoveMeters = 1e-3f;
        private const string FeedCameraObjectName = "SecurityDroneFeedCamera";

        private static readonly int ChasingParameter = Animator.StringToHash(SecurityDroneNodes.DroneParamChasing);
        private static readonly int ShockParameter = Animator.StringToHash(SecurityDroneNodes.DroneParamShock);
        private static readonly int DeadParameter = Animator.StringToHash(SecurityDroneNodes.DroneParamDead);
        // HDRP/Lit's emissive tint, which multiplies SecurityDrone.mat's emissive map (SecurityDroneAssetBuilder).
        private static readonly int EmissiveColorId = Shader.PropertyToID("_EmissiveColor");
        private static readonly List<SecurityDroneAI> LiveDrones = new List<SecurityDroneAI>();
        private static readonly string[] DebrisPartPaths =
        {
            SecurityDroneNodes.DroneFanFrontLeft, SecurityDroneNodes.DroneFanFrontRight,
            SecurityDroneNodes.DroneFanBackLeft, SecurityDroneNodes.DroneFanBackRight, SecurityDroneNodes.DroneLens
        };
        // Every peer: the debris pieces still alive, across all drones; destroyed entries are pruned on the next blast.
        private static readonly List<GameObject> LiveDebris = new List<GameObject>();
        private static Material _sparksMaterial;
        private static bool _sparksMaterialMissingLogged;
        private static AudioClip _hitClip;
        private static Material _beamMaterial;
        private static bool _beamMaterialMissingLogged;

        private readonly NetworkVariable<bool> _chasing = new NetworkVariable<bool>(
            false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<bool> _dead = new NetworkVariable<bool>(
            false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<ulong> _target = new NetworkVariable<ulong>(
            NoTarget, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private readonly NetworkVariable<int> _feedSlot = new NetworkVariable<int>(
            0, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        // The RoundManager.allEnemyVents index a vent-launched drone returns to, -1 for a bay home; in the spawn payload,
        // so a late joiner reads it too.
        private readonly NetworkVariable<int> _homeVent = new NetworkVariable<int>(
            -1, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        // The drone hovers where it lost its target and sweeps the lens (LookingAround); every peer runs the sweep.
        private readonly NetworkVariable<bool> _lookingAround = new NetworkVariable<bool>(
            false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        // A flinch (flashlight or shovel) is running; every peer plays its wobble when this turns true.
        private readonly NetworkVariable<bool> _flinching = new NetworkVariable<bool>(
            false, NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        // Every peer.
        private bool _nodesResolved;
        private Transform _body;
        private Transform _lensGimbal;
        private Quaternion _gimbalRest = Quaternion.identity;
        // Seconds into this peer's look-around sweep, from when it saw _lookingAround turn true or spawned.
        private float _sweepElapsed;
        private Transform _cameraAnchor;
        private Light _spotlight;
        private AudioSource _hoverSource;
        private Camera _feedCamera;
        private IDisposable _feedHandle;
        private int _feedHandleSlot;
        // The charge and zap as this peer presents them, and the event beeps' rules; the host also asks _chirps whether a chase
        // start is spotted.
        private readonly SecurityDroneZapView _view = new SecurityDroneZapView();
        private readonly SecurityDroneChirps _chirps = new SecurityDroneChirps();
        private AudioSource _chargeSource;
        // The lens core's renderer and its material's own emissive tint, which the state colour and the charge multiply.
        private Renderer _lensRenderer;
        private bool _lensGlowable;
        private Color _lensEmissive;
        // Zero until the first UpdateLens, so the first frame always writes the lens block (no state takes the material's own tint).
        private float _lensGlow;
        private bool _lensChasing;
        private MaterialPropertyBlock _lensBlock;
        // The body glow, built on the first lit frame.
        private Light _bodyGlow;
        private HDAdditionalLightData _bodyGlowData;
        // The zap's beam and light, built on first use; the beam ends at the zapped player's chest.
        private bool _beamUnavailable;
        private LineRenderer _beam;
        private Light _zapLight;
        private HDAdditionalLightData _zapLightData;
        private int _zapPlayerIndex = -1;
        private Vector3 _beamEnd;
        private int _chargesStarted;
        private int _chargesCancelled;
        private int _zapsFired;
        private int _spottedBeeps;
        private int _lostBeeps;
        private int _hitBeeps;
        private int _flinchBeeps;
        private int _launchCues;
        private bool _deadPresented;
        private bool _spawnedLocally;
        private Transform _lensFlash;
        private Renderer[] _renderers = Array.Empty<Renderer>();
        private Collider _hitCollider;
        private Collider _scanCollider;
        private ScanNodeProperties _scanNode;
        // The death beat (#1878 C6), local to every peer that saw the death live.
        private bool _deathBeatRunning;
        private float _deathElapsed;
        private float _sparkCursor;
        private bool _blasted;
        // The spark system the death beat and the hit reaction share, built on first use.
        private bool _sparksUnavailable;
        private ParticleSystem _sparks;
        // The hit reaction (#1878 C7), local to every peer; the timer is infinite while none runs.
        private bool _hitReacting;
        private float _hitElapsed = float.PositiveInfinity;
        private Vector3 _hitAwayDirection;
        private bool _hitFlickerRunning;
        private bool _hitLedsDark;
        private MaterialPropertyBlock _hitLedBlock;
        private int _hitReactions;
        // The running reaction's length: a hit's stagger or a flinch.
        private float _reactionSeconds = SecurityDroneMath.StaggerSeconds;
        // The wobble sits on the animator's Body pose; Update puts that pose back before the animator runs.
        private bool _bodyTiltApplied;
        private Quaternion _bodyTiltBase = Quaternion.identity;

        // Host.
        private DroneState _state = DroneState.Launching;
        private bool _serverInitialised;
        private SecurityDroneBay _homeBay;
        private ulong _homeBayId;
        // The hover point in front of the home vent; unused for a bay home.
        private Vector3 _ventHomePoint;
        private Vector3 _goal;
        private Vector3 _lastSeenPoint;
        private readonly SecurityDroneHunt _hunt = new SecurityDroneHunt();
        private float _noProgressSeconds;
        private float _bestProgressDistance = float.PositiveInfinity;
        private readonly SecurityDroneZap _zap = new SecurityDroneZap();
        private float _lastThinkTime = -1f;
        private NavMeshPath _path;
        private readonly Vector3[] _corners = new Vector3[MaxPathCorners];
        private int _cornerCount;
        private int _cornerIndex;
        private float _pathRefreshAt;
        private float _forcePathUntil;
        private float _doorRetryAt;
        private bool _deathHandled;
        private int _flightMask;
        // The stagger (#1878 C7): the push and the hold after a non-lethal hit.
        private bool _staggerRunning;
        private float _staggerElapsed;
        private Vector3 _staggerPushDirection;
        private float _staggerPushed;
        private bool _staggerPushing;
        // The running stagger's length (a hit's or a flinch's) and when the last flinch ended.
        private float _staggerSeconds = SecurityDroneMath.StaggerSeconds;
        private float _flinchEndedAt = float.NegativeInfinity;
        // The chase standoff (#1878 C8): the flat radius from the head, the radius to hold and the standoff that fits.
        private float _chaseRadius;
        private float _chaseHoldRadius;
        private float _chaseStandoff = float.NaN;
        // The ring (#1878 C9): this drone's place among the drones chasing the same player. Rank 0 leads and keeps the C8 chase
        // unchanged; the others hold places at angles from the leader's bearing. -1 rank and NaN offset while not chasing.
        private int _ringRank = -1;
        private ulong _ringLeaderId = NoRingLeader;
        private int _ringPlace = SecurityDroneMath.RingWaitPlace;
        private bool _ringWaiting;
        // A waiting drone a wall has pinned (SecurityDroneMath.RingWaitPinned): it holds where it is and cannot give way to its hunt.
        private bool _ringPinned;
        private float _ringTarget;
        private float _ringOffset = float.NaN;
        private float _ringClaimAt;
        // The last time a give-way cut stopped this drone's step (#1878 C9): that time is not counted as no progress.
        private float _heldBackAt = float.NegativeInfinity;
        // #1904 S6: this drone leads its home queue (SecurityDroneMath.HomeQueueRanksAhead). Set by ServerHomeQueue, kept while the drone
        // stays going home, holding or docking, dropped by SetState on leaving those states; the instance goes with the despawn.
        private bool _homeLead;
        // Host scratch, filled and read inside one drone's frame (no allocation): the drones ranked ahead on the ring, the ring
        // places' fitted standoffs, and the drones this one gives way to (#1878 C9).
        private static readonly float[] RingEarlierOffsets = new float[ScratchCapacity];
        private static readonly float[] RingEarlierTargets = new float[ScratchCapacity];
        private static readonly float[] RingEarlierRadii = new float[ScratchCapacity];
        private static readonly float[] RingFits = new float[SecurityDroneMath.RingPlaceCount];
        private static readonly float[] YieldAwayX = new float[ScratchCapacity];
        private static readonly float[] YieldAwayZ = new float[ScratchCapacity];
        private static readonly float[] YieldGap = new float[ScratchCapacity];
        private static readonly bool[] YieldHard = new bool[ScratchCapacity];

        /// <summary>Every spawned drone on this peer, in spawn order.</summary>
        internal static IReadOnlyList<SecurityDroneAI> Live => LiveDrones;

        /// <summary>The NetworkObjectId cached at spawn, still valid while despawning.</summary>
        internal ulong DroneId { get; private set; }
        internal DroneState ServerState => _state;
        internal SecurityDroneBay HomeBay => _homeBay;
        internal ulong HomeBayId => _homeBayId;
        /// <summary>The replicated home vent index (RoundManager.allEnemyVents), -1 for a bay home. Every peer.</summary>
        internal int HomeVentIndex => _homeVent.Value;
        internal bool IsServerInitialised => _serverInitialised;
        internal int FeedSlot => _feedSlot.Value;
        internal ulong TargetPlayerIndex => _target.Value;
        internal bool IsChasing => _chasing.Value;
        internal bool IsDead => isEnemyDead || _dead.Value;
        internal string Label => SecurityDroneMath.FeedLabel(_feedSlot.Value);
        internal Light Spotlight => _spotlight;
        internal Light BodyGlow => _bodyGlow;
        internal ScanNodeProperties ScanNode => _scanNode;
        /// <summary>Whether the lens takes the chase red (the state colour its block was last written for).</summary>
        internal bool LensRed => _lensChasing;
        /// <summary>The charges, charge cancels and zaps this peer presented.</summary>
        internal int ChargesStarted => _chargesStarted;
        internal int ChargesCancelled => _chargesCancelled;
        internal int ZapsFired => _zapsFired;
        /// <summary>The spotted, lost, hit and flinch beeps and the launch cues this peer played.</summary>
        internal int SpottedBeeps => _spottedBeeps;
        internal int LostBeeps => _lostBeeps;
        internal int HitBeeps => _hitBeeps;
        internal int FlinchBeeps => _flinchBeeps;
        internal int LaunchCues => _launchCues;
        /// <summary>Host: a charge is running.</summary>
        internal bool ServerCharging => _zap.Charging;
        /// <summary>Host: why the last charge was cancelled; None before the first cancel.</summary>
        internal DroneChargeCancel ServerLastChargeCancel => _zap.LastCancel;
        /// <summary>This peer ran the drone's blast frame (#1878 C6).</summary>
        internal bool Blasted => _blasted;
        /// <summary>The non-lethal hit reactions this peer played (#1878 C7).</summary>
        internal int HitReactions => _hitReactions;
        /// <summary>Host: the drone is staggered (#1878 C7).</summary>
        internal bool ServerStaggered => _staggerRunning;
        /// <summary>Host: the last chase standoff used (#1878 C8), NaN before the first chase frame.</summary>
        internal float ServerStandoff => _chaseStandoff;
        /// <summary>Host: the drone's rank among the drones chasing its target (#1878 C9): 0 leads, -1 when not chasing.</summary>
        internal int ServerRingRank => _ringRank;
        /// <summary>Host: the place angle in degrees from the leader's bearing, eased (#1878 C9); NaN when not chasing.</summary>
        internal float ServerRingOffsetDegrees => _ringOffset;
        /// <summary>Host: the place angle the drone eases toward (#1878 C9).</summary>
        internal float ServerRingTargetDegrees => _ringTarget;
        /// <summary>Host: no ring place fits, so the drone waits behind the leader (#1878 C9).</summary>
        internal bool ServerRingWaiting => _ringWaiting;
        /// <summary>Host: the drone knew its target at its last sight check.</summary>
        internal bool ServerKnowsTarget => _hunt.Known;
        /// <summary>Host: shocks dealt this dispatch.</summary>
        internal int ServerShocksThisDispatch => _hunt.Shocks;
        /// <summary>Host: seconds since the first contact this dispatch, NaN before it.</summary>
        internal float ServerSecondsSinceContact => _hunt.SecondsSinceContact(Time.time);
        /// <summary>Host: seconds until the drone may flinch again.</summary>
        internal float ServerFlinchCooldownSeconds => SecurityDroneMath.FlinchCooldownLeft(Time.time, _flinchEndedAt);
        /// <summary>The drone hovers and sweeps its lens where it lost its target. Every peer.</summary>
        internal bool IsLookingAround => _lookingAround.Value;
        /// <summary>A flinch is running. Every peer.</summary>
        internal bool IsFlinching => _flinching.Value;
        /// <summary>Host: the distance from the drone to its target's camera, null without a valid target.</summary>
        internal float? ServerHeadDistance
        {
            get
            {
                PlayerControllerB target = ResolveTarget(_target.Value);
                return target != null ? Vector3.Distance(transform.position, target.gameplayCamera.transform.position) : (float?)null;
            }
        }

        // ------------------------------------------------------------------
        // Lifecycle (every peer)
        // ------------------------------------------------------------------

        public override void Awake()
        {
            // The drone never adds to the vanilla enemy power level, so SubtractFromPowerLevel must not subtract or reset cannotSpawnMoreInsideEnemies on death or despawn.
            removedPowerLevel = true;
            base.Awake();
            ResolveNodes();
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();
            ResolveNodes();
            DroneId = NetworkObjectId;
            if (!LiveDrones.Contains(this))
                LiveDrones.Add(this);
            _spawnedLocally = true;

            _chasing.OnValueChanged += OnChasingChanged;
            _dead.OnValueChanged += OnDeadChanged;
            _feedSlot.OnValueChanged += OnFeedSlotChanged;
            _lookingAround.OnValueChanged += OnLookingAroundChanged;
            _flinching.OnValueChanged += OnFlinchingChanged;

            SecurityDroneAssets.RouteToWorldMixer(creatureVoice);
            SecurityDroneAssets.RouteToWorldMixer(_hoverSource);
            SecurityDroneAssets.RouteToWorldMixer(_chargeSource);
            // The persistent bootstrap owns the load, so a drone despawned mid-load cannot strand it; the loader caches the clip.
            if (_hitClip == null)
            {
                FacilityAudioClipLoader.Request(SurveillanceBootstrap.Instance != null ? (MonoBehaviour)SurveillanceBootstrap.Instance : this,
                    HitAudioFileName, clip => _hitClip = clip);
            }
            EnsureFeedCamera();

            if (_dead.Value)
            {
                // Late joiner during the death window: no one-shots, so no beat, blast or debris; nothing is left to see.
                isEnemyDead = true;
                ApplyDeadPresentation(live: false);
                return;
            }

            ApplyAnimatorState();
            if (_hoverSource != null && _hoverSource.clip != null && !_hoverSource.isPlaying)
                _hoverSource.Play();
            RefreshFeed();
        }

        public override void OnNetworkDespawn()
        {
            // A despawn that beats this peer's blast frame (a lagging client) still shows the explosion, except at
            // round end. OnDestroy never spawns anything.
            if (_deathBeatRunning && !_blasted && StartOfRound.Instance != null && !StartOfRound.Instance.shipIsLeaving)
                Blast();
            TearDownLocal();
            if (IsServer)
                SecurityDroneFleet.OnDroneRemoved(this);
            base.OnNetworkDespawn();
        }

        public override void OnDestroy()
        {
            TearDownLocal();
            SecurityDroneFleet.OnDroneRemoved(this);
            base.OnDestroy();
        }

        public override void Start()
        {
            ResolveNodes();
            base.Start();
            // Vanilla never seeds these on a non-owner; until an UpdateEnemyRotationClientRpc
            // arrives, base.Update would lerp a late joiner's drone toward world yaw 0.
            if (!IsOwner)
            {
                previousYRotation = transform.eulerAngles.y;
                targetYRotation = transform.eulerAngles.y;
            }

            enemyHP = SecurityDroneSettings.Health;
            moveTowardsDestination = false;
            ventAnimationFinished = true;
            // Vanilla sync is the only transform path; the Seraphim's values (finer threshold,
            // quicker client catch-up than the EnemyAI defaults).
            updatePositionThreshold = 0.35f;
            syncMovementSpeed = 0.13f;
            if (agent != null)
                agent.enabled = false;

            if (!IsServer)
                return;
            _path = new NavMeshPath();
            if (!_serverInitialised)
                SecurityDroneFleet.AdoptUnmanaged(this);
        }

        public override void Update()
        {
            // Before the animator: a culled animator skips its Body write, and the wobble must never stack on itself.
            RestoreBodyTilt();
            base.Update();
            if (IsServer && IsSpawned && !IsDead && _serverInitialised)
            {
                ServerFly(Time.deltaTime);
                ServerUpdateCharge();
            }
            UpdateDeathBeat(Time.deltaTime);
            UpdatePresentation(Time.deltaTime);
        }

        private void LateUpdate()
        {
            // After the animator, which owns Body but not the gimbal's rotation. The death flash and the hit reaction run after
            // the zap, so both win over its star hold.
            UpdateGimbal(Time.deltaTime);
            UpdateZapPresentation(Time.deltaTime);
            UpdateDeathLensFlash();
            UpdateHitReaction(Time.deltaTime);
        }

        public override void DoAIInterval()
        {
            base.DoAIInterval();
            if (!IsServer || IsDead || !_serverInitialised)
                return;
            ServerThink();
        }

        // ------------------------------------------------------------------
        // Damage and death
        // ------------------------------------------------------------------

        public override void HitEnemy(int force = 1, PlayerControllerB playerWhoHit = null, bool playHitSFX = false, int hitID = -1)
        {
            base.HitEnemy(force, playerWhoHit, playHitSFX, hitID);
            if (IsDead)
                return;

            bool shotgun = playerWhoHit != null && playerWhoHit.currentlyHeldObjectServer is ShotgunItem;
            enemyHP -= SecurityDroneMath.DamageForHit(force, shotgun, enemyHP);
            if (enemyHP <= 0)
            {
                // The death path owns everything from here.
                if (IsOwner)
                    KillEnemyOnOwnerClient();
                return;
            }
            BeginHitReaction(playerWhoHit);
        }

        public override void KillEnemy(bool destroy = false)
        {
            if (destroy)
            {
                // Vanilla's destroy path despawns at once; OnNetworkDespawn releases the slot.
                base.KillEnemy(destroy: true);
                return;
            }

            if (_deathHandled)
                return;
            _deathHandled = true;

            // Vanilla's KillEnemy writes stun and KillEnemy parameters this controller lacks; the
            // drone sets its own Dead bool below. The death clip still plays through creatureVoice.
            Animator animator = creatureAnimator;
            creatureAnimator = null;
            try
            {
                base.KillEnemy(destroy: false);
            }
            finally
            {
                creatureAnimator = animator;
            }

            ApplyDeadPresentation(live: true);
            if (!IsServer)
                return;

            ServerClearStagger();
            ServerCancelCharge(DroneChargeCancel.Death);
            ClearRing();
            _chasing.Value = false;
            _lookingAround.Value = false;
            _dead.Value = true;
            SecurityDroneFleet.OnDroneDied(this);
            StartCoroutine(ServerDespawnAfterDeath());
        }

        // The blast happens on every peer at DeathBeatSeconds; the Core drops where the drone hung, after it.
        private IEnumerator ServerDespawnAfterDeath()
        {
            yield return new WaitForSeconds(SecurityDroneMath.DeathDespawnSeconds);
            if (!IsServer || !IsSpawned)
                yield break;
            SecurityDroneFleet.SpawnDroneCore(transform.position);
            SecurityDroneFleet.DespawnDrone(this, "destroyed");
        }

        // ------------------------------------------------------------------
        // Host commands (from SecurityDroneFleet)
        // ------------------------------------------------------------------

        // A vent home (homeVentIndex >= 0) replaces the bay: the drone starts travelling, returns to the hover point in
        // front of that vent and despawns there.
        internal void ServerInitialize(SecurityDroneBay bay, int slot, ulong targetPlayerIndex, Vector3 goal, bool launching,
            int homeVentIndex = -1, Vector3 ventHomePoint = default)
        {
            if (!IsServer)
                return;
            bool ventHome = homeVentIndex >= 0;
            _serverInitialised = true;
            _homeBay = ventHome ? null : bay;
            _homeBayId = _homeBay != null ? _homeBay.NetworkObjectId : 0UL;
            _homeVent.Value = ventHome ? homeVentIndex : -1;
            // Same altitude rule as every other goal, so a low ceiling cannot keep the drone from arriving.
            _ventHomePoint = ventHome ? HoverPointAbove(ventHomePoint) : Vector3.zero;
            _feedSlot.Value = slot;
            _target.Value = targetPlayerIndex;
            _goal = goal;
            _lastSeenPoint = goal;
            _hunt.Reset();
            SetState(launching && _homeBay != null ? DroneState.Launching : DroneState.Travelling);
            // Bay, vent and queued launches come here; an adopted drone is already flying and gets no launch sounds.
            if (launching && IsSpawned)
                LaunchClientRpc(transform.position);
        }

        internal void ServerRetarget(ulong targetPlayerIndex, Vector3 goal)
        {
            if (!IsServer || IsDead)
                return;
            ServerCancelCharge(DroneChargeCancel.Retarget);
            _target.Value = targetPlayerIndex;
            _goal = goal;
            _lastSeenPoint = goal;
            _hunt.Reset();
            // A drone still leaving its bay finishes the launch and then travels to the new goal.
            if (_state != DroneState.Launching)
                SetState(DroneState.Travelling);
        }

        internal void ServerReturnHome()
        {
            if (!IsServer || IsDead)
                return;
            ServerCancelCharge(DroneChargeCancel.ReturnHome);
            _target.Value = NoTarget;
            ServerClearStagger();
            SetState(DroneState.Returning);
        }

        internal void ServerHold()
        {
            if (!IsServer || IsDead)
                return;
            ServerCancelCharge(DroneChargeCancel.Hold);
            SetState(DroneState.Holding);
        }

        internal void ServerBeginDock()
        {
            if (!IsServer || IsDead)
                return;
            ServerCancelCharge(DroneChargeCancel.Dock);
            ServerClearStagger();
            SetState(DroneState.Docking);
        }

        /// <summary>
        /// Host: the nearest valid player this drone knows of, by the hunt's sight rule for a target not seen before (the marked
        /// player anywhere, any other player in sight within the break-off distance less the reacquire margin), or <see cref="NoTarget"/>.
        /// </summary>
        internal ulong ServerFindNearestVisiblePlayer(out Vector3 position)
        {
            position = transform.position;
            ulong best = NoTarget;
            float bestDistance = float.PositiveInfinity;
            PlayerControllerB[] players = StartOfRound.Instance != null ? StartOfRound.Instance.allPlayerScripts : null;
            if (players == null)
                return best;
            Vector3 lens = LensPosition;
            int marked = SecurityMarkService.MarkedPlayerIndexNow;
            float breakOff = SecurityDroneSettings.BreakOffDistanceMeters;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = ResolveTarget((ulong)i);
                if (player == null)
                    continue;
                Vector3 head = player.gameplayCamera.transform.position;
                if (!SecurityDroneHunt.Knows(true, marked == i, false, Vector3.Distance(lens, head), SeesHead(player, lens, head, marked == i, false), breakOff))
                    continue;
                float distance = Vector3.Distance(transform.position, player.transform.position);
                if (distance >= bestDistance)
                    continue;
                bestDistance = distance;
                best = (ulong)i;
                position = player.transform.position;
            }
            return best;
        }

        // ------------------------------------------------------------------
        // Host state machine (every AI interval)
        // ------------------------------------------------------------------

        private void ServerThink()
        {
            float now = Time.time;
            float dt = _lastThinkTime >= 0f ? Mathf.Min(now - _lastThinkTime, 1f) : AIIntervalSeconds;
            _lastThinkTime = now;

            ServerCheckFlashlights(now);
            switch (_state)
            {
                case DroneState.Launching:
                    if (_homeBay == null || WithinHomeArrival(_homeBay.LaunchPoint))
                        SetState(DroneState.Travelling);
                    break;
                case DroneState.Travelling:
                case DroneState.Chasing:
                case DroneState.Searching:
                case DroneState.LookingAround:
                    ThinkHunting(now, dt);
                    break;
                case DroneState.Returning:
                    ThinkReturning(dt);
                    break;
                case DroneState.Docking:
                    // A bay that despawned mid-dock would otherwise hold this drone's fleet slot until round reset.
                    if (_homeBay == null || !_homeBay.IsSpawned)
                    {
                        SecurityDroneFleet.DespawnDrone(this, "bay gone while docking");
                        return;
                    }
                    break;
            }

            bool chasing = _state == DroneState.Chasing;
            if (_chirps.ServerSpotted(chasing, _target.Value, now))
                SpottedClientRpc();
            if (_chasing.Value != chasing)
                _chasing.Value = chasing;
        }

        // Measures the hunt's inputs, applies SecurityDroneHunt's answer and starts a charge when it allows; the charge itself runs
        // every frame (ServerUpdateCharge).
        private void ThinkHunting(float now, float dt)
        {
            PlayerControllerB target = ResolveTarget(_target.Value);
            Vector3 lens = LensPosition;
            Vector3 head = target != null ? target.gameplayCamera.transform.position : lens;
            bool marked = target != null && SecurityMarkService.MarkedPlayerIndexNow == (int)target.playerClientId;
            bool lineClear = target != null && SeesHead(target, lens, head, marked, _hunt.Known);
            _hunt.Sight(target != null, marked, Vector3.Distance(lens, head), lineClear, SecurityDroneSettings.BreakOffDistanceMeters);
            bool contact = target != null && SecurityDroneMath.IsContact(Vector3.Distance(transform.position, head));

            // Only a travelling or searching drone flies to a goal (the dispatch goal or the last-seen point), so only it arrives or stalls.
            float goalDistance = float.PositiveInfinity;
            bool stuck = false;
            if (_state == DroneState.Travelling || _state == DroneState.Searching)
            {
                goalDistance = HorizontalDistance(transform.position, _state == DroneState.Travelling ? _goal : _lastSeenPoint);
                stuck = TrackNoProgress(goalDistance, dt);
            }

            int shocksPerDispatch = SecurityDroneSettings.ShocksPerDispatch;
            DroneState next = _hunt.Think(_state, contact, goalDistance, stuck, now, shocksPerDispatch, SecurityDroneSettings.SearchSeconds,
                out DroneGiveUp giveUp);
            if (giveUp != DroneGiveUp.None)
            {
                ServerGiveUp(giveUp);
                return;
            }
            if (next != _state)
                SetState(next);
            if (!_hunt.Known)
                return;

            _lastSeenPoint = target.transform.position;
            if (!_hunt.MayShock(lineClear, contact, _staggerRunning, _flinching.Value, _ringWaiting, _zap.MayStart(now), shocksPerDispatch))
                return;
            _zap.Start(_target.Value, now);
            ChargeClientRpc();
        }

        private void ServerGiveUp(DroneGiveUp giveUp)
        {
            SecurityDroneFleet.OnDroneGaveUp(this,
                SecurityDroneHunt.Describe(giveUp, SecurityDroneSettings.ShocksPerDispatch, SecurityDroneSettings.SearchSeconds));
        }

        private void ThinkReturning(float dt)
        {
            if (_homeVent.Value < 0 && (_homeBay == null || !_homeBay.IsSpawned))
            {
                SecurityDroneFleet.OnDroneReachedHome(this);
                return;
            }

            Vector3 home = ResolveHomePoint(transform.position);
            // #1904 S6: only the leader of the home queue goes in and asks to dock. A follower holding its place in the queue waits for
            // the drones ahead of it; that time is not counted as no progress.
            ServerHomeQueue(out int queueIndex);
            if (queueIndex == 0 && WithinHomeArrival(home))
            {
                SecurityDroneFleet.OnDroneReachedHome(this);
                return;
            }

            float distance = Vector3.Distance(transform.position, home);
            if (SecurityDroneMath.HomeQueueHolds(queueIndex, distance))
                return;
            if (TrackNoProgress(distance, dt))
                SecurityDroneFleet.DespawnDrone(this, "stuck on the way home for 45 s");
        }

        private bool TrackNoProgress(float distance, float dt)
        {
            if (distance < _bestProgressDistance - ProgressStepMeters || float.IsPositiveInfinity(_bestProgressDistance))
            {
                _bestProgressDistance = distance;
                _noProgressSeconds = 0f;
                return false;
            }
            // #1878 C9: time stopped behind a drone it gives way to (since the last think) is not counted as no progress.
            if (_heldBackAt >= Time.time - dt)
                return false;
            _noProgressSeconds += dt;
            return _noProgressSeconds >= SecurityDroneHunt.NoProgressSeconds;
        }

        // ------------------------------------------------------------------
        // Host charge (every frame) and the cues every peer presents
        // ------------------------------------------------------------------

        // Host, every frame after the flight: a running charge holds while every shock condition that can change during it still
        // holds for the player it aims at (SecurityDroneZap.HoldCause), and zaps SecurityDroneZap.ChargeSeconds after it started.
        private void ServerUpdateCharge()
        {
            if (!_zap.Charging)
                return;
            ulong aimed = _zap.Target;
            PlayerControllerB target = ResolveTarget(aimed);
            bool lineClear = false;
            bool contact = false;
            if (target != null)
            {
                Vector3 head = target.gameplayCamera.transform.position;
                lineClear = LineClear(LensPosition, head);
                contact = SecurityDroneMath.IsContact(Vector3.Distance(transform.position, head));
            }
            DroneChargeCancel cause = SecurityDroneZap.HoldCause(_state == DroneState.Chasing && _hunt.Known && _target.Value == aimed,
                target != null, lineClear, contact, _flinching.Value, _staggerRunning, _ringWaiting);
            switch (_zap.Step(cause, Time.time, SecurityDroneSettings.ShockIntervalSeconds, _hunt, SecurityDroneSettings.ShocksPerDispatch))
            {
                case DroneChargeStep.Fire:
                    ZapClientRpc((int)aimed, SecurityDroneSettings.ShockDamage);
                    break;
                case DroneChargeStep.Cancelled:
                    ChargeCancelledClientRpc();
                    break;
            }
        }

        // Host: the explicit cancels (retarget, return home, hold, dock, death). A despawn cancels in TearDownLocal with no cue.
        private void ServerCancelCharge(DroneChargeCancel cause)
        {
            if (_zap.Cancel(cause, Time.time) && IsSpawned)
                ChargeCancelledClientRpc();
        }

        [ClientRpc]
        private void ChargeClientRpc()
        {
            if (IsDead)
                return;
            _view.Charge();
            if (_chargeSource != null && _chargeSource.clip != null)
                _chargeSource.Play();
            _chargesStarted++;
        }

        [ClientRpc]
        private void ChargeCancelledClientRpc()
        {
            if (_view.Cancel())
                _chargesCancelled++;
            if (_chargeSource != null)
                _chargeSource.Stop();
            UpdateLens(1f);
        }

        // The zap: the animator's Shock jolt, the laser, the beam from the lens to the target's chest and a white spark there. The
        // damage lands on the target's own client, even where this peer already shows the drone dead.
        [ClientRpc]
        private void ZapClientRpc(int playerIndex, int damage)
        {
            // The chest point is read first: a lethal hit below clears the player's controlled flag and the beam would miss the chest.
            // Damage comes before the beam, light and particle cues so a fault in them cannot skip it.
            // Straight out of the lens when the target is no longer there to aim at.
            Transform lens = _cameraAnchor != null ? _cameraAnchor : transform;
            Vector3 beamEnd = lens.position + lens.forward * SecurityDroneMath.ContactDistanceMeters;
            TrackChestPoint(playerIndex, ref beamEnd);
            PlayerControllerB local = GameNetworkManager.Instance != null ? GameNetworkManager.Instance.localPlayerController : null;
            // The vanilla electrocution damage call (Circuit Bees, the zap-gun exit), body variant 3.
            if (local != null && !local.isPlayerDead && (int)local.playerClientId == playerIndex)
                local.DamagePlayer(damage, hasDamageSFX: true, callRPC: true, CauseOfDeath.Electrocution, 3);

            if (_chargeSource != null)
                _chargeSource.Stop();
            if (!IsDead)
            {
                _view.Zap();
                if (creatureAnimator != null)
                    creatureAnimator.SetTrigger(ShockParameter);
                AudioClip clip = SecurityDroneAssets.LaserClip;
                if (creatureSFX != null && clip != null)
                {
                    creatureSFX.PlayOneShot(clip);
                    WalkieTalkie.TransmitOneShotAudio(creatureSFX, clip);
                }
                _zapPlayerIndex = playerIndex;
                _beamEnd = beamEnd;
                EnsureBeam();
                EmitSparks(SecurityDroneMath.ZapSparkParticles, _beamEnd, Color.white);
                _zapsFired++;
            }
        }

        [ClientRpc]
        private void SpottedClientRpc()
        {
            if (!IsDead && PlayVoice(SecurityDroneAssets.ChirpSpottedClip))
                _spottedBeeps++;
        }

        // A bay or vent launch: the drone's power-up follows it and the bay launch plays at the launch point.
        [ClientRpc]
        private void LaunchClientRpc(Vector3 launchPoint)
        {
            SecurityDroneAssets.PlayLaunchSound(SecurityDroneAssets.PowerupClip, launchPoint, transform);
            SecurityDroneAssets.PlayLaunchSound(SecurityDroneAssets.BayLaunchClip, launchPoint, null);
            _launchCues++;
        }

        // The event beeps play on the drone's voice source.
        private bool PlayVoice(AudioClip clip)
        {
            if (creatureVoice == null || clip == null)
                return false;
            creatureVoice.PlayOneShot(clip);
            return true;
        }

        // ------------------------------------------------------------------
        // Host flight (every frame)
        // ------------------------------------------------------------------

        private void ServerFly(float dt)
        {
            Vector3 position = transform.position;
            switch (_state)
            {
                case DroneState.Launching:
                    if (_homeBay != null)
                        MoveDirect(position, _homeBay.LaunchPoint, SecurityDroneMath.PatrolSpeed, dt);
                    return;
                case DroneState.Docking:
                    if (_homeBay != null)
                        MoveDirect(position, _homeBay.LaunchAnchor.position, DockSpeed, dt);
                    return;
            }

            PlayerControllerB target = _state == DroneState.Chasing ? ResolveTarget(_target.Value) : null;
            if (_staggerRunning && ServerStagger(target, dt))
                return;
            // #1904 S6: drones going home to one bay or vent queue. The leader flies to the home point as a lone drone does; a follower
            // flies toward it and holds where it is once within its queue distance (SecurityDroneMath.HomeQueueHolds).
            SecurityDroneAI homeLeader = this;
            bool queueHold = false;
            if (IsHomeLeg(_state))
            {
                homeLeader = ServerHomeQueue(out int queueIndex);
                queueHold = SecurityDroneMath.HomeQueueHolds(queueIndex, Vector3.Distance(position, ResolveHomePoint(position)));
            }
            Vector3 desired = queueHold ? position : ResolveDesiredPoint(position, target, dt);
            // #1878 C8: a chasing drone backs off slower than it closes in.
            float speed = _state != DroneState.Chasing ? SecurityDroneMath.PatrolSpeed
                : target != null ? SecurityDroneMath.ChaseStepSpeed(_chaseRadius, _chaseHoldRadius) : SecurityDroneMath.ChaseSpeed;
            Vector3 steer = ResolveSteeringPoint(position, desired);
            // #1878 C9: the drones this one gives way to; with none near, the step is the one a lone drone takes.
            int yields = ServerGatherYields(position, speed * dt, homeLeader);
            Step(position, steer, speed, dt, target, yields, queueHold);
        }

        private void ServerBeginStagger(Vector3 away, float seconds)
        {
            ServerEndFlinch();
            _staggerRunning = true;
            _staggerElapsed = 0f;
            _staggerSeconds = seconds;
            _staggerPushDirection = away;
            _staggerPushed = 0f;
            _staggerPushing = true;
        }

        // A flinch is a stagger FlinchSeconds long away from the player who caused it, with no hit: no damage, sparks, metal hit
        // sound or flicker. Every peer wobbles the body and plays the hit beep when _flinching turns true.
        private void ServerBeginFlinch(PlayerControllerB player)
        {
            ServerBeginStagger(FlatAwayFrom(player), SecurityDroneMath.FlinchSeconds);
            _flinching.Value = true;
        }

        // A flinch ends with its stagger, or when a hit's stagger replaces it; the cooldown counts from here. A despawn
        // mid-flinch writes nothing once the drone is no longer spawned.
        private void ServerEndFlinch()
        {
            if (!_flinching.Value)
                return;
            _flinchEndedAt = Time.time;
            if (IsServer && IsSpawned)
                _flinching.Value = false;
        }

        // Host, every AI interval: the first valid player whose lit flashlight points at the lens makes the drone flinch.
        private void ServerCheckFlashlights(float now)
        {
            PlayerControllerB[] players = StartOfRound.Instance != null ? StartOfRound.Instance.allPlayerScripts : null;
            if (players == null || !SecurityDroneMath.CanFlinch(_state, _staggerRunning, _flinching.Value, now, _flinchEndedAt))
                return;
            Vector3 lens = LensPosition;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB player = ResolveTarget((ulong)i);
                if (player == null)
                    continue;
                Transform eye = player.gameplayCamera.transform;
                Vector3 toLens = lens - eye.position;
                bool lit = FlashlightLit(player.currentlyHeldObjectServer);
                float distance = toLens.magnitude;
                if (!SecurityDroneMath.FlashlightInReach(lit, distance))
                    continue;
                if (SecurityDroneMath.FlashlightFlinches(lit, distance, Vector3.Angle(eye.forward, toLens), LineClear(lens, eye.position)))
                {
                    ServerBeginFlinch(player);
                    return;
                }
            }
        }

        // A held flashlight that is switched on with a charged battery and not pocketed.
        private static bool FlashlightLit(GrabbableObject held)
        {
            return held is FlashlightItem && held.isBeingUsed && !held.isPocketed && held.insertedBattery != null && !held.insertedBattery.empty;
        }

        /// <summary>
        /// Host: <paramref name="player"/> wound up a shovel. Every drone whose lens is within reach of their camera, with a clear
        /// line, flinches.
        /// </summary>
        internal static void ServerOnShovelWindUp(PlayerControllerB player)
        {
            if (player == null || player.gameplayCamera == null)
                return;
            Vector3 eye = player.gameplayCamera.transform.position;
            float now = Time.time;
            for (int i = 0; i < LiveDrones.Count; i++)
            {
                SecurityDroneAI drone = LiveDrones[i];
                if (drone == null || !drone.IsServer || drone.IsDead || !drone._serverInitialised
                    || !SecurityDroneMath.CanFlinch(drone._state, drone._staggerRunning, drone._flinching.Value, now, drone._flinchEndedAt))
                {
                    continue;
                }
                Vector3 lens = drone.LensPosition;
                if (SecurityDroneMath.ShovelFlinches(Vector3.Distance(eye, lens), drone.LineClear(lens, eye)))
                    drone.ServerBeginFlinch(player);
            }
        }

        // #1878 C7: the host's stagger. The drone does not advance: it is pushed away from the attacker along the floor
        // with an ease-out, never into a wall or door (it opens none) and never off the nav area, keeps its height and keeps
        // facing its target. Vanilla position sync carries the push. False once the stagger is over.
        private bool ServerStagger(PlayerControllerB target, float dt)
        {
            if (!SecurityDroneMath.StaggerActive(_staggerElapsed, _staggerSeconds))
            {
                ServerClearStagger();
                return false;
            }

            _staggerElapsed += dt;
            float planned = SecurityDroneMath.StaggerPushMeters * SecurityDroneMath.StaggerPushProgress(_staggerElapsed);
            float wanted = planned - _staggerPushed;
            _staggerPushed = planned;
            if (_staggerPushing && wanted > 0f)
            {
                Vector3 position = transform.position;
                float free = float.NaN;
                if (Physics.SphereCast(position, SecurityDroneMath.AvoidanceRadiusMeters, _staggerPushDirection, out RaycastHit hit,
                    wanted + SecurityDroneMath.CastSkinMeters, FlightMask, QueryTriggerInteraction.Ignore))
                {
                    free = hit.distance;
                }
                float step = SecurityDroneMath.ClampPushStep(wanted, free);
                if (step > 0f)
                {
                    Vector3 next = position + _staggerPushDirection * step;
                    if (NavMesh.SamplePosition(FloorPointBelow(next), out _, StaggerNavSampleMeters, NavMesh.AllAreas))
                    {
                        transform.position = next;
                        SyncPositionToClients();
                    }
                    else
                    {
                        _staggerPushing = false;
                    }
                }
            }

            if (target != null)
                FaceTowards(target.gameplayCamera.transform.position - transform.position, dt);
            return true;
        }

        // Stagger end, death, despawn, the return home and docking: normal flight resumes on a fresh path.
        private void ServerClearStagger()
        {
            if (!_staggerRunning)
                return;
            _staggerRunning = false;
            _pathRefreshAt = 0f;
            ServerEndFlinch();
        }

        private Vector3 ResolveDesiredPoint(Vector3 position, PlayerControllerB target, float dt)
        {
            switch (_state)
            {
                case DroneState.Chasing:
                    return target != null ? ResolveChasePoint(position, target, dt) : position;
                case DroneState.Travelling:
                    return HoverPointAbove(_goal);
                case DroneState.Searching:
                    return HoverPointAbove(_lastSeenPoint);
                case DroneState.Returning:
                case DroneState.Holding:
                    return ResolveHomePoint(position);
                default:
                    return position;
            }
        }

        // #1878 C8: keep as much standoff as fits between the head and the nearest wall or door behind the drone, at the
        // head's height. The drone holds still anywhere within the hold band around the standoff and outside it moves only
        // to the nearest band edge, so it tracks a walking player at the player's pace (SecurityDroneMath.ChaseHoldRadius).
        // #1878 C9: this is the ring leader's chase; a drone ranked behind it on the same player holds a ring place instead.
        private Vector3 ResolveChasePoint(Vector3 position, PlayerControllerB target, float dt)
        {
            SecurityDroneAI leader = ServerRingLeader(out int rank, out int earlier);
            if (rank > 0)
                return ResolveRingPoint(position, target, leader, rank, earlier, dt);
            ServerSeatLeader();

            Vector3 head = target.gameplayCamera.transform.position;
            Vector3 flat = position - head;
            flat.y = 0f;
            float radius = flat.magnitude;
            Vector3 bearing = radius >= 1e-2f ? flat / radius : -target.transform.forward.normalized;

            float free = float.PositiveInfinity;
            if (Physics.SphereCast(head, SecurityDroneMath.AvoidanceRadiusMeters, bearing, out RaycastHit hit,
                SecurityDroneMath.ChaseStandoffMeters, FlightMask, QueryTriggerInteraction.Ignore))
            {
                free = hit.distance - SecurityDroneMath.CastSkinMeters;
            }
            _chaseRadius = radius;
            _chaseStandoff = SecurityDroneMath.ChaseStandoffFor(free);
            _chaseHoldRadius = SecurityDroneMath.ChaseHoldRadius(radius, _chaseStandoff);
            return head + bearing * _chaseHoldRadius;
        }

        // #1878 C9: the leader of the drones chasing this drone's target (the one no other ranks ahead of; this drone when none
        // does) and this drone's rank among them. Fills RingEarlier* with the places of the drones ranked ahead of this one.
        private SecurityDroneAI ServerRingLeader(out int rank, out int earlier)
        {
            SecurityDroneAI leader = this;
            rank = 0;
            earlier = 0;
            ulong target = _target.Value;
            for (int i = 0; i < LiveDrones.Count; i++)
            {
                SecurityDroneAI other = LiveDrones[i];
                if (other == null || other == this || other.IsDead || !other._serverInitialised || other._state != DroneState.Chasing
                    || other._target.Value != target || !SecurityDroneMath.RanksAhead(other.FeedSlot, other.DroneId, FeedSlot, DroneId))
                {
                    continue;
                }
                rank++;
                if (SecurityDroneMath.RanksAhead(other.FeedSlot, other.DroneId, leader.FeedSlot, leader.DroneId))
                    leader = other;
                // A drone that has not placed itself yet this chase has no place to keep clear of.
                if (earlier >= ScratchCapacity || float.IsNaN(other._ringOffset))
                    continue;
                RingEarlierOffsets[earlier] = other._ringOffset;
                RingEarlierTargets[earlier] = other._ringTarget;
                RingEarlierRadii[earlier] = float.IsNaN(other._chaseStandoff) ? SecurityDroneMath.ChaseStandoffMeters : other._chaseStandoff;
                earlier++;
            }
            return leader;
        }

        // #1878 C9: the leader's place is its own bearing (C8 as before); its standoff is the radius the others keep clear of.
        private void ServerSeatLeader()
        {
            _ringRank = 0;
            _ringLeaderId = DroneId;
            _ringPlace = SecurityDroneMath.RingWaitPlace;
            _ringWaiting = false;
            _ringPinned = false;
            _ringTarget = 0f;
            _ringOffset = 0f;
        }

        // Leaving the chase: the next chase starts from where the drone is.
        private void ClearRing()
        {
            _ringRank = -1;
            _ringLeaderId = NoRingLeader;
            _ringPlace = SecurityDroneMath.RingWaitPlace;
            _ringWaiting = false;
            _ringPinned = false;
            _ringTarget = 0f;
            _ringOffset = float.NaN;
        }

        // #1878 C9: a drone ranked behind the leader holds its own place: at its place angle from the leader's bearing, with the C8
        // standoff that fits along that bearing and the C8 hold band, plus an angular hold band. A place that would come within the
        // clearance of an earlier drone's place is pushed out behind it, so a drone moving between places goes round, never
        // through, the others; a drone with no ring place that fits waits behind the leader. Every peer sees only the position.
        private Vector3 ResolveRingPoint(Vector3 position, PlayerControllerB target, SecurityDroneAI leader, int rank, int earlier, float dt)
        {
            Vector3 head = target.gameplayCamera.transform.position;
            Vector3 leaderFlat = leader.transform.position - head;
            leaderFlat.y = 0f;
            float leaderRadius = leaderFlat.magnitude;
            Vector3 leaderBearing = leaderRadius >= 1e-2f ? leaderFlat / leaderRadius : -target.transform.forward.normalized;
            Vector3 flat = position - head;
            flat.y = 0f;
            float radius = flat.magnitude;
            Vector3 bearing = radius >= 1e-2f ? flat / radius : leaderBearing;
            float actual = Vector3.SignedAngle(leaderBearing, bearing, Vector3.up);

            // New to the ring, or a new leader: the place angle starts where the drone is, so nothing snaps.
            if (_ringLeaderId != leader.DroneId)
            {
                _ringLeaderId = leader.DroneId;
                _ringOffset = actual;
                _ringTarget = actual;
                _ringPlace = SecurityDroneMath.RingWaitPlace;
                _ringClaimAt = 0f;
            }
            _ringRank = rank;
            if (Time.time >= _ringClaimAt)
            {
                _ringClaimAt = Time.time + AIIntervalSeconds;
                ServerClaimRingPlace(head, leaderBearing, earlier);
            }

            _ringOffset = SecurityDroneMath.EaseRingOffset(_ringOffset, _ringTarget, dt);
            float hold = SecurityDroneMath.RingHoldDegrees(actual, _ringOffset);
            Vector3 direction = hold == actual ? bearing : Quaternion.AngleAxis(hold, Vector3.up) * leaderBearing;
            float wanted = SecurityDroneMath.RingWantedRadius(_ringOffset, RingEarlierOffsets, RingEarlierRadii, earlier, _ringWaiting);
            float free = float.PositiveInfinity;
            if (Physics.SphereCast(head, SecurityDroneMath.AvoidanceRadiusMeters, direction, out RaycastHit hit,
                wanted, FlightMask, QueryTriggerInteraction.Ignore))
            {
                free = hit.distance - SecurityDroneMath.CastSkinMeters;
            }
            _chaseRadius = radius;
            _chaseStandoff = SecurityDroneMath.RingStandoffFor(free, wanted);
            // A wall that cuts the waiting place into the shock reach or onto a drone ahead (the leader's point): the drone holds
            // where it is rather than closing in, which could take it through the player's head. Pinned there, it cannot give way
            // to a drone of its hunt nearer the player, so the leader backing off the player stops short of it (ServerGatherYields).
            _ringPinned = SecurityDroneMath.RingWaitPinned(_ringWaiting, _chaseStandoff, wanted, _ringOffset, RingEarlierOffsets, RingEarlierRadii, earlier);
            if (_ringPinned)
            {
                _chaseHoldRadius = radius;
                return position;
            }
            _chaseHoldRadius = SecurityDroneMath.ChaseHoldRadius(radius, _chaseStandoff);
            return head + direction * _chaseHoldRadius;
        }

        // #1878 C9: every AI interval, and at once on joining the ring or a new leader: keep the held place while it still fits, else
        // take the fitting place nearest the drone's place angle, else wait behind the leader. A place's fit is the C8 head
        // sphere-cast along its bearing; the drones ranked ahead are kept clear of where they are going.
        private void ServerClaimRingPlace(Vector3 head, Vector3 leaderBearing, int earlier)
        {
            for (int i = 0; i < SecurityDroneMath.RingPlaceCount; i++)
            {
                Vector3 direction = Quaternion.AngleAxis(SecurityDroneMath.RingPlaceDegrees(i), Vector3.up) * leaderBearing;
                float free = float.PositiveInfinity;
                if (Physics.SphereCast(head, SecurityDroneMath.AvoidanceRadiusMeters, direction, out RaycastHit hit,
                    SecurityDroneMath.ChaseStandoffMeters, FlightMask, QueryTriggerInteraction.Ignore))
                {
                    free = hit.distance - SecurityDroneMath.CastSkinMeters;
                }
                RingFits[i] = SecurityDroneMath.ChaseStandoffFor(free);
            }
            _ringPlace = SecurityDroneMath.ChooseRingPlace(_ringPlace, _ringOffset, RingFits, RingEarlierTargets, RingEarlierRadii, earlier);
            _ringWaiting = _ringPlace == SecurityDroneMath.RingWaitPlace;
            _ringTarget = _ringWaiting ? 0f : SecurityDroneMath.RingPlaceDegrees(_ringPlace);
        }

        // #1878 C9: the live drones near enough to give way to this frame: ranked ahead of this one, or unable to give way (launching,
        // docking, staggered, or a waiter of this drone's hunt pinned by a wall behind this drone). #1904 S6: within one home queue
        // (homeLeader from ServerHomeQueue) the leader gives way to none of its followers and a follower gives way to its leader as to a
        // drone that cannot give way (SecurityDroneMath.GivesWayInHomeQueue). YieldHard marks the ones this drone may not close on (its
        // own hunt, or one that cannot give way); the rest only push it apart. Fills Yield*; at most ScratchCapacity.
        private int ServerGatherYields(Vector3 position, float reach, SecurityDroneAI homeLeader)
        {
            int count = 0;
            Vector3 side = transform.right;
            bool homing = IsHomeLeg(_state);
            bool hunting = SecurityDroneHunt.IsHunt(_state) && _target.Value != NoTarget;
            for (int i = 0; i < LiveDrones.Count && count < ScratchCapacity; i++)
            {
                SecurityDroneAI other = LiveDrones[i];
                if (other == null || other == this || other.IsDead)
                    continue;
                bool sameHunt = hunting && SecurityDroneHunt.IsHunt(other._state) && other._target.Value == _target.Value;
                bool pinnedInHunt = sameHunt && other._ringPinned && PinnedAgainstThis(position, other);
                bool otherGivesWay = SecurityDroneMath.CanGiveWay(other._state == DroneState.Launching || other._state == DroneState.Docking,
                    other._staggerRunning, pinnedInHunt);
                bool hard;
                if (SecurityDroneMath.SameHomeQueue(_homeBayId, _homeVent.Value, homing, other._homeBayId, other._homeVent.Value, IsHomeLeg(other._state)))
                {
                    if (!SecurityDroneMath.GivesWayInHomeQueue(homeLeader == this, homeLeader == other, FeedSlot, DroneId, other.FeedSlot, other.DroneId,
                        otherGivesWay, out hard))
                    {
                        continue;
                    }
                }
                else
                {
                    if (!SecurityDroneMath.GivesWayTo(FeedSlot, DroneId, other.FeedSlot, other.DroneId, otherGivesWay))
                        continue;
                    hard = SecurityDroneMath.HoldsBackFrom(sameHunt, otherGivesWay);
                }
                Vector3 offset = position - other.transform.position;
                if (SecurityDroneMath.SeparationFrom(offset.x, offset.y, offset.z, side.x, side.z, reach,
                    out YieldAwayX[count], out YieldAwayZ[count], out YieldGap[count]))
                {
                    YieldHard[count] = hard;
                    count++;
                }
            }
            return count;
        }

        // #1878 C9: whether a pinned waiter of this drone's hunt sits farther from their player than this drone, between it and the
        // wall (SecurityDroneMath.PinnedAgainst). Flat radii from the player's camera; no player, no pinning against.
        private bool PinnedAgainstThis(Vector3 position, SecurityDroneAI waiter)
        {
            PlayerControllerB target = ResolveTarget(_target.Value);
            if (target == null)
                return false;
            Vector3 head = target.gameplayCamera.transform.position;
            Vector3 own = position - head;
            own.y = 0f;
            Vector3 pinned = waiter.transform.position - head;
            pinned.y = 0f;
            return SecurityDroneMath.PinnedAgainst(waiter._ringPinned, own.magnitude, pinned.magnitude);
        }

        // #1904 S6: this drone's home queue: the live drones with its home (SecurityDroneMath.SameHomeQueue) going home, holding or
        // docking, in SecurityDroneMath.HomeQueueRanksAhead order (docking, then the one already leading, then the nearer its home point,
        // then the lower id). Derived from the live drones on every call; returns the leader (this drone when none ranks ahead) and this
        // drone's index, and marks this drone's lead for the next call. Host, in a homeward state only.
        private SecurityDroneAI ServerHomeQueue(out int index)
        {
            Vector3 position = transform.position;
            bool docking = _state == DroneState.Docking;
            float distance = Vector3.Distance(position, ResolveHomePoint(position));
            SecurityDroneAI leader = this;
            bool leaderDocking = docking;
            bool leaderLead = _homeLead;
            float leaderDistance = distance;
            index = 0;
            for (int i = 0; i < LiveDrones.Count; i++)
            {
                SecurityDroneAI other = LiveDrones[i];
                if (other == null || other == this || other.IsDead || !other._serverInitialised
                    || !SecurityDroneMath.SameHomeQueue(_homeBayId, _homeVent.Value, true, other._homeBayId, other._homeVent.Value, IsHomeLeg(other._state)))
                {
                    continue;
                }
                Vector3 otherPosition = other.transform.position;
                bool otherDocking = other._state == DroneState.Docking;
                float otherDistance = Vector3.Distance(otherPosition, other.ResolveHomePoint(otherPosition));
                if (!SecurityDroneMath.HomeQueueRanksAhead(otherDocking, other._homeLead, otherDistance, other.DroneId, docking, _homeLead, distance, DroneId))
                    continue;
                index++;
                if (SecurityDroneMath.HomeQueueRanksAhead(otherDocking, other._homeLead, otherDistance, other.DroneId, leaderDocking, leaderLead, leaderDistance,
                    leader.DroneId))
                {
                    leader = other;
                    leaderDocking = otherDocking;
                    leaderLead = other._homeLead;
                    leaderDistance = otherDistance;
                }
            }
            _homeLead = index == 0;
            return leader;
        }

        private static bool IsHomeLeg(DroneState state)
        {
            return state == DroneState.Returning || state == DroneState.Holding || state == DroneState.Docking;
        }

        private Vector3 ResolveSteeringPoint(Vector3 position, Vector3 desired)
        {
            Vector3 toDesired = desired - position;
            float distance = toDesired.magnitude;
            if (distance < 0.05f)
                return desired;

            if (Time.time >= _forcePathUntil && distance <= DirectFlightRangeMeters && IsFlightClear(position, toDesired / distance, distance))
            {
                _cornerCount = 0;
                return desired;
            }

            if (Time.time >= _pathRefreshAt)
                RecomputePath(position, desired);
            if (_cornerCount == 0)
                return desired;

            while (_cornerIndex < _cornerCount && HorizontalDistance(position, _corners[_cornerIndex]) <= CornerReachedMeters)
                _cornerIndex++;
            if (_cornerIndex >= _cornerCount)
                return desired;

            Vector3 corner = _corners[_cornerIndex];
            return new Vector3(corner.x, ClampAltitude(corner.x, corner.z, corner.y), corner.z);
        }

        private void RecomputePath(Vector3 position, Vector3 desired)
        {
            _pathRefreshAt = Time.time + PathRefreshSeconds;
            _cornerCount = 0;
            _cornerIndex = 0;
            if (_path == null)
                return;
            if (!NavMesh.SamplePosition(FloorPointBelow(position), out NavMeshHit from, NavSampleRadiusMeters, NavMesh.AllAreas))
                return;
            if (!NavMesh.SamplePosition(FloorPointBelow(desired), out NavMeshHit to, NavSampleRadiusMeters, NavMesh.AllAreas))
                return;
            if (!NavMesh.CalculatePath(from.position, to.position, NavMesh.AllAreas, _path) || _path.status == NavMeshPathStatus.PathInvalid)
                return;
            _cornerCount = _path.GetCornersNonAlloc(_corners);
            _cornerIndex = _cornerCount > 1 ? 1 : 0;
        }

        private void Step(Vector3 position, Vector3 steer, float speed, float dt, PlayerControllerB target, int yields, bool queueHold)
        {
            Vector3 flat = steer - position;
            flat.y = 0f;
            if (flat.sqrMagnitude > 1e-4f)
            {
                // A lintel or low ceiling just ahead pulls the drone down before it reaches it.
                Vector3 ahead = position + flat.normalized * Mathf.Min(LookAheadMeters, flat.magnitude);
                float aheadFloor = FloorBelow(ahead);
                steer.y = Mathf.Min(steer.y, ClampAltitude(ahead.x, ahead.z, aheadFloor, steer.y));
            }

            Vector3 delta = steer - position;
            float distance = delta.magnitude;
            // #1878 C9: a drone giving way never closes inside the separation on a drone of its own hunt or one that cannot give way;
            // with none near the step is unchanged. A cut that stops it marks the time as held back, not as no progress.
            if (yields > 0 && distance > 0.001f && GiveWay(ref delta, ref distance, Mathf.Min(speed * dt, distance), yields))
                _heldBackAt = Time.time;
            Vector3 moved = Vector3.zero;
            if (distance > 0.001f)
            {
                Vector3 direction = delta / distance;
                float stepLength = Mathf.Min(speed * dt, distance);
                Vector3 move = direction * stepLength;
                if (Physics.SphereCast(position, SecurityDroneMath.AvoidanceRadiusMeters, direction, out RaycastHit hit,
                    stepLength + SecurityDroneMath.CastSkinMeters, FlightMask, QueryTriggerInteraction.Ignore))
                {
                    if (TryOpenDoor(hit.collider))
                    {
                        move = Vector3.zero;
                    }
                    else
                    {
                        Vector3 slide = Vector3.ProjectOnPlane(move, hit.normal);
                        float slideLength = slide.magnitude;
                        if (slideLength > 0.001f && !Physics.SphereCast(position, SecurityDroneMath.AvoidanceRadiusMeters, slide / slideLength,
                            out _, slideLength + SecurityDroneMath.CastSkinMeters, FlightMask, QueryTriggerInteraction.Ignore))
                        {
                            move = slide;
                        }
                        else
                        {
                            // Blocked both ways: hold this frame and route along the NavMesh.
                            move = Vector3.zero;
                            _forcePathUntil = Time.time + BlockedRepathSeconds;
                            _pathRefreshAt = 0f;
                        }
                    }
                }
                transform.position = position + move;
                moved = move;
            }

            if (yields > 0)
                Separate(yields, dt);
            if ((transform.position - position).sqrMagnitude < RestMoveMeters * RestMoveMeters)
                ServerSyncAtRest(queueHold);

            Vector3 look = target != null ? target.gameplayCamera.transform.position - position : moved;
            FaceTowards(look, dt);
        }

        // #1878 C9: this frame's step cut so it closes on no drone it holds back from (YieldHard) past MinDroneSeparationMeters
        // (inside it, not at all); the sideways part is kept, and drones it only gives way to softly leave the step alone. The cut
        // step then takes the normal sphere-cast, slide and door path in Step. True when the cut stopped the drone.
        private static bool GiveWay(ref Vector3 delta, ref float distance, float stepLength, int yields)
        {
            int hard = 0;
            for (int i = 0; i < yields; i++)
            {
                if (YieldHard[i])
                    hard++;
            }
            if (hard == 0)
                return false;

            Vector3 move = delta / distance * stepLength;
            float moveX = move.x;
            float moveZ = move.z;
            for (int i = 0; i < yields; i++)
            {
                if (YieldHard[i])
                    SecurityDroneMath.LimitApproach(ref moveX, ref moveZ, YieldAwayX[i], YieldAwayZ[i], YieldGap[i]);
            }
            delta = new Vector3(moveX, move.y, moveZ);
            distance = delta.magnitude;
            return SecurityDroneMath.GiveWayStalls(stepLength, distance);
        }

        // #1878 C9: vanilla sends a position only past updatePositionThreshold (0.35 m), so a drone resting beside another could
        // show on clients up to 0.35 m from where it rests. Once at rest within RestSyncRangeMeters of another live drone and more
        // than RestSyncMeters from the position clients last got, it sends that position once through the same vanilla sync.
        // #1904 S6: a follower holding its place in a home queue (queueHold) waits there until the drones ahead have docked, often
        // outside that range of every drone (its place is 2 m per queue index from the home point), so it sends wherever it rests.
        private void ServerSyncAtRest(bool queueHold)
        {
            Vector3 here = transform.position;
            if ((here - serverPosition).sqrMagnitude <= SecurityDroneMath.RestSyncMeters * SecurityDroneMath.RestSyncMeters)
                return;
            if (!queueHold && !RestsNearAnotherDrone(here))
                return;
            float threshold = updatePositionThreshold;
            updatePositionThreshold = SecurityDroneMath.RestSyncMeters;
            try
            {
                SyncPositionToClients();
            }
            finally
            {
                updatePositionThreshold = threshold;
            }
        }

        private bool RestsNearAnotherDrone(Vector3 here)
        {
            float range = SecurityDroneMath.RestSyncRangeMeters;
            for (int i = 0; i < LiveDrones.Count; i++)
            {
                SecurityDroneAI other = LiveDrones[i];
                if (other != null && other != this && !other.IsDead && (other.transform.position - here).sqrMagnitude <= range * range)
                    return true;
            }
            return false;
        }

        // #1878 C9: the push apart from drones being given way to, after the flight step, on its own 0.45 m sphere-cast against the
        // flight mask: it stops short of walls and doors, opens no door and starts no re-path.
        private void Separate(int yields, float dt)
        {
            float pushX = 0f;
            float pushZ = 0f;
            for (int i = 0; i < yields; i++)
                SecurityDroneMath.AddSeparationPush(YieldAwayX[i], YieldAwayZ[i], YieldGap[i], ref pushX, ref pushZ);
            float length = Mathf.Sqrt(pushX * pushX + pushZ * pushZ);
            float wanted = SecurityDroneMath.SeparationStep(length, dt);
            if (wanted <= 0f)
                return;
            var direction = new Vector3(pushX / length, 0f, pushZ / length);
            Vector3 from = transform.position;
            float free = float.NaN;
            if (Physics.SphereCast(from, SecurityDroneMath.AvoidanceRadiusMeters, direction, out RaycastHit hit,
                wanted + SecurityDroneMath.CastSkinMeters, FlightMask, QueryTriggerInteraction.Ignore))
            {
                free = hit.distance;
            }
            float step = SecurityDroneMath.ClampPushStep(wanted, free);
            if (step > 0f)
                transform.position = from + direction * step;
        }

        private void MoveDirect(Vector3 position, Vector3 destination, float speed, float dt)
        {
            Vector3 next = Vector3.MoveTowards(position, destination, speed * dt);
            transform.position = next;
            if (_state == DroneState.Launching)
                FaceTowards(next - position, dt);
        }

        private void FaceTowards(Vector3 direction, float dt)
        {
            direction.y = 0f;
            if (direction.sqrMagnitude < 1e-6f)
                return;
            Quaternion wanted = Quaternion.LookRotation(direction.normalized, Vector3.up);
            transform.rotation = Quaternion.RotateTowards(transform.rotation, wanted, YawTurnDegreesPerSecond * dt);
        }

        // Unlocked doors open the vanilla enemy way (DoorLock.OnTriggerStay): the animated trigger
        // toggled open plus OpenDoorAsEnemyServerRpc. Returns true while the drone should wait.
        private bool TryOpenDoor(Collider collider)
        {
            if (collider == null)
                return false;
            DoorLock door = collider.GetComponentInParent<DoorLock>();
            if (door == null || door.isLocked)
                return false;
            AnimatedObjectTrigger trigger = door.GetComponent<AnimatedObjectTrigger>();
            if (trigger == null)
                return false;
            if (trigger.boolValue || door.isDoorOpened)
                return Time.time < _doorRetryAt;
            if (Time.time < _doorRetryAt)
                return true;

            _doorRetryAt = Time.time + DoorRetrySeconds;
            trigger.TriggerAnimationNonPlayer(useSecondaryAudiosOnAnimatedObjects, overrideBool: true);
            door.OpenDoorAsEnemyServerRpc();
            return true;
        }

        private bool IsFlightClear(Vector3 position, Vector3 direction, float distance)
        {
            return !Physics.SphereCast(position, SecurityDroneMath.AvoidanceRadiusMeters, direction, out _, distance,
                FlightMask, QueryTriggerInteraction.Ignore);
        }

        private Vector3 HoverPointAbove(Vector3 point)
        {
            float floor = FloorBelow(point);
            return new Vector3(point.x, ClampAltitude(point.x, point.z, floor), point.z);
        }

        private float ClampAltitude(float x, float z, float floorY)
        {
            return ClampAltitude(x, z, floorY, floorY + SecurityDroneMath.HoverHeightMeters);
        }

        // Hover height under the ceiling's clearance, never below the floor clearance.
        private float ClampAltitude(float x, float z, float floorY, float wantedY)
        {
            float y = wantedY;
            var origin = new Vector3(x, floorY + 0.25f, z);
            if (Physics.Raycast(origin, Vector3.up, out RaycastHit ceiling, SecurityDroneMath.HoverHeightMeters + CeilingProbeExtraMeters,
                FlightMask, QueryTriggerInteraction.Ignore))
            {
                y = Mathf.Min(y, ceiling.point.y - CeilingClearanceMeters);
            }
            return Mathf.Max(y, floorY + MinFloorClearanceMeters);
        }

        private float FloorBelow(Vector3 point)
        {
            Vector3 origin = point + Vector3.up * 0.5f;
            if (Physics.Raycast(origin, Vector3.down, out RaycastHit hit, FloorProbeMeters, RoomMask, QueryTriggerInteraction.Ignore))
                return hit.point.y;
            if (NavMesh.SamplePosition(point, out NavMeshHit nav, NavSampleRadiusMeters, NavMesh.AllAreas))
                return nav.position.y;
            return point.y - SecurityDroneMath.HoverHeightMeters;
        }

        private Vector3 FloorPointBelow(Vector3 point)
        {
            return new Vector3(point.x, FloorBelow(point), point.z);
        }

        private bool WithinHomeArrival(Vector3 home)
        {
            return (transform.position - home).sqrMagnitude <= HomeArrivalMeters * HomeArrivalMeters;
        }

        // The bay's launch point or the hover point in front of the home vent; fallback when neither exists.
        private Vector3 ResolveHomePoint(Vector3 fallback)
        {
            if (_homeVent.Value >= 0)
                return _ventHomePoint;
            return _homeBay != null ? _homeBay.LaunchPoint : fallback;
        }

        private void SetState(DroneState next)
        {
            _state = next;
            _cornerCount = 0;
            _cornerIndex = 0;
            _pathRefreshAt = 0f;
            _bestProgressDistance = float.PositiveInfinity;
            _noProgressSeconds = 0f;
            // #1878 C9: off the chase the drone holds no ring place; a new chase seats it from where it is.
            if (next != DroneState.Chasing)
                ClearRing();
            // #1904 S6: a drone sent off again (re-armed while returning, holding or docking) leaves its home queue and its lead.
            if (!IsHomeLeg(next))
                _homeLead = false;
            bool lookingAround = next == DroneState.LookingAround;
            if (_lookingAround.Value != lookingAround)
                _lookingAround.Value = lookingAround;
        }

        // The vanilla room mask; doors are not in it. The floor probe uses it.
        private static int RoomMask => StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;

        // Room geometry plus the InteractableObject layer, where door panels and other solid interactables live, so a closed
        // door stops the drone and its sight alike.
        private int FlightMask
        {
            get
            {
                if (_flightMask == 0)
                    _flightMask = SecurityDroneMath.FlightMask(RoomMask, LayerMask.NameToLayer("InteractableObject"));
                return _flightMask;
            }
        }

        // The lens (the feed camera's anchor), or the drone's centre without one.
        private Vector3 LensPosition => _cameraAnchor != null ? _cameraAnchor.position : transform.position;

        // Nothing the drone flies against (walls, closed doors) lies between the two points.
        private bool LineClear(Vector3 from, Vector3 to) => !Physics.Linecast(from, to, FlightMask, QueryTriggerInteraction.Ignore);

        private static readonly Func<PlayerControllerB, bool> GearHides = ArmoryProtectionBridge.TryHideFromMachine;

        // Host: the hunt's line from the lens to a player's head. A flinch, a charge in progress and contact read LineClear itself.
        private bool SeesHead(PlayerControllerB player, Vector3 lens, Vector3 head, bool marked, bool knownBefore) =>
            SecurityDroneHunt.LineSeen(LineClear(lens, head), marked, knownBefore, Vector3.Distance(lens, head),
                SecurityDroneSettings.BreakOffDistanceMeters, player, GearHides);

        private static float HorizontalDistance(Vector3 a, Vector3 b)
        {
            float x = a.x - b.x;
            float z = a.z - b.z;
            return Mathf.Sqrt(x * x + z * z);
        }

        // ------------------------------------------------------------------
        // Targets and sight (host decisions, every-peer presentation)
        // ------------------------------------------------------------------

        // A target is valid while controlled, alive, connected, targetable and inside the facility.
        private PlayerControllerB ResolveTarget(ulong playerIndex)
        {
            if (playerIndex == NoTarget || StartOfRound.Instance == null)
                return null;
            PlayerControllerB[] players = StartOfRound.Instance.allPlayerScripts;
            if (players == null || playerIndex >= (ulong)players.Length)
                return null;
            PlayerControllerB player = players[(int)playerIndex];
            if (player == null || !player.isPlayerControlled || player.isPlayerDead || player.disconnectedMidGame
                || !player.isInsideFactory || player.gameplayCamera == null
                || !PlayerIsTargetable(player, cannotBeInShip: true, overrideInsideFactoryCheck: false, checkForMineshaftStartTile: false))
            {
                return null;
            }
            return player;
        }

        // ------------------------------------------------------------------
        // Presentation (every peer)
        // ------------------------------------------------------------------

        private void ResolveNodes()
        {
            if (_nodesResolved)
                return;
            _nodesResolved = true;
            _body = transform.Find(SecurityDroneNodes.DroneBody);
            _lensGimbal = transform.Find(SecurityDroneNodes.DroneLensGimbal);
            if (_lensGimbal != null)
                _gimbalRest = _lensGimbal.localRotation;
            _cameraAnchor = transform.Find(SecurityDroneNodes.DroneCameraAnchor);
            Transform spotlight = transform.Find(SecurityDroneNodes.DroneSpotlight);
            _spotlight = spotlight != null ? spotlight.GetComponent<Light>() : null;
            Transform hover = transform.Find(SecurityDroneNodes.DroneBeepAnchor + "/" + SecurityDroneAssets.HoverLoopObjectName);
            _hoverSource = hover != null ? hover.GetComponent<AudioSource>() : null;
            Transform charge = transform.Find(SecurityDroneNodes.DroneBeepAnchor + "/" + SecurityDroneAssets.ChargeAudioObjectName);
            _chargeSource = charge != null ? charge.GetComponent<AudioSource>() : null;
            Transform lens = transform.Find(SecurityDroneNodes.DroneLens);
            _lensRenderer = lens != null ? lens.GetComponent<Renderer>() : null;
            Material lensMaterial = _lensRenderer != null ? _lensRenderer.sharedMaterial : null;
            _lensGlowable = lensMaterial != null && lensMaterial.HasProperty(EmissiveColorId);
            if (_lensGlowable)
                _lensEmissive = lensMaterial.GetVector(EmissiveColorId);
            _lensFlash = transform.Find(SecurityDroneNodes.DroneLensFlash);
            // Cached before the death sparks exist, so hiding the remains leaves the last sparks flying.
            _renderers = GetComponentsInChildren<Renderer>(true);
            Transform hit = transform.Find(SecurityDroneNodes.DroneCollider);
            _hitCollider = hit != null ? hit.GetComponent<Collider>() : null;
            _scanNode = GetComponentInChildren<ScanNodeProperties>(true);
            _scanCollider = _scanNode != null ? _scanNode.GetComponent<Collider>() : null;
        }

        private void OnChasingChanged(bool previous, bool current)
        {
            ApplyAnimatorState();
        }

        private void OnDeadChanged(bool previous, bool current)
        {
            if (!current)
                return;
            isEnemyDead = true;
            ApplyDeadPresentation(live: true);
        }

        private void OnFeedSlotChanged(int previous, int current)
        {
            RefreshFeed();
        }

        // A look-around starts where the drone lost its target: the sweep restarts and the lost beep plays. A late joiner never sees
        // this change, so it plays no beep.
        private void OnLookingAroundChanged(bool previous, bool current)
        {
            if (current)
                _sweepElapsed = 0f;
            if (SecurityDroneChirps.Starts(previous, current, IsDead) && PlayVoice(SecurityDroneAssets.ChirpLostClip))
                _lostBeeps++;
        }

        // A flinch starts: the body wobbles back along the drone's own back (peers do not know who caused it) and the hit beep
        // plays, with no flicker, sparks or metal hit sound. A late joiner never sees this change, so it plays neither.
        private void OnFlinchingChanged(bool previous, bool current)
        {
            if (!SecurityDroneChirps.Starts(previous, current, IsDead))
                return;
            if (PlayVoice(SecurityDroneAssets.ChirpHitClip))
                _flinchBeeps++;
            if (_hitFlickerRunning)
                EndHitFlicker();
            _hitAwayDirection = FlatAwayFrom(null);
            _hitElapsed = 0f;
            _reactionSeconds = SecurityDroneMath.FlinchSeconds;
            _hitReacting = true;
        }

        private void ApplyAnimatorState()
        {
            if (creatureAnimator == null)
                return;
            bool dead = IsDead;
            creatureAnimator.SetBool(ChasingParameter, _chasing.Value && !dead);
            creatureAnimator.SetBool(DeadParameter, dead);
        }

        // Idempotent: KillEnemy (with its one-shot) and the Dead variable both land here, live; a late joiner's
        // spawn lands here with live false and skips straight to the hidden remains.
        private void ApplyDeadPresentation(bool live)
        {
            if (_deadPresented)
                return;
            _deadPresented = true;
            EndHitReaction();
            ClearZapPresentation();
            if (_hoverSource != null)
                _hoverSource.Stop();
            SwitchLampsOff();
            DisposeFeed();
            ApplyAnimatorState();
            if (!live)
            {
                HideRemains();
                return;
            }
            _deathBeatRunning = true;
            _deathElapsed = 0f;
            _sparkCursor = -1f;
        }

        private void UpdatePresentation(float dt)
        {
            bool lightOn = SecurityDroneMath.LampsOn(IsDead, _deathBeatRunning, _blasted, _deathElapsed, _hitFlickerRunning, _hitElapsed);
            if (_spotlight != null && _spotlight.enabled != lightOn)
            {
                if (lightOn)
                    SecurityDroneAssets.ConfigureSpotlight(_spotlight);
                _spotlight.enabled = lightOn;
            }
            UpdateBodyGlow(lightOn);
            if (_chirps.TickHitBeep(dt, IsDead) && PlayVoice(SecurityDroneAssets.ChirpHitClip))
                _hitBeeps++;
        }

        // The body glow is on and off with the spotlight; its colour follows the replicated chase flag on every peer. A value is
        // written only when it differs from the light's own, which also puts back one HDRP replaced.
        private void UpdateBodyGlow(bool lightOn)
        {
            if (_bodyGlow == null)
            {
                if (!lightOn)
                    return;
                BuildBodyGlow();
            }
            if (_bodyGlow.enabled != lightOn)
                _bodyGlow.enabled = lightOn;
            if (!lightOn)
                return;
            Color color = SecurityDroneMath.StateColor(_chasing.Value);
            if (_bodyGlow.color != color)
                _bodyGlow.color = color;
            if (!Mathf.Approximately(_bodyGlow.range, SecurityDroneMath.BodyGlowRangeMeters))
                _bodyGlow.range = SecurityDroneMath.BodyGlowRangeMeters;
            if (_bodyGlowData.lightUnit != LightUnit.Lumen || !Mathf.Approximately(_bodyGlowData.intensity, SecurityDroneMath.BodyGlowLumens))
                _bodyGlowData.SetIntensity(SecurityDroneMath.BodyGlowLumens, LightUnit.Lumen);
        }

        // A point light without shadows at the body's centre, built like the zap light.
        private void BuildBodyGlow()
        {
            var holder = new GameObject(BodyGlowObjectName);
            holder.transform.SetParent(_body != null ? _body : transform, false);
            _bodyGlowData = holder.AddHDLight(HDLightTypeAndShape.Point);
            _bodyGlow = holder.GetComponent<Light>();
            _bodyGlow.shadows = LightShadows.None;
            _bodyGlow.enabled = false;
        }

        private void SwitchLampsOff()
        {
            if (_spotlight != null)
                _spotlight.enabled = false;
            if (_bodyGlow != null)
                _bodyGlow.enabled = false;
        }

        // ------------------------------------------------------------------
        // Hit reaction (every peer, cosmetic only, #1878 C7)
        // ------------------------------------------------------------------

        // Every peer's own reaction to a non-lethal hit; each hit restarts it, and the hit beep follows the metal hit
        // (SecurityDroneChirps.HitBeepDelaySeconds). The host also staggers the flight, except while launching or docking, which carry on.
        private void BeginHitReaction(PlayerControllerB playerWhoHit)
        {
            Vector3 away = FlatAwayFrom(playerWhoHit);

            _hitAwayDirection = away;
            _hitElapsed = 0f;
            _reactionSeconds = SecurityDroneMath.StaggerSeconds;
            _hitReacting = true;
            _hitFlickerRunning = true;
            _hitReactions++;

            Vector3 body = _body != null ? _body.position : transform.position;
            EmitSparks(SecurityDroneMath.HitSparkParticles, body - away * HitSparkOffsetMeters);
            AudioClip clip = _hitClip;
            if (creatureSFX != null && clip != null)
            {
                creatureSFX.PlayOneShot(clip, HitSoundVolume);
                WalkieTalkie.TransmitOneShotAudio(creatureSFX, clip, HitSoundVolume);
            }
            _chirps.Hit();

            if (IsServer && _serverInitialised && SecurityDroneMath.CanStagger(_state))
                ServerBeginStagger(away, SecurityDroneMath.StaggerSeconds);
        }

        // The flat direction from the player to the drone; the drone's own back without a player, or with one right below it.
        private Vector3 FlatAwayFrom(PlayerControllerB player)
        {
            Vector3 away = player != null ? transform.position - player.transform.position : Vector3.zero;
            away.y = 0f;
            if (away.sqrMagnitude < 1e-4f)
                away = Vector3.ProjectOnPlane(-transform.forward, Vector3.up);
            return away.normalized;
        }

        // After the animator and the death flash. For a hit's first 0.3 s the lens flash star sparks while the lamp is cut and
        // rests at 0 while it is lit, as between hits, and the LEDs go dark with the lamp; for the whole stagger or flinch the
        // body wobbles away. The timer advances after the frame, so the reaction's own frame shows the first step.
        private void UpdateHitReaction(float dt)
        {
            if (!_hitReacting)
                return;
            if (IsDead || !SecurityDroneMath.StaggerActive(_hitElapsed, _reactionSeconds))
            {
                EndHitReaction();
                return;
            }

            if (_hitFlickerRunning && _hitElapsed < SecurityDroneMath.HitFlickerSeconds)
            {
                bool lit = SecurityDroneMath.HitLampOn(_hitElapsed);
                if (_lensFlash != null)
                    _lensFlash.localScale = lit ? Vector3.zero : Vector3.one * DeathLensFlashScale;
                SetHitLedsDark(!lit);
            }
            else if (_hitFlickerRunning)
            {
                EndHitFlicker();
            }

            if (_body != null)
            {
                // The tilt turns the body about the horizontal axis across the hit direction, through its pivot, so its top
                // leans away from the attacker whatever pose the animator gave it.
                Quaternion pose = _body.localRotation;
                Vector3 axis = Quaternion.Inverse(_body.rotation) * Vector3.Cross(Vector3.up, _hitAwayDirection);
                _bodyTiltBase = pose;
                _body.localRotation = pose * Quaternion.AngleAxis(SecurityDroneMath.StaggerTiltAt(_hitElapsed, _reactionSeconds), axis);
                _bodyTiltApplied = true;
            }
            _hitElapsed += dt;
        }

        private void EndHitFlicker()
        {
            _hitFlickerRunning = false;
            if (_lensFlash != null && !_deathBeatRunning)
                _lensFlash.localScale = Vector3.zero;
            SetHitLedsDark(false);
        }

        // The wobble's end, death and teardown: the body pose, the lens flash star and the LEDs as the animator and the
        // material leave them.
        private void EndHitReaction()
        {
            _hitReacting = false;
            _hitElapsed = float.PositiveInfinity;
            if (_hitFlickerRunning)
                EndHitFlicker();
            RestoreBodyTilt();
        }

        private void RestoreBodyTilt()
        {
            if (!_bodyTiltApplied)
                return;
            _bodyTiltApplied = false;
            if (_body != null)
                _body.localRotation = _bodyTiltBase;
        }

        // The LEDs, the lens core and the lamp face glow from the one material's emissive map, so a property block with a
        // black emissive tint darkens them; the lens flash star keeps its glow. A null block restores the material; the lens is
        // always written by ApplyLensBlock, which puts back the lens tint and the charge glow.
        private void SetHitLedsDark(bool dark)
        {
            if (_hitLedsDark == dark)
                return;
            _hitLedsDark = dark;
            if (dark && _hitLedBlock == null)
            {
                _hitLedBlock = new MaterialPropertyBlock();
                _hitLedBlock.SetVector(EmissiveColorId, Color.black);
            }
            for (int i = 0; i < _renderers.Length; i++)
            {
                Renderer renderer = _renderers[i];
                if (renderer == null || (_lensFlash != null && renderer.transform == _lensFlash))
                    continue;
                if (renderer == _lensRenderer)
                    ApplyLensBlock();
                else
                    renderer.SetPropertyBlock(dark ? _hitLedBlock : null);
            }
        }

        // ------------------------------------------------------------------
        // Charge and zap (every peer, cosmetic only)
        // ------------------------------------------------------------------

        // After the gimbal, before the death flash and the hit reaction: the lens core glows up with the charge, a light in front of
        // the lens ramps with it and pulses at the zap, the beam runs from the lens to the zapped player's chest, and the zap holds
        // the LensFlash star (the animator's Shock flash) at 0. The view advances after the frame, so a zap's own frame shows the
        // full pulse.
        private void UpdateZapPresentation(float dt)
        {
            if (_view.HidesLensStar && _lensFlash != null)
                _lensFlash.localScale = Vector3.zero;
            UpdateLens(_view.ChargeShowing ? Mathf.Lerp(1f, SecurityDroneMath.ChargeLensGlowMultiplier, _view.ChargeProgress) : 1f);
            UpdateBeam();
            UpdateZapLight();
            _view.Tick(dt);
        }

        private void UpdateBeam()
        {
            if (_beam == null)
                return;
            bool showing = _view.BeamShowing;
            if (showing)
            {
                TrackChestPoint(_zapPlayerIndex, ref _beamEnd);
                _beam.SetPosition(0, LensPosition);
                _beam.SetPosition(1, _beamEnd);
            }
            if (_beam.enabled != showing)
                _beam.enabled = showing;
        }

        // The intensity is set on every lit frame: it ramps and pulses, and HDRP replaces a runtime light's first value with its own
        // default on a later frame.
        private void UpdateZapLight()
        {
            float pulse = _view.Pulse;
            if (pulse <= 0f && !_view.ChargeShowing)
            {
                if (_zapLight != null && _zapLight.enabled)
                    _zapLight.enabled = false;
                return;
            }
            if (_zapLight == null)
                BuildZapLight();
            bool zap = pulse > 0f;
            _zapLight.range = zap ? SecurityDroneMath.ZapLightRangeMeters : SecurityDroneMath.ChargeLightRangeMeters;
            _zapLightData.SetIntensity(zap ? SecurityDroneMath.ZapLightLumens * pulse : SecurityDroneMath.ChargeLightLumens * _view.ChargeProgress,
                LightUnit.Lumen);
            if (!_zapLight.enabled)
                _zapLight.enabled = true;
        }

        // A white point light without shadows, just in front of the lens (the camera anchor looks out along +Z).
        private void BuildZapLight()
        {
            var holder = new GameObject(ZapLightObjectName);
            holder.transform.SetParent(_cameraAnchor != null ? _cameraAnchor : transform, false);
            holder.transform.localPosition = Vector3.forward * ZapLightForwardMeters;
            _zapLightData = holder.AddHDLight(HDLightTypeAndShape.Point);
            _zapLight = holder.GetComponent<Light>();
            _zapLight.shadows = LightShadows.None;
            _zapLight.color = Color.white;
            _zapLight.enabled = false;
        }

        // The beam, built on the first zap: a world-space line on the drone's layer with the one shared white additive material.
        private void EnsureBeam()
        {
            if (_beam != null || _beamUnavailable)
                return;
            Material material = ResolveBeamMaterial();
            if (material == null)
            {
                _beamUnavailable = true;
                return;
            }
            var holder = new GameObject(BeamObjectName) { layer = gameObject.layer };
            holder.transform.SetParent(transform, false);
            LineRenderer beam = holder.AddComponent<LineRenderer>();
            beam.useWorldSpace = true;
            beam.positionCount = 2;
            beam.widthMultiplier = SecurityDroneMath.BeamWidthMeters;
            beam.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            beam.receiveShadows = false;
            beam.sharedMaterial = material;
            beam.enabled = false;
            _beam = beam;
        }

        // HDRP/Unlit, transparent and additive, white with a white emissive tint; Unlit/Color in white without HDRP.
        private static Material ResolveBeamMaterial()
        {
            if (_beamMaterial != null)
                return _beamMaterial;
            Shader hdrp = Shader.Find("HDRP/Unlit");
            Shader shader = hdrp != null ? hdrp : Shader.Find("Unlit/Color");
            if (shader == null)
            {
                if (!_beamMaterialMissingLogged)
                {
                    _beamMaterialMissingLogged = true;
                    SurveillanceBootstrap.Log?.LogWarning("[SecurityDrone] Neither HDRP/Unlit nor Unlit/Color was found; drone zaps show no beam.");
                }
                return null;
            }

            var material = new Material(shader) { name = BeamObjectName, hideFlags = HideFlags.HideAndDontSave };
            if (hdrp == null)
            {
                material.color = Color.white;
            }
            else
            {
                material.SetColor("_UnlitColor", Color.white);
                material.SetColor(EmissiveColorId, Color.white * SecurityDroneMath.BeamEmissiveIntensity);
                material.SetFloat("_SurfaceType", 1f);
                material.SetFloat("_BlendMode", 1f);
                material.SetFloat("_ZWrite", 0f);
                material.SetFloat("_SrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                material.SetFloat("_DstBlend", (float)UnityEngine.Rendering.BlendMode.One);
                material.SetFloat("_AlphaSrcBlend", (float)UnityEngine.Rendering.BlendMode.SrcAlpha);
                material.SetFloat("_AlphaDstBlend", (float)UnityEngine.Rendering.BlendMode.One);
                material.SetOverrideTag("RenderType", "Transparent");
                material.EnableKeyword("_SURFACE_TYPE_TRANSPARENT");
                material.EnableKeyword("_BLENDMODE_ADD");
                material.renderQueue = (int)UnityEngine.Rendering.RenderQueue.Transparent;
            }
            _beamMaterial = material;
            return material;
        }

        // The zapped player's chest (upper spine, else lower spine, else camera) while that player is alive and controlled; otherwise
        // the point keeps its last value.
        private static void TrackChestPoint(int playerIndex, ref Vector3 point)
        {
            PlayerControllerB[] players = StartOfRound.Instance != null ? StartOfRound.Instance.allPlayerScripts : null;
            if (players == null || playerIndex < 0 || playerIndex >= players.Length)
                return;
            PlayerControllerB player = players[playerIndex];
            if (player == null || !player.isPlayerControlled || player.isPlayerDead)
                return;
            Transform chest = player.upperSpine != null ? player.upperSpine
                : player.lowerSpine != null ? player.lowerSpine
                : player.gameplayCamera != null ? player.gameplayCamera.transform : null;
            if (chest != null)
                point = chest.position;
        }

        // The lens block follows three inputs: the hit darkening (SetHitLedsDark), the replicated chase flag and the charge glow
        // multiplier (1 is no glow). It is rewritten only when one of them changes, on every peer including a late
        // joiner's first frame.
        private void UpdateLens(float glowMultiplier)
        {
            bool chasing = _chasing.Value;
            if (glowMultiplier == _lensGlow && chasing == _lensChasing)
                return;
            _lensGlow = glowMultiplier;
            _lensChasing = chasing;
            if (!_hitLedsDark)
                ApplyLensBlock();
        }

        // The lens block is written with SetVector: HDRP's _EmissiveColor holds linear values, and a block's SetColor would
        // gamma-convert them. A material without the property takes no block.
        private void ApplyLensBlock()
        {
            if (_lensRenderer == null)
                return;
            if (!_lensGlowable)
            {
                _lensRenderer.SetPropertyBlock(null);
                return;
            }
            Color emissive = SecurityDroneMath.LensEmissive(_lensEmissive, _hitLedsDark, _lensChasing, _lensGlow);
            if (_lensBlock == null)
                _lensBlock = new MaterialPropertyBlock();
            _lensBlock.SetVector(EmissiveColorId, emissive);
            _lensRenderer.SetPropertyBlock(_lensBlock);
        }

        // Death, hidden remains and teardown: no charge sound, glow, beam or light is left showing.
        private void ClearZapPresentation()
        {
            _view.Clear();
            if (_chargeSource != null)
                _chargeSource.Stop();
            UpdateLens(1f);
            if (_beam != null)
                _beam.enabled = false;
            if (_zapLight != null)
                _zapLight.enabled = false;
        }

        // ------------------------------------------------------------------
        // Death beat and blast (every peer, cosmetic only, #1878 C6)
        // ------------------------------------------------------------------

        private void UpdateDeathBeat(float dt)
        {
            if (!_deathBeatRunning || _blasted)
                return;
            // The first frame stays at 0 so its spark burst and lamp state are the beat's opening ones.
            if (_sparkCursor >= 0f)
                _deathElapsed += dt;
            int bursts = SecurityDroneMath.SparkBurstsBetween(_sparkCursor, _deathElapsed);
            _sparkCursor = _deathElapsed;
            if (bursts > 0)
                EmitSparks(bursts * SparkParticlesPerBurst);
            if (SecurityDroneMath.DeathBlastDue(_deathElapsed))
                Blast();
        }

        // The lens flash star flickers with the lamp; LateUpdate runs after the animator, which writes it back to 0.
        private void UpdateDeathLensFlash()
        {
            if (_lensFlash == null || !_deathBeatRunning || _blasted)
                return;
            _lensFlash.localScale = SecurityDroneMath.DeathLampOn(_deathElapsed) ? Vector3.one * DeathLensFlashScale : Vector3.zero;
        }

        // The death beat's bursts leave the whole body, from the system's own shape around Body.
        private void EmitSparks(int count)
        {
            if (EnsureSparks())
                _sparks.Emit(count);
        }

        // A hit's or a zap's burst leaves one point; the system simulates in world space, so the point is a world position. A start
        // colour replaces the system's own (the zap's white).
        private void EmitSparks(int count, Vector3 position, Color? startColor = null)
        {
            if (!EnsureSparks())
                return;
            var emit = new ParticleSystem.EmitParams { position = position, applyShapeToPosition = true };
            if (startColor.HasValue)
                emit.startColor = startColor.Value;
            _sparks.Emit(emit, count);
        }

        private bool EnsureSparks()
        {
            if (_sparks != null)
                return true;
            if (_sparksUnavailable)
                return false;
            _sparks = BuildSparks();
            if (_sparks == null)
                _sparksUnavailable = true;
            return _sparks != null;
        }

        // One spark system on Body, shared by the death beat, the hit reaction and the zap, on the vanilla explosion's own particle
        // material (no new asset).
        private ParticleSystem BuildSparks()
        {
            Material material = ResolveSparksMaterial();
            if (material == null)
            {
                if (!_sparksMaterialMissingLogged)
                {
                    _sparksMaterialMissingLogged = true;
                    SurveillanceBootstrap.Log?.LogWarning(
                        "[SecurityDrone] The explosion prefab has no MainBlast or LingeringFire particle material; drone deaths, hits and zaps show no sparks.");
                }
                return null;
            }

            var holder = new GameObject(SparksObjectName);
            holder.SetActive(false);
            holder.transform.SetParent(_body != null ? _body : transform, false);
            ParticleSystem sparks = holder.AddComponent<ParticleSystem>();
            ParticleSystem.MainModule main = sparks.main;
            main.playOnAwake = false;
            main.loop = true;
            main.duration = 1f;
            main.startLifetime = new ParticleSystem.MinMaxCurve(0.18f, 0.3f);
            main.startSpeed = new ParticleSystem.MinMaxCurve(2f, 4f);
            main.startSize = new ParticleSystem.MinMaxCurve(0.02f, 0.05f);
            main.startColor = new ParticleSystem.MinMaxGradient(new Color(1f, 0.85f, 0.45f, 1f), new Color(1f, 0.55f, 0.15f, 1f));
            main.gravityModifier = 1f;
            main.maxParticles = 40;
            main.simulationSpace = ParticleSystemSimulationSpace.World;

            ParticleSystem.EmissionModule emission = sparks.emission;
            emission.rateOverTime = 0f;

            ParticleSystem.ShapeModule shape = sparks.shape;
            shape.enabled = true;
            shape.shapeType = ParticleSystemShapeType.Sphere;
            shape.radius = 0.15f;

            ParticleSystemRenderer renderer = holder.GetComponent<ParticleSystemRenderer>();
            renderer.renderMode = ParticleSystemRenderMode.Stretch;
            renderer.velocityScale = 0.04f;
            renderer.lengthScale = 1.5f;
            renderer.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            renderer.receiveShadows = false;
            renderer.sharedMaterial = material;

            holder.SetActive(true);
            sparks.Play();
            return sparks;
        }

        private static Material ResolveSparksMaterial()
        {
            if (_sparksMaterial != null)
                return _sparksMaterial;
            GameObject explosion = StartOfRound.Instance != null ? StartOfRound.Instance.explosionPrefab : null;
            _sparksMaterial = FindParticleMaterial(explosion, "MainBlast") ?? FindParticleMaterial(explosion, "LingeringFire");
            return _sparksMaterial;
        }

        private static Material FindParticleMaterial(GameObject root, string objectName)
        {
            if (root == null)
                return null;
            foreach (ParticleSystemRenderer renderer in root.GetComponentsInChildren<ParticleSystemRenderer>(true))
            {
                if (renderer != null && renderer.sharedMaterial != null
                    && string.Equals(renderer.gameObject.name, objectName, StringComparison.Ordinal))
                {
                    return renderer.sharedMaterial;
                }
            }
            return null;
        }

        // Once per peer. Purely visual: the vanilla explosion effect (no Landmine.SpawnExplosion, so no damage,
        // push, mine trigger or noise), a local camera shake, the hidden drone and its parts as debris.
        private void Blast()
        {
            if (_blasted)
                return;
            _blasted = true;
            Vector3 pos = _body != null ? _body.position : transform.position;
            SpawnExplosionEffect(pos);
            ShakeLocalCamera(pos);
            int debris = SpawnDebris(pos);
            HideRemains();
            SurveillanceBootstrap.Log?.LogInfo(
                $"[SecurityDrone] Drone #{DroneId} ({Label}) exploded at ({pos.x:0.0}, {pos.y:0.0}, {pos.z:0.0}); debris {debris}.");
        }

        // The visual part of Landmine.SpawnExplosion (Landmine.cs:381-382). Vanilla never destroys it, so a timer does.
        private static void SpawnExplosionEffect(Vector3 pos)
        {
            StartOfRound round = StartOfRound.Instance;
            RoundManager rounds = RoundManager.Instance;
            GameObject prefab = round != null ? round.explosionPrefab : null;
            GameObject container = rounds != null ? rounds.mapPropsContainer : null;
            if (prefab == null || container == null)
            {
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[SecurityDrone] Drone explosion effect skipped: no {(prefab == null ? "explosion prefab" : "round props container")}.");
                return;
            }
            GameObject fx = Instantiate(prefab, pos, Quaternion.Euler(-90f, 0f, 0f), container.transform);
            fx.SetActive(true);
            Destroy(fx, SecurityDroneMath.ExplosionEffectLifetimeSeconds);
        }

        private static void ShakeLocalCamera(Vector3 pos)
        {
            HUDManager hud = HUDManager.Instance;
            PlayerControllerB local = GameNetworkManager.Instance != null ? GameNetworkManager.Instance.localPlayerController : null;
            if (hud == null || local == null)
                return;
            switch (SecurityDroneMath.BlastShake(Vector3.Distance(local.transform.position, pos)))
            {
                case DroneBlastShake.Big:
                    hud.ShakeCamera(ScreenShakeType.Big);
                    break;
                case DroneBlastShake.Small:
                    hud.ShakeCamera(ScreenShakeType.Small);
                    break;
            }
        }

        // Copies of the drone's own fan and lens meshes, thrown outward, each with a collider and rigidbody on layer 12; no gameplay script or tag, timed destroy.
        private int SpawnDebris(Vector3 pos)
        {
            for (int i = LiveDebris.Count - 1; i >= 0; i--)
            {
                if (LiveDebris[i] == null)
                    LiveDebris.RemoveAt(i);
            }

            RoundManager rounds = RoundManager.Instance;
            Transform parent = rounds != null && rounds.mapPropsContainer != null ? rounds.mapPropsContainer.transform : null;
            int spawned = 0;
            for (int i = 0; i < DebrisPartPaths.Length; i++)
            {
                if (spawned >= SecurityDroneMath.DebrisMaxPerDrone || LiveDebris.Count >= SecurityDroneMath.DebrisMaxLive)
                    break;
                Transform part = transform.Find(DebrisPartPaths[i]);
                MeshFilter filter = part != null ? part.GetComponent<MeshFilter>() : null;
                MeshRenderer source = part != null ? part.GetComponent<MeshRenderer>() : null;
                if (filter == null || filter.sharedMesh == null || source == null)
                    continue;
                GameObject piece = SpawnDebrisPiece(part, filter.sharedMesh, source, parent, pos);
                if (DebrisPartPaths[i] == SecurityDroneNodes.DroneLens)
                    TintDebrisLens(piece.GetComponent<MeshRenderer>());
                LiveDebris.Add(piece);
                spawned++;
            }
            return spawned;
        }

        private static GameObject SpawnDebrisPiece(Transform part, Mesh mesh, MeshRenderer source, Transform parent, Vector3 pos)
        {
            var piece = new GameObject(DebrisObjectName) { layer = DebrisLayer };
            Transform pieceTransform = piece.transform;
            if (parent != null)
                pieceTransform.SetParent(parent, false);
            pieceTransform.SetPositionAndRotation(part.position, part.rotation);
            Vector3 scale = part.lossyScale;
            if (parent != null)
            {
                Vector3 parentScale = parent.lossyScale;
                scale = new Vector3(SafeDivide(scale.x, parentScale.x), SafeDivide(scale.y, parentScale.y), SafeDivide(scale.z, parentScale.z));
            }
            pieceTransform.localScale = scale;

            piece.AddComponent<MeshFilter>().sharedMesh = mesh;
            MeshRenderer renderer = piece.AddComponent<MeshRenderer>();
            renderer.sharedMaterials = source.sharedMaterials;
            renderer.shadowCastingMode = source.shadowCastingMode;
            renderer.receiveShadows = source.receiveShadows;

            Bounds bounds = mesh.bounds;
            BoxCollider box = piece.AddComponent<BoxCollider>();
            box.isTrigger = false;
            box.center = bounds.center;
            box.size = Vector3.Max(bounds.size, Vector3.one * DebrisMinColliderMeters);
            box.includeLayers = DebrisIncludeLayers;
            box.excludeLayers = DebrisExcludeLayers;
            box.layerOverridePriority = DebrisLayerOverridePriority;

            Rigidbody body = piece.AddComponent<Rigidbody>();
            body.isKinematic = false;
            body.useGravity = true;
            body.maxDepenetrationVelocity = 1f;
            body.maxAngularVelocity = DebrisMaxAngularSpeed;
            Vector3 outward = part.position - pos;
            outward = outward.sqrMagnitude > 1e-4f ? outward.normalized : UnityEngine.Random.onUnitSphere;
            Vector3 direction = (outward + UnityEngine.Random.insideUnitSphere * DebrisDirectionJitter + Vector3.up * SecurityDroneMath.DebrisUpwardBias).normalized;
            body.velocity = direction * UnityEngine.Random.Range(SecurityDroneMath.DebrisSpeedMin, SecurityDroneMath.DebrisSpeedMax);
            body.angularVelocity = UnityEngine.Random.insideUnitSphere * DebrisSpinRadians;

            Destroy(piece, SecurityDroneMath.DebrisLifetimeSeconds);
            return piece;
        }

        // The shared lens material's emissive map is neutral grey, so a lens copy takes the chasing red tint once, as the live lens does.
        private static void TintDebrisLens(MeshRenderer renderer)
        {
            Material material = renderer.sharedMaterial;
            if (material == null || !material.HasProperty(EmissiveColorId))
                return;
            var block = new MaterialPropertyBlock();
            block.SetVector(EmissiveColorId, SecurityDroneMath.LensEmissive(material.GetVector(EmissiveColorId), false, true, 1f));
            renderer.SetPropertyBlock(block);
        }

        private static float SafeDivide(float value, float divisor) => Mathf.Abs(divisor) > 1e-6f ? value / divisor : value;

        // Every renderer the drone was built with, the lamp, the hitbox, the scan node and the charge and zap: nothing left to see or hit.
        private void HideRemains()
        {
            for (int i = 0; i < _renderers.Length; i++)
            {
                if (_renderers[i] != null)
                    _renderers[i].enabled = false;
            }
            SwitchLampsOff();
            if (_hitCollider != null)
                _hitCollider.enabled = false;
            if (_scanCollider != null)
                _scanCollider.enabled = false;
            ClearZapPresentation();
        }

        private void UpdateGimbal(float dt)
        {
            if (_lensGimbal == null)
                return;

            Quaternion wanted = _gimbalRest;
            bool alive = !IsDead;
            PlayerControllerB target = _chasing.Value && alive ? ResolveTarget(_target.Value) : null;
            if (target != null)
            {
                Vector3 direction = target.gameplayCamera.transform.position - _lensGimbal.position;
                Transform parent = _lensGimbal.parent;
                if (parent != null)
                    direction = parent.InverseTransformDirection(direction);
                direction = Quaternion.Inverse(_gimbalRest) * direction;
                if (direction.sqrMagnitude > 1e-4f)
                {
                    Vector3 euler = Quaternion.LookRotation(direction).eulerAngles;
                    float pitch = Mathf.Clamp(Mathf.DeltaAngle(0f, euler.x), -SecurityDroneMath.GimbalMaxPitchDegrees, SecurityDroneMath.GimbalMaxPitchDegrees);
                    float yaw = Mathf.Clamp(Mathf.DeltaAngle(0f, euler.y), -SecurityDroneMath.GimbalMaxYawDegrees, SecurityDroneMath.GimbalMaxYawDegrees);
                    wanted = _gimbalRest * Quaternion.Euler(pitch, yaw, 0f);
                }
            }
            else if (_lookingAround.Value && alive)
            {
                wanted = _gimbalRest * Quaternion.Euler(SecurityDroneMath.LookAroundPitchDegrees, SecurityDroneMath.LookAroundYawDegrees(_sweepElapsed), 0f);
                _sweepElapsed += dt;
            }

            _lensGimbal.localRotation = Quaternion.RotateTowards(_lensGimbal.localRotation, wanted, GimbalTurnDegreesPerSecond * dt);
        }

        private void EnsureFeedCamera()
        {
            if (_feedCamera != null)
                return;
            Transform parent = _cameraAnchor != null ? _cameraAnchor : transform;
            var holder = new GameObject(FeedCameraObjectName);
            holder.transform.SetParent(parent, false);
            holder.transform.localPosition = Vector3.zero;
            holder.transform.localRotation = Quaternion.identity;
            Camera cam = holder.AddComponent<Camera>();
            // The station enables and binds it while the feed is on screen, and re-applies the
            // facility cameras' far-clip clamp when it does.
            cam.enabled = false;
            cam.fieldOfView = FeedFieldOfView;
            cam.nearClipPlane = CameraPlacementSafety.FeedNearClipM;
            float farClip = SurveillanceBootstrap.Config != null && SurveillanceBootstrap.Config.FarClipPlane != null
                ? SurveillanceBootstrap.Config.FarClipPlane.Value
                : DefaultFeedFarClipMeters;
            cam.farClipPlane = Mathf.Max(cam.nearClipPlane + 1f, farClip);
            _feedCamera = cam;
        }

        private void RefreshFeed()
        {
            int slot = _feedSlot.Value;
            if (!_spawnedLocally || slot <= 0 || IsDead)
            {
                DisposeFeed();
                return;
            }
            if (_feedHandle != null && _feedHandleSlot == slot)
                return;

            DisposeFeed();
            EnsureFeedCamera();
            _feedHandle = QuadCameraAssignment.RegisterDynamicFeed(SecurityDroneMath.FeedLabel(slot), _feedCamera);
            _feedHandleSlot = slot;
        }

        private void DisposeFeed()
        {
            IDisposable handle = _feedHandle;
            _feedHandle = null;
            _feedHandleSlot = 0;
            if (handle == null)
                return;
            try
            {
                handle.Dispose();
            }
            catch (Exception e)
            {
                SurveillanceBootstrap.Log?.LogWarning($"[SecurityDrone] Drone feed disposal failed: {e.Message}");
            }
        }

        private void TearDownLocal()
        {
            if (_spawnedLocally)
            {
                _chasing.OnValueChanged -= OnChasingChanged;
                _dead.OnValueChanged -= OnDeadChanged;
                _feedSlot.OnValueChanged -= OnFeedSlotChanged;
                _lookingAround.OnValueChanged -= OnLookingAroundChanged;
                _flinching.OnValueChanged -= OnFlinchingChanged;
            }
            _spawnedLocally = false;
            _deathBeatRunning = false;
            EndHitReaction();
            ServerClearStagger();
            // Host: a despawn ends a running charge with no cue; the drone is gone on every peer.
            _zap.Cancel(DroneChargeCancel.Despawn, Time.time);
            ClearZapPresentation();
            _chirps.Clear();
            LiveDrones.Remove(this);
            DisposeFeed();
            if (_hoverSource != null)
                _hoverSource.Stop();
        }
    }
}
