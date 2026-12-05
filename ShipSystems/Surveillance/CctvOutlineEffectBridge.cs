using System.Collections.Generic;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.ShipSystems.Rendering.Outlines;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// A halo channel in Core's palette. <see cref="CctvOutlineEffectBridge.ChannelFor"/> picks a squad ping's and
    /// <see cref="CctvOutlineEffectBridge.ItemChannel"/> a feed item's (docs/CCTV_OPERATIONS.md "Outline effect").
    /// </summary>
    internal enum CctvOutlineChannel
    {
        /// <summary>Red: enemies and traps (turrets, live landmines, spike traps).</summary>
        Hostile = 0,

        /// <summary>Green: scrap.</summary>
        Item = 1,

        /// <summary>Blue: players, tools, entrances, doors, terminal objects and everything else.</summary>
        Player = 2
    }

    internal enum CctvOutlineSource
    {
        Cctv = 0,
        SquadPing = 1
    }

    /// <summary>
    /// LethalCCTV's adapter to Core's outline halo (docs/CCTV_OPERATIONS.md "Outline effect"): every CCTV, squad-ping,
    /// scrap-scan and entrance-beacon outline is the same halo in Core's palette. <see cref="ChannelFor"/> picks a squad
    /// ping's channel (enemies and traps red, scrap green, players, tools, entrances and everything else blue) and
    /// <see cref="ItemChannel"/> a feed item's; the scrap scan is always green and the beacon always blue. Each outlined
    /// root pops in and fades out like a vanilla scan node; the beacon's registry targets do not.
    /// </summary>
    internal static class CctvOutlineEffectBridge
    {
        /// <summary>The name every CCTV feed, squad-ping and entrance-beacon effect's leases carry; FeedGuard logs it.</summary>
        private const string CctvLeaseName = "cctv-outline";

        // The entrance beacon (#1741): its own registry-only effect, on the Player channel.
        private const string BeaconHostName = "Y4NGZ CCTV Beacon Outline";

        private static Camera _camera;
        private static OutlineEffect _effect;
        private static float _nextMissingShaderLogAt;
        private static readonly HashSet<OutlineEffect> SquadEffects = new HashSet<OutlineEffect>();

        // Targets on screen, held or fading, by the request that showed them. An effect released while one of
        // its targets still fades stays on until that fade ends; a reset ends them all now.
        private static readonly HashSet<CctvOutlineTarget> ShownSquadTargets = new HashSet<CctvOutlineTarget>();
        private static readonly HashSet<CctvOutlineTarget> ShownCctvTargets = new HashSet<CctvOutlineTarget>();
        private static readonly List<CctvOutlineTarget> ShownTargetScratch = new List<CctvOutlineTarget>();
        private static bool _squadReleasePending;
        private static bool _cctvReleasePending;
        // True from EnsureEffect until DisableCctvEffect: the CCTV outlines hold _effect, so a squad release leaves it on.
        private static bool _cctvHoldsEffect;

        private static Camera _beaconCamera;
        private static OutlineEffect _beaconEffect;
        private static BeaconLapse _beaconLapse;
        private static readonly OutlineRendererSelector BeaconSelector = new OutlineRendererSelector();
        private static readonly List<Renderer> BeaconRenderers = new List<Renderer>();

        /// <summary>
        /// The halo channel of <paramref name="root"/>, read from the object itself on the peer that draws it: an enemy
        /// or a trap is <see cref="CctvOutlineChannel.Hostile"/>, scrap is <see cref="CctvOutlineChannel.Item"/>, and a
        /// player, a tool, an entrance, a door, a terminal object and everything else is
        /// <see cref="CctvOutlineChannel.Player"/>. Enemy, player and item come first, in the squad ping's root order.
        /// </summary>
        internal static CctvOutlineChannel ChannelFor(GameObject root)
        {
            if (root == null)
                return CctvOutlineChannel.Player;
            if (root.GetComponentInParent<EnemyAI>() != null)
                return CctvOutlineChannel.Hostile;
            if (root.GetComponentInParent<PlayerControllerB>() != null)
                return CctvOutlineChannel.Player;

            GrabbableObject item = root.GetComponentInParent<GrabbableObject>();
            if (item != null)
                return ItemChannel(item);

            return IsTrap(root) ? CctvOutlineChannel.Hostile : CctvOutlineChannel.Player;
        }

        /// <summary>
        /// Scrap (<c>itemProperties.isScrap</c>) is <see cref="CctvOutlineChannel.Item"/>; any other item is a tool,
        /// <see cref="CctvOutlineChannel.Player"/>.
        /// </summary>
        internal static CctvOutlineChannel ItemChannel(GrabbableObject item)
        {
            return item != null && item.itemProperties != null && item.itemProperties.isScrap
                ? CctvOutlineChannel.Item
                : CctvOutlineChannel.Player;
        }

        /// <summary>
        /// Whether <paramref name="root"/> is part of a turret, a live landmine or a spike trap. A trap's script sits on
        /// one branch of its spawned object and its meshes, collider cubes and scan node on others (the turret's script
        /// on <c>TurretScript</c> beside <c>MeshContainer</c>, the spike trap's on its kill trigger beside its collider
        /// cubes). The search therefore covers the root, its parents and its children, then the rest of the spawned
        /// object: the root's nearest <see cref="NetworkObject"/>, for a trap that object owns and no nested one does.
        /// </summary>
        private static bool IsTrap(GameObject root)
        {
            if (root.GetComponentInParent<Turret>() != null || root.GetComponentInChildren<Turret>() != null ||
                root.GetComponentInParent<SpikeRoofTrap>() != null || root.GetComponentInChildren<SpikeRoofTrap>() != null ||
                IsLive(root.GetComponentInParent<Landmine>()) || IsLive(root.GetComponentInChildren<Landmine>()))
                return true;

            NetworkObject owner = root.GetComponentInParent<NetworkObject>();
            if (owner == null || owner.gameObject == root)
                return false;

            Landmine mine = owner.GetComponentInChildren<Landmine>();
            return OwnedBy(owner.GetComponentInChildren<Turret>(), owner) ||
                   OwnedBy(owner.GetComponentInChildren<SpikeRoofTrap>(), owner) ||
                   (OwnedBy(mine, owner) && IsLive(mine));
        }

        // An exploded mine is spent and is no trap.
        private static bool IsLive(Landmine mine) => mine != null && !mine.hasExploded;

        private static bool OwnedBy(Component trap, NetworkObject owner) =>
            trap != null && trap.GetComponentInParent<NetworkObject>() == owner;

        /// <summary>
        /// Puts the squad-ping halo on <paramref name="camera"/>. Writes no frame settings: the
        /// effect takes its hold through Core's CameraRenderProfile, as a CustomPass lease on the
        /// gameplay camera and as an overlay composited after the bake on a CCTV feed, whose strip
        /// set stays untouched (#1219 G1/G2). While a squad ping holds the effect it draws highlighted
        /// (squad-ping) markers only, so the gameplay camera never shows the CCTV feed markers; on the
        /// feed whose effect the CCTV outlines share, those wait until the squad lets the effect go
        /// (<see cref="DisableSquadEffects"/>). Called every squad tick; allocation-free once set up.
        /// </summary>
        internal static void PrepareSquadCamera(Camera camera)
        {
            if (camera == null) return;
            _squadReleasePending = false;
            OutlineEffect effect = OutlineEffect.Attach(camera, CctvLeaseName);
            if (!SquadEffects.Contains(effect) || !effect.enabled)
                ConfigureEffect(effect, camera);
            effect.HighlightedOnly = true;
            SquadEffects.Add(effect);
            effect.RefreshRenderOwnership();
        }

        internal static bool ShowSquadPing(Camera camera, GameObject root, CctvOutlineChannel channel, float duration)
        {
            // An inactive root's driver never ticks, so its halo could never fade or let the squad effects go.
            if (root == null || camera == null || duration <= 0f || !root.activeInHierarchy) return false;
            PrepareSquadCamera(camera);
            CctvOutlineTarget driver = root.GetComponent<CctvOutlineTarget>();
            if (driver == null)
                driver = root.AddComponent<CctvOutlineTarget>();
            return driver.Show(camera, CctvOutlineSource.SquadPing, (int)channel, duration);
        }

        /// <summary>Ends <paramref name="root"/>'s squad-ping request. Its halo fades unless another request holds it.</summary>
        internal static void ClearSquadPing(GameObject root)
        {
            if (root == null)
                return;

            CctvOutlineTarget driver = root.GetComponent<CctvOutlineTarget>();
            if (driver != null)
                driver.Clear(CctvOutlineSource.SquadPing, false);
        }

        /// <summary>
        /// No squad ping is requested any more. Disabling the effects ends their leases; Core restores the
        /// camera's settings once the last holder of the bit lets go. That waits for the last squad halo's
        /// fade.
        /// </summary>
        internal static void ClearSquadCameras()
        {
            if (ShownSquadTargets.Count == 0)
                DisableSquadEffects();
            else
                _squadReleasePending = true;
        }

        /// <summary>A reset: every squad-ping halo, held or fading, goes now without its fade, and the squad effects go off.</summary>
        internal static void ClearSquadCamerasNow()
        {
            EndShownNow(ShownSquadTargets, CctvOutlineSource.SquadPing);
            DisableSquadEffects();
        }

        /// <summary>
        /// The squad lets every effect go, after its last halo's fade or at a reset: each effect leaves highlighted-only
        /// drawing and goes off, except the CCTV feed effect while the CCTV outlines hold it, which stays on and draws
        /// every marker again.
        /// </summary>
        private static void DisableSquadEffects()
        {
            _squadReleasePending = false;
            foreach (OutlineEffect effect in SquadEffects)
            {
                if (effect == null)
                    continue;

                effect.HighlightedOnly = false;
                if (effect != _effect || !_cctvHoldsEffect)
                    effect.enabled = false;
            }

            SquadEffects.Clear();
        }

        /// <summary>
        /// A target's halo is on screen, held or fading, for a squad-ping and/or a CCTV request, or neither once it
        /// went. The last target going releases an effect whose release waits for it.
        /// </summary>
        private static void NoteShown(CctvOutlineTarget target, bool squad, bool cctv)
        {
            if (squad)
                ShownSquadTargets.Add(target);
            else if (ShownSquadTargets.Remove(target) && _squadReleasePending && ShownSquadTargets.Count == 0)
                DisableSquadEffects();

            if (cctv)
                ShownCctvTargets.Add(target);
            else if (ShownCctvTargets.Remove(target) && _cctvReleasePending && ShownCctvTargets.Count == 0)
                DisableCctvEffect();
        }

        /// <summary>Ends <paramref name="source"/>'s request on every target in <paramref name="shown"/> now, without a fade.</summary>
        private static void EndShownNow(HashSet<CctvOutlineTarget> shown, CctvOutlineSource source)
        {
            ShownTargetScratch.Clear();
            ShownTargetScratch.AddRange(shown);
            for (int i = 0; i < ShownTargetScratch.Count; i++)
            {
                if (ShownTargetScratch[i] != null)
                    ShownTargetScratch[i].Clear(source, true);
            }

            ShownTargetScratch.Clear();
            shown.Clear();
        }

        /// <summary>
        /// Outlines every renderer under <paramref name="roots"/> on <paramref name="camera"/> for
        /// <paramref name="duration"/> seconds with the same halo as a squad ping, on the Player channel (#1741).
        /// Draws on its own registry-only effect, hosted by a never-rendering child of the camera, so entrance
        /// renderers never become squad-ping markers; disabled renderers draw too, as squad pings draw them.
        /// Registry targets have no pop-in or fade. Replaces the previous call's targets and lapses by itself at
        /// expiry. Returns how many roots got at least one outlined renderer. Allocation-free once the host exists.
        /// </summary>
        internal static int ShowBeacon(Camera camera, List<GameObject> roots, float duration)
        {
            if (camera == null || roots == null || duration <= 0f)
                return 0;

            OutlineEffect effect = EnsureBeaconEffect(camera);
            effect.ClearTargets();
            int outlined = 0;
            for (int i = 0; i < roots.Count; i++)
            {
                GameObject root = roots[i];
                if (root == null)
                    continue;

                BeaconSelector.Bind(root);
                BeaconSelector.Collect(camera, true, BeaconRenderers);
                for (int r = 0; r < BeaconRenderers.Count; r++)
                    effect.SetTarget(BeaconRenderers[r], (int)CctvOutlineChannel.Player);
                if (BeaconRenderers.Count > 0)
                    outlined++;
                BeaconRenderers.Clear();
            }

            bool shown = effect.TargetCount > 0;
            _beaconLapse.ExpiresAt = Time.unscaledTime + duration;
            _beaconLapse.enabled = shown;
            effect.enabled = shown;
            if (shown)
                effect.RefreshRenderOwnership();
            return outlined;
        }

        /// <summary>Ends the entrance beacon now: no targets, and its effect off, which ends its lease.</summary>
        internal static void ClearBeacon()
        {
            if (_beaconEffect != null)
            {
                _beaconEffect.ClearTargets();
                _beaconEffect.enabled = false;
            }

            if (_beaconLapse != null)
                _beaconLapse.enabled = false;
        }

        internal static Camera ActiveCamera => _camera;

        internal static bool Show(Camera camera, GameObject targetRoot, CctvOutlineChannel channel, float duration)
        {
            // An inactive root's driver never ticks, so its halo could never fade or let the CCTV effect go.
            if (camera == null || targetRoot == null || duration <= 0f || !targetRoot.activeInHierarchy)
                return false;

            if (!EnsureEffect(camera))
                return false;

            CctvOutlineTarget driver = targetRoot.GetComponent<CctvOutlineTarget>();
            if (driver == null)
                driver = targetRoot.AddComponent<CctvOutlineTarget>();

            return driver.Show(camera, CctvOutlineSource.Cctv, (int)channel, duration);
        }

        /// <summary>Ends <paramref name="targetRoot"/>'s CCTV request. Its halo fades unless another request holds it.</summary>
        internal static void Clear(GameObject targetRoot)
        {
            if (targetRoot == null)
                return;

            CctvOutlineTarget driver = targetRoot.GetComponent<CctvOutlineTarget>();
            if (driver != null)
                driver.Clear(CctvOutlineSource.Cctv, false);
        }

        /// <summary>No CCTV target is requested any more: the CCTV effect goes off once the last CCTV halo's fade ends.</summary>
        internal static void DisableActiveEffect()
        {
            if (ShownCctvTargets.Count == 0)
                DisableCctvEffect();
            else
                _cctvReleasePending = true;
        }

        /// <summary>
        /// A reset, or the feed going off: every CCTV halo, held or fading, goes now without its fade, and the CCTV effect
        /// goes off. A fade a squad ping shares goes on, on the squad cameras.
        /// </summary>
        internal static void DisableActiveEffectNow()
        {
            EndShownNow(ShownCctvTargets, CctvOutlineSource.Cctv);
            DisableCctvEffect();
        }

        private static void DisableCctvEffect()
        {
            _cctvReleasePending = false;
            _cctvHoldsEffect = false;
            if (_effect != null && _effect.enabled && !SquadEffects.Contains(_effect))
                _effect.enabled = false;
        }

        private static bool EnsureEffect(Camera camera)
        {
            if (!OutlineRuntimeAssets.HasShaders())
            {
                if (Time.unscaledTime >= _nextMissingShaderLogAt)
                {
                    _nextMissingShaderLogAt = Time.unscaledTime + 10f;
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] CCTV OutlineEffect shaders are unavailable; real CCTV outlines will not render.");
                }
                return false;
            }

            _cctvReleasePending = false;
            _cctvHoldsEffect = true;
            if (_effect != null && _camera == camera)
            {
                ConfigureEffect(_effect, camera);
                return true;
            }

            _camera = camera;
            _effect = OutlineEffect.Attach(camera, CctvLeaseName);

            ConfigureEffect(_effect, camera);
            return true;
        }

        private static void ConfigureEffect(OutlineEffect effect, Camera camera)
        {
            if (effect == null)
                return;

            effect.enabled = true;
            effect.sourceCamera = camera;
            effect.ApplyFeedStyle();
        }

        /// <summary>
        /// The beacon effect for <paramref name="camera"/>, reusing its host child when it has one. A
        /// beacon on another camera goes dark first.
        /// </summary>
        private static OutlineEffect EnsureBeaconEffect(Camera camera)
        {
            if (_beaconEffect != null && _beaconLapse != null && _beaconCamera == camera)
                return _beaconEffect;

            ClearBeacon();
            Transform host = camera.transform.Find(BeaconHostName);
            OutlineEffect effect = host != null ? host.GetComponent<OutlineEffect>() : null;
            BeaconLapse lapse = host != null ? host.GetComponent<BeaconLapse>() : null;
            if (effect == null || lapse == null)
                CreateBeaconHost(camera, out effect, out lapse);

            _beaconCamera = camera;
            _beaconEffect = effect;
            _beaconLapse = lapse;
            return effect;
        }

        /// <summary>
        /// Builds the beacon host inactive, so the effect's Awake and first OnEnable already see its
        /// source camera, registry-only drawing and lease name, and never lease the host itself. The
        /// host's own camera stays off with an empty culling mask: the effect draws on
        /// <paramref name="camera"/>'s render.
        /// </summary>
        private static void CreateBeaconHost(Camera camera, out OutlineEffect effect, out BeaconLapse lapse)
        {
            GameObject host = new GameObject(BeaconHostName);
            host.SetActive(false);
            host.transform.SetParent(camera.transform, false);
            Camera hostCamera = host.AddComponent<Camera>();
            hostCamera.enabled = false;
            hostCamera.cullingMask = 0;

            effect = host.AddComponent<OutlineEffect>();
            effect.LeaseName = CctvLeaseName;
            effect.sourceCamera = camera;
            effect.DrawsSharedOutlines = false;
            effect.DrawsDisabledTargets = true;
            effect.ApplyFeedStyle();
            effect.enabled = false;

            lapse = host.AddComponent<BeaconLapse>();
            lapse.Effect = effect;
            lapse.enabled = false;
            host.SetActive(true);
        }

        /// <summary>Ends the beacon at its expiry when nobody renews or clears it in time.</summary>
        private sealed class BeaconLapse : MonoBehaviour
        {
            /// <summary>The beacon effect this component switches off at expiry; set by <see cref="CreateBeaconHost"/>.</summary>
            internal OutlineEffect Effect;

            /// <summary>Unscaled time at which the beacon ends; renewed by <see cref="ShowBeacon"/>.</summary>
            internal float ExpiresAt;

            private void Update()
            {
                if (Time.unscaledTime < ExpiresAt)
                    return;

                if (Effect != null)
                {
                    Effect.ClearTargets();
                    Effect.enabled = false;
                }

                enabled = false;
            }
        }

        /// <summary>
        /// One outlined root's requests (CCTV and squad ping) and its halo envelope (<see cref="OutlineHaloStyle"/>,
        /// on <see cref="Time.unscaledTime"/>): the halo pops in when the root appears from nothing, holds while any
        /// request lasts, then fades and only then lets its markers go. A refresh moves the hold only; any request during
        /// the fade resumes from the opacity on screen. A reset, a source's request moving to another camera, disabling and
        /// destroying remove it now.
        /// </summary>
        private sealed class CctvOutlineTarget : MonoBehaviour
        {
            private readonly List<OutlineRecord> _records = new List<OutlineRecord>();
            private readonly Dictionary<CctvOutlineSource, OutlineRequest> _requests =
                new Dictionary<CctvOutlineSource, OutlineRequest>();
            private readonly List<CctvOutlineSource> _expired = new List<CctvOutlineSource>();
            private readonly OutlineRendererSelector _selector = new OutlineRendererSelector();
            private readonly List<Renderer> _candidates = new List<Renderer>();
            // The camera each source's last request used while the halo is on screen, its fade included.
            private readonly Dictionary<CctvOutlineSource, Camera> _sourceCameras =
                new Dictionary<CctvOutlineSource, Camera>();
            private int _channel;
            private bool _highlighted;
            private bool _cctv;
            private Camera _camera;
            // True from the pop-in's start until the fade ends or the halo is removed.
            private bool _visible;
            private float _shownAt;
            private float _holdUntil;
            private float _nextRendererRefreshAt;
            private Camera _lastRendererRefreshCamera;
            private const float RendererRefreshIntervalSeconds = 0.2f;

            private void Awake() => _selector.Bind(gameObject);

            internal bool Show(Camera camera, CctvOutlineSource source, int channel, float duration)
            {
                // A source moving its request to another camera removes the halo now, unless another source's request
                // holds it; the new camera's halo pops in from nothing. Another source's request, or one on the same
                // camera, is no camera change, even while the halo fades: it resumes below without a jump.
                bool otherHolds = _requests.Count > (_requests.ContainsKey(source) ? 1 : 0);
                if (_visible && !otherHolds && _sourceCameras.TryGetValue(source, out Camera previousCamera)
                    && previousCamera != camera)
                    RemoveNow();

                float now = Time.unscaledTime;
                enabled = true;
                _camera = camera;
                _sourceCameras[source] = camera;
                _requests[source] = new OutlineRequest
                {
                    Channel = channel,
                    ExpiresAt = now + duration
                };

                if (!_visible)
                {
                    _visible = true;
                    _shownAt = now;
                    _holdUntil = LatestRequestEnd();
                }
                else if (now > _holdUntil)
                {
                    // Fading: resume the pop-in from the opacity on screen, without a jump.
                    float opacity = OutlineHaloStyle.Opacity(now, _shownAt, _holdUntil);
                    _shownAt = now - OutlineHaloStyle.InversePopIn(opacity);
                    _holdUntil = LatestRequestEnd();
                }
                else
                {
                    // A refresh of a live halo moves the hold only; the pop-in never restarts.
                    _holdUntil = LatestRequestEnd();
                }

                EnsureRenderers(camera, now);
                ResolveActiveChannel();
                return ApplyChannel(now) > 0;
            }

            internal void Clear(CctvOutlineSource source, bool immediate)
            {
                bool hadRequest = _requests.Remove(source);
                if (_requests.Count <= 0)
                {
                    if (!_visible)
                    {
                        Suspend();
                        return;
                    }

                    if (immediate)
                    {
                        // The feed going off ends only the CCTV share of a fade a squad ping shares: the squad fade
                        // goes on, and the halo goes when it ends (Update).
                        if (!hadRequest && source == CctvOutlineSource.Cctv && _highlighted)
                        {
                            _cctv = false;
                            NoteShown(this, true, false);
                            return;
                        }

                        Suspend();
                        return;
                    }

                    // The last request is gone: the hold ends now and the halo fades (Update).
                    _holdUntil = Mathf.Min(_holdUntil, Time.unscaledTime);
                    return;
                }

                _holdUntil = LatestRequestEnd();
                ResolveActiveChannel();
                ApplyChannel(Time.unscaledTime);
            }

            private void Update()
            {
                float now = Time.unscaledTime;
                _expired.Clear();
                foreach (KeyValuePair<CctvOutlineSource, OutlineRequest> pair in _requests)
                {
                    if (now >= pair.Value.ExpiresAt)
                        _expired.Add(pair.Key);
                }

                for (int i = 0; i < _expired.Count; i++)
                    _requests.Remove(_expired[i]);

                if (_requests.Count <= 0)
                {
                    // Fading after the hold: channel, squad flag and markers stay as the last request left them.
                    if (!_visible || OutlineHaloStyle.FadeFinished(now, _holdUntil))
                    {
                        Suspend();
                        return;
                    }

                    ApplyChannel(now);
                    return;
                }

                Camera activeCamera = _requests.ContainsKey(CctvOutlineSource.SquadPing) ? _camera : ActiveCamera != null ? ActiveCamera : _camera;
                if (now >= _nextRendererRefreshAt || activeCamera != _lastRendererRefreshCamera)
                    EnsureRenderers(activeCamera, now);
                if (_expired.Count > 0)
                    ResolveActiveChannel();
                ApplyChannel(now);
            }

            /// <summary>The latest end of the live requests: the hold lasts while any request does.</summary>
            private float LatestRequestEnd()
            {
                float latest = float.NegativeInfinity;
                foreach (KeyValuePair<CctvOutlineSource, OutlineRequest> pair in _requests)
                {
                    if (pair.Value.ExpiresAt > latest)
                        latest = pair.Value.ExpiresAt;
                }

                return latest;
            }

            /// <summary>
            /// Tracks every renderer the shared selector admits under this root. A squad-ping request
            /// also admits disabled renderers. Throttled to 5 Hz on steady-state frames so LOD/renderer
            /// scans and BelongsToTarget checks do not run every frame on every outlined target.
            /// </summary>
            private void EnsureRenderers(Camera camera, float now)
            {
                _nextRendererRefreshAt = now + RendererRefreshIntervalSeconds;
                _lastRendererRefreshCamera = camera;
                _selector.Collect(camera, _requests.ContainsKey(CctvOutlineSource.SquadPing), _candidates);
                for (int i = 0; i < _candidates.Count; i++)
                    TrackRenderer(_candidates[i]);
                _candidates.Clear();
                for (int i = 0; i < _records.Count; i++)
                {
                    OutlineRecord rec = _records[i];
                    rec.Admissible = rec.Renderer != null && _selector.BelongsToTarget(rec.Renderer);
                    _records[i] = rec;
                }
            }

            private void TrackRenderer(Renderer renderer)
            {
                for (int i = 0; i < _records.Count; i++)
                {
                    if (_records[i].Renderer == renderer)
                        return;
                }

                Outline outline = renderer.GetComponent<Outline>();
                bool created = outline == null;
                bool previousEnabled = false;
                int previousColor = 0;
                float previousOpacity = 1f;
                bool previousSquad = false;

                if (outline == null)
                {
                    outline = renderer.gameObject.AddComponent<Outline>();
                }
                else
                {
                    previousEnabled = outline.enabled;
                    previousColor = outline.color;
                    previousOpacity = outline.opacity;
                    previousSquad = outline.Highlighted;
                }

                _records.Add(new OutlineRecord
                {
                    Renderer = renderer,
                    Outline = outline,
                    Created = created,
                    Admissible = true,
                    PreviousEnabled = previousEnabled,
                    PreviousColor = previousColor,
                    PreviousOpacity = previousOpacity,
                    PreviousSquadHighlighted = previousSquad
                });
            }

            /// <summary>The live requests' channel (Hostile over Player over Item) and squad flag.</summary>
            private void ResolveActiveChannel()
            {
                int bestChannel = (int)CctvOutlineChannel.Item;
                float bestPriority = -1f;
                foreach (KeyValuePair<CctvOutlineSource, OutlineRequest> pair in _requests)
                {
                    float priority = ChannelPriority(pair.Value.Channel);
                    if (priority < bestPriority)
                        continue;

                    bestPriority = priority;
                    bestChannel = pair.Value.Channel;
                }

                _channel = bestChannel;
                _highlighted = _requests.ContainsKey(CctvOutlineSource.SquadPing);
                _cctv = _requests.ContainsKey(CctvOutlineSource.Cctv);
                NoteShown(this, _visible && _highlighted, _visible && _cctv);
            }

            private static float ChannelPriority(int channel)
            {
                if (channel == (int)CctvOutlineChannel.Hostile)
                    return 3f;
                if (channel == (int)CctvOutlineChannel.Player)
                    return 2f;
                return 1f;
            }

            /// <summary>Writes channel, squad flag and this frame's envelope opacity to every tracked marker.</summary>
            private int ApplyChannel(float now)
            {
                float opacity = OutlineHaloStyle.Opacity(now, _shownAt, _holdUntil);
                int activeCount = 0;
                for (int i = 0; i < _records.Count; i++)
                {
                    Outline outline = _records[i].Outline;
                    if (outline == null)
                        continue;

                    bool active = _records[i].Admissible && _records[i].Renderer != null;
                    outline.color = _channel;
                    outline.Highlighted = _highlighted;
                    outline.opacity = opacity;
                    if (outline.enabled != active)
                        outline.enabled = active;
                    if (active)
                        activeCount++;
                }

                return activeCount;
            }

            private void RemoveNow()
            {
                _requests.Clear();
                Suspend();
            }

            private void Suspend()
            {
                // Reuse dormant components on the next ping. Destroy is deferred
                // until end of frame and could otherwise erase a same-frame refresh.
                _visible = false;
                _sourceCameras.Clear();
                NoteShown(this, false, false);
                enabled = false;
                RestoreOutlines(destroyCreated: false);
            }

            // Disabled, or deactivated with its root: the halo goes now, without a fade.
            private void OnDisable()
            {
                if (!_visible)
                    return;

                _requests.Clear();
                _visible = false;
                _sourceCameras.Clear();
                NoteShown(this, false, false);
                RestoreOutlines(destroyCreated: false);
            }

            private void OnDestroy()
            {
                _visible = false;
                NoteShown(this, false, false);
                RestoreOutlines(destroyCreated: true);
            }

            private void RestoreOutlines(bool destroyCreated)
            {
                for (int i = 0; i < _records.Count; i++)
                {
                    OutlineRecord record = _records[i];
                    if (record.Outline == null)
                        continue;

                    if (record.Created)
                    {
                        record.Outline.enabled = false;
                        record.Outline.Highlighted = false;
                        if (destroyCreated) Destroy(record.Outline);
                    }
                    else
                    {
                        record.Outline.color = record.PreviousColor;
                        record.Outline.opacity = record.PreviousOpacity;
                        record.Outline.Highlighted = record.PreviousSquadHighlighted;
                        record.Outline.enabled = record.PreviousEnabled;
                    }
                }

                if (destroyCreated) _records.Clear();
            }
        }

        private struct OutlineRequest
        {
            internal int Channel;
            internal float ExpiresAt;
        }

        private struct OutlineRecord
        {
            internal Renderer Renderer;
            internal Outline Outline;
            internal bool Created;
            internal bool Admissible;
            internal bool PreviousEnabled;
            internal int PreviousColor;
            internal float PreviousOpacity;
            internal bool PreviousSquadHighlighted;
        }
    }
}
