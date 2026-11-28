using System;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.Events;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Experience.Scan;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Physical CCTV access button: a runtime clone of the vanilla ship
    /// teleporter's ButtonContainer (red cap + flip glass + pedestal + cord),
    /// spawned as a child of the operator station root once the CCTV upgrade is
    /// purchased. It replaces the red monitor-bezel button as the CCTV entry
    /// interaction; the bezel button goes inert while this button is alive and
    /// remains the fallback entry if the template clone ever fails.
    ///
    /// The clone's vanilla animator is removed: the glass is posed open in
    /// code once and the cap dip is driven in code (Tick) when
    /// PlayPressAnimation fires at the enter animation's press contact, so the
    /// physical cap moves in sync with the authored hand press.
    ///
    /// Placement is the default placement record.
    /// </summary>
    internal static class CCTVAccessButton
    {
        private const string RootName = "LethalCCTV_AccessButton";
        // ButtonAnimContainer only: cap + glass + base box. Its parent
        // ButtonContainer also carries the multi-meter LongCord and children with
        // large authored offsets that would land the button outside the ship.
        private const string TemplateChildName = "ButtonContainer/ButtonAnimContainer";
        private const string RedButtonChildName = "RedButton";
        // "[LMB]" is the vanilla interact placeholder the game rewrites to the
        // player's bound interact key when it renders a hover tip.
        private const string HoverTip = "View cameras : [LMB]";
        private const string GlassChildName = "ButtonGlass";
        // Vanilla ButtonGlassOpen end pose of the glass' local euler angles.
        private static readonly Vector3 GlassOpenEuler = new Vector3(-180f, 291.843f, -180f);
        // Vanilla ButtonPress1 cap curve: scale.z rests, dips to CapPressedDepthZ
        // at CapPressDownSeconds, and is back at rest by CapPressTotalSeconds.
        private const float CapPressedDepthZ = 0.0106743f;
        private const float CapPressDownSeconds = 0.05f;
        private const float CapPressTotalSeconds = 0.4f;
        private const float StateRefreshIntervalSeconds = 0.2f;
        private const float PressSfxVolume = 0.9f;
        private const string ScanNodeName = "LethalCCTV_AccessButtonScanNode";
        private const string ScanNodeHeader = "CCTV Station";
        private const string ScanNodeSubText = "View cameras";

        private static GameObject _root;
        private static Transform _glass;
        private static Transform _cap;
        private static Vector3 _capRestScale;
        private static float _pressStartedAt = -1f;
        private static InteractTrigger _trigger;
        private static AudioSource _audio;
        private static AudioClip _pressSfx;
        private static UnityAction<PlayerControllerB> _listener;
        private static float _nextStateRefreshAt;
        private static bool _templateMissingLogged;
        private static bool _spawnLogged;

        internal static bool IsAvailable => _root != null && _trigger != null;
        internal static Transform Root => _root != null ? _root.transform : null;

        /// <summary>The red cap transform used by the entry interaction.</summary>
        internal static Transform PressContactTransform => _trigger != null ? _trigger.transform : null;

        /// <summary>
        /// Resolve the live top surface of the red cap. The access button is
        /// authored lying flat, so entry presses must approach along the cap's
        /// most-upward local axis and meet the renderer surface, not the
        /// InteractTrigger origin or renderer center.
        /// </summary>
        internal static bool TryGetPressSurface(out Vector3 point, out Vector3 normal)
        {
            point = Vector3.zero;
            normal = Vector3.up;

            Transform press = PressContactTransform;
            if (press == null)
                return false;

            Vector3 bestAxis = press.up;
            float bestScore = Mathf.Abs(Vector3.Dot(bestAxis, Vector3.up));
            ConsiderAxis(press.right);
            ConsiderAxis(press.forward);
            if (Vector3.Dot(bestAxis, Vector3.up) < 0f)
                bestAxis = -bestAxis;
            normal = bestAxis.sqrMagnitude > 0.0001f ? bestAxis.normalized : Vector3.up;

            Renderer renderer = press.GetComponent<Renderer>();
            if (renderer == null)
                renderer = press.GetComponentInChildren<Renderer>(includeInactive: true);
            if (renderer == null)
            {
                point = press.position + normal * 0.015f;
                return true;
            }

            Bounds bounds = renderer.bounds;
            Vector3 extents = bounds.extents;
            float projectedExtent =
                Mathf.Abs(normal.x) * extents.x +
                Mathf.Abs(normal.y) * extents.y +
                Mathf.Abs(normal.z) * extents.z;
            point = bounds.center + normal * projectedExtent;
            return true;

            void ConsiderAxis(Vector3 candidate)
            {
                float score = Mathf.Abs(Vector3.Dot(candidate, Vector3.up));
                if (score <= bestScore)
                    return;
                bestAxis = candidate;
                bestScore = score;
            }
        }

        /// <summary>
        /// Idempotent spawn under the station root. Called from
        /// CCTVOperatorStation.Ensure every frame the station is alive, so a
        /// mid-day purchase (or a destroyed clone) self-heals within a frame.
        /// </summary>
        internal static void Ensure(Transform stationRoot)
        {
            if (stationRoot == null)
                return;
            if (_root != null)
                return;

            long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            Transform template = ResolveTemplateButtonContainer(out AudioClip pressSfx);
            RecordSetupStep("CCTVAccessButton.Ensure.TemplateLookup", startedAt);
            if (template == null)
            {
                if (!_templateMissingLogged)
                {
                    _templateMissingLogged = true;
                    SurveillanceBootstrap.Log?.LogWarning(
                        "[LethalCCTV] Access button template unavailable (teleporter unlockable prefab or ButtonContainer not found); " +
                        "red bezel button remains the CCTV entry.");
                }
                return;
            }

            GameObject clone;
            startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                clone = UnityEngine.Object.Instantiate(template.gameObject, stationRoot, false);
            }
            catch (Exception ex)
            {
                if (!_templateMissingLogged)
                {
                    _templateMissingLogged = true;
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Access button clone failed: {ex.Message}");
                }
                return;
            }
            finally
            {
                RecordSetupStep("CCTVAccessButton.Ensure.Instantiate", startedAt);
            }

            startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            clone.name = RootName;
            _root = clone;
            _pressSfx = pressSfx;
            _glass = FindChildRecursive(clone.transform, GlassChildName);
            StripClonedBehaviours(clone);

            // The teleporter's ButtonAudio child lives outside the cloned
            // subtree; give the button its own local press-audio source.
            _audio = clone.AddComponent<AudioSource>();
            _audio.playOnAwake = false;
            _audio.spatialBlend = 1f;
            _audio.minDistance = 0.8f;
            _audio.maxDistance = 12f;

            WireInteractTrigger(clone);
            CCTVOperatorStation.ApplyAccessButtonPlacement(clone.transform);
            BuildScanNode(clone);

            // The vanilla button hides its cap behind a flip-up safety glass; the
            // CCTV entry is a single press, so the glass is posed at the vanilla
            // open end pose once and nothing animates it afterwards.
            if (_glass != null)
                _glass.localEulerAngles = GlassOpenEuler;
            _cap = _trigger != null ? _trigger.transform : null;
            if (_cap != null)
                _capRestScale = _cap.localScale;
            _pressStartedAt = -1f;
            RecordSetupStep("CCTVAccessButton.Ensure.Configure", startedAt);

            if (!_spawnLogged)
            {
                _spawnLogged = true;
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] Access button spawned from teleporter template: local={clone.transform.localPosition} " +
                    $"trigger={(_trigger != null ? "wired" : "MISSING")} cap={(_cap != null ? "found" : "MISSING")} " +
                    $"glass={(_glass != null ? "found" : "MISSING")} " +
                    $"pressSfx={(_pressSfx != null ? _pressSfx.name : "<none>")}.");
            }
        }

        private static void RecordSetupStep(string name, long startedAt)
        {
            SurveillanceBootstrap.RecordLateUpdateNestedStep(
                name, System.Diagnostics.Stopwatch.GetTimestamp() - startedAt);
        }

        internal static void Shutdown()
        {
            if (_trigger != null && _listener != null && _trigger.onInteract != null)
                _trigger.onInteract.RemoveListener(_listener);
            if (_root != null)
                UnityEngine.Object.Destroy(_root);
            _root = null;
            _glass = null;
            _cap = null;
            _pressStartedAt = -1f;
            _trigger = null;
            _audio = null;
            _pressSfx = null;
            _listener = null;
            _nextStateRefreshAt = 0f;
            _spawnLogged = false;
        }

        /// <summary>Dips the red cap along the vanilla press curve; restores the authored scale when done.</summary>
        private static void AdvanceCapPress()
        {
            if (_pressStartedAt < 0f || _cap == null)
                return;

            float elapsed = Time.time - _pressStartedAt;
            Vector3 scale = _capRestScale;
            if (elapsed >= CapPressTotalSeconds)
            {
                _pressStartedAt = -1f;
            }
            else if (elapsed < CapPressDownSeconds)
            {
                scale.z = Mathf.SmoothStep(_capRestScale.z, CapPressedDepthZ, elapsed / CapPressDownSeconds);
            }
            else
            {
                scale.z = Mathf.SmoothStep(
                    CapPressedDepthZ, _capRestScale.z,
                    (elapsed - CapPressDownSeconds) / (CapPressTotalSeconds - CapPressDownSeconds));
            }
            _cap.localScale = scale;
        }

        /// <summary>Cap dip every frame; interactable/hover-tip refresh on the bezel buttons' cadence.</summary>
        internal static void Tick()
        {
            if (_trigger == null)
                return;
            AdvanceCapPress();
            if (Time.unscaledTime < _nextStateRefreshAt)
                return;
            _nextStateRefreshAt = Time.unscaledTime + StateRefreshIntervalSeconds;

            if (CCTVMonitorFeedSync.IsEntryAvailable(out string reason))
            {
                _trigger.interactable = true;
                _trigger.hoverTip = HoverTip;
            }
            else
            {
                _trigger.interactable = false;
                _trigger.disabledHoverTip = reason ?? string.Empty;
            }
        }

        /// <summary>
        /// Starts the cap dip (the vanilla press clip's depth curve, driven in
        /// Tick) and plays the teleporter press SFX. Fired at the enter
        /// animation's press contact.
        /// </summary>
        internal static void PlayPressAnimation()
        {
            _pressStartedAt = Time.time;

            if (_audio != null && _pressSfx != null)
                _audio.PlayOneShot(_pressSfx, PressSfxVolume);
        }

        /// <summary>
        /// Ship-object scan node on the access button, alive exactly as long as
        /// the button (child of the clone, so purchase gating and Shutdown
        /// teardown come from the button lifecycle). Same construction as the
        /// other ship nodes (ship battery, stash) but with a short range.
        /// </summary>
        private static void BuildScanNode(GameObject clone)
        {
            Transform anchor = _trigger != null ? _trigger.transform : clone.transform;

            GameObject scanObject = new GameObject(ScanNodeName);
            // Parent to the clone root, not the animated cap, so the node does
            // not sink with the press animation; position it at the cap.
            scanObject.transform.SetParent(clone.transform, false);
            scanObject.transform.position = anchor.position;

            try
            {
                scanObject.tag = "DoNotSet";
            }
            catch (UnityException ex)
            {
                if (Y4NGZCore.Diagnostics.LogGate.Once("LethalCCTV.AccessButton.scanNodeTag", Y4NGZCore.Diagnostics.LogScope.Round))
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Access button scan node tag 'DoNotSet' could not be set; the node keeps its default tag: {ex.Message}");
            }

            SphereCollider collider = scanObject.AddComponent<SphereCollider>();
            collider.isTrigger = true;
            collider.radius = 0.3f;

            ScanNodeProperties scanNode = scanObject.AddComponent<ScanNodeProperties>();
            scanNode.scrapValue = 0;
            ScanNodePolicy.Apply(scanNode, ScanNodeRole.SmallFixture, ScanNodePolicy.PointOfInterest, ScanNodeHeader, ScanNodeSubText);
        }

        private static void OnPressed(PlayerControllerB player)
        {
            // The staged station build makes the button one frame before it publishes.
            if (!CCTVOperatorStation.IsReady)
                return;
            CCTVVanillaMonitorButtons.RequestEntry(player);
        }

        private static Transform ResolveTemplateButtonContainer(out AudioClip pressSfx)
        {
            pressSfx = null;
            StartOfRound sor = StartOfRound.Instance;
            if (sor == null || sor.unlockablesList == null || sor.unlockablesList.unlockables == null)
                return null;

            for (int i = 0; i < sor.unlockablesList.unlockables.Count; i++)
            {
                UnlockableItem unlockable = sor.unlockablesList.unlockables[i];
                GameObject prefab = unlockable != null ? unlockable.prefabObject : null;
                if (prefab == null)
                    continue;

                ShipTeleporter teleporter = prefab.GetComponent<ShipTeleporter>();
                if (teleporter == null || teleporter.isInverseTeleporter)
                    continue;

                Transform container = prefab.transform.Find(TemplateChildName);
                if (container == null)
                    continue;

                pressSfx = teleporter.buttonPressSFX;
                return container;
            }

            return null;
        }

        /// <summary>
        /// The clone must carry no live vanilla logic: the glass' networked
        /// AnimatedObjectTrigger has no NetworkObject here, and the serialized
        /// onInteract calls point at the (uncloned) ShipTeleporter. Keep only
        /// the RedButton InteractTrigger, silenced, for our own listener; every
        /// other MonoBehaviour goes, as do the glass' trigger and collider (the
        /// glass stays open and must never eat the interact ray) and the
        /// vanilla Animator, so no clip can move the glass or cap.
        /// </summary>
        private static void StripClonedBehaviours(GameObject clone)
        {
            MonoBehaviour[] behaviours = clone.GetComponentsInChildren<MonoBehaviour>(includeInactive: true);
            for (int i = 0; i < behaviours.Length; i++)
            {
                MonoBehaviour behaviour = behaviours[i];
                if (behaviour == null)
                    continue;
                if (behaviour is InteractTrigger &&
                    string.Equals(behaviour.gameObject.name, RedButtonChildName, StringComparison.Ordinal))
                {
                    continue;
                }
                UnityEngine.Object.Destroy(behaviour);
            }

            Animator animator = clone.GetComponentInChildren<Animator>(includeInactive: true);
            if (animator != null)
            {
                animator.enabled = false;
                UnityEngine.Object.Destroy(animator);
            }

            if (_glass != null)
            {
                Collider[] glassColliders = _glass.GetComponents<Collider>();
                for (int i = 0; i < glassColliders.Length; i++)
                    UnityEngine.Object.Destroy(glassColliders[i]);
            }
        }

        private static void WireInteractTrigger(GameObject clone)
        {
            Transform redButton = FindChildRecursive(clone.transform, RedButtonChildName);
            _trigger = redButton != null ? redButton.GetComponent<InteractTrigger>() : null;
            if (_trigger == null)
            {
                SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Access button clone has no RedButton InteractTrigger; entry stays on the bezel button.");
                return;
            }

            // Same takeover pattern as the bezel buttons: silence the serialized
            // vanilla calls (they reference the uncloned ShipTeleporter), keep
            // the trigger alive for our runtime listener.
            if (_trigger.onInteract != null)
            {
                int count = _trigger.onInteract.GetPersistentEventCount();
                for (int i = 0; i < count; i++)
                    _trigger.onInteract.SetPersistentListenerState(i, UnityEventCallState.Off);
            }

            _listener = OnPressed;
            _trigger.onInteract.AddListener(_listener);
            _trigger.hoverTip = HoverTip;
            _trigger.interactable = true;
        }

        private static Transform FindChildRecursive(Transform root, string childName)
        {
            if (root == null)
                return null;
            if (string.Equals(root.name, childName, StringComparison.Ordinal))
                return root;
            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildRecursive(root.GetChild(i), childName);
                if (found != null)
                    return found;
            }
            return null;
        }
    }
}
