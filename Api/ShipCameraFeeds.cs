using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Facility.Security;
using Y4NGZCompany.ShipSystems.Surveillance;

namespace LethalCCTV.Api
{
    /// <summary>
    /// #1525 S7b - station feeds for cameras another plugin mounts outside the facility (Y4NGZShipSystems'
    /// ship hull cameras). ShipSystems never references LethalCCTV at compile time: it resolves this type
    /// with <c>Type.GetType("LethalCCTV.Api.ShipCameraFeeds, LethalCCTV", false)</c> and the two methods by
    /// these exact parameter types, so the namespace, names and signatures are a cross-plugin contract.
    /// </summary>
    public static class ShipCameraFeeds
    {
        internal const string SecurityExclusionReason = "ship hull feed";
        private const string HolderNamePrefix = "LethalCCTVCamera_Ship_";
        private const string FallbackLabel = "SHIP CAMERA";

        private static readonly List<Entry> Entries = new List<Entry>(4);
        private static bool _registerFailureLogged;
        private static bool _unregisterFailureLogged;

        internal static bool HasFeeds => Entries.Count > 0;

        /// <summary>
        /// Adds or updates one station feed whose camera sits at <paramref name="cameraRoot"/>'s pose (looks
        /// along its +Z). Idempotent per cameraRoot (a repeat call only updates the label). True when the feed
        /// is held (attached now or queued until the CCTV terminal is purchased and the round's station is
        /// ready). False for a null/destroyed root.
        /// </summary>
        public static bool Register(Component cameraRoot, string label)
        {
            try
            {
                if (cameraRoot == null)
                    return false;

                Prune();
                string resolvedLabel = string.IsNullOrWhiteSpace(label) ? FallbackLabel : label.Trim();
                int index = IndexOfEntry(cameraRoot);
                if (index < 0)
                {
                    int cameraIndex = ShipCameraFeedPolicy.CameraIndexFor(resolvedLabel, IsCameraIndexInUse);
                    Entries.Add(new Entry(cameraRoot, CreateHolder(cameraRoot, resolvedLabel, cameraIndex)));
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV] Ship hull feed registered label='{resolvedLabel}' index={cameraIndex} root='{cameraRoot.name}' (#1525).");
                }
                else
                {
                    Relabel(Entries[index].Holder, resolvedLabel);
                }

                EnsureAttached();
                return true;
            }
            catch (System.Exception ex)
            {
                if (!_registerFailureLogged)
                {
                    _registerFailureLogged = true;
                    SurveillanceBootstrap.Log?.LogError($"[LethalCCTV] ShipCameraFeeds.Register failed (logged once): {ex}");
                }
                return false;
            }
        }

        /// <summary>
        /// Removes that feed from the station and from security detection and destroys the holder object
        /// LethalCCTV created under <paramref name="cameraRoot"/>. True when a feed for cameraRoot was held.
        /// Never throws.
        /// </summary>
        public static bool Unregister(Component cameraRoot)
        {
            try
            {
                // By reference: a root destroyed before this call still names its entry.
                if (ReferenceEquals(cameraRoot, null))
                    return false;

                int index = IndexOfEntry(cameraRoot);
                bool held = index >= 0;
                if (held)
                {
                    CCTVCamera holder = Entries[index].Holder;
                    Entries.RemoveAt(index);
                    Detach(holder);
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV] Ship hull feed unregistered label='{(holder != null ? holder.ResolvedLabel : "<destroyed>")}' (#1525).");
                }

                Prune();
                return held;
            }
            catch (System.Exception ex)
            {
                if (!_unregisterFailureLogged)
                {
                    _unregisterFailureLogged = true;
                    SurveillanceBootstrap.Log?.LogError($"[LethalCCTV] ShipCameraFeeds.Unregister failed (logged once): {ex}");
                }
                return false;
            }
        }

        /// <summary>
        /// The bootstrap's per-frame ensure while any feed is held. The round drops ship feeds in several
        /// places this has to follow: the ship-phase Unassign, the cameras-ready base Assign (it clears the
        /// supplementary set), the registry rebuild at <c>RegisterCameras</c> and the round reset. Each frame
        /// it re-queues a feed the order lost and re-registers one the registry lost, once the station can
        /// take them.
        /// </summary>
        internal static void Tick()
        {
            Prune();
            EnsureAttached();
        }

        /// <summary>
        /// Called from <c>CctvRoundLifecyclePatches.ResetRound</c>, which every peer runs at each round
        /// boundary, next to the registry and shutdown-set resets. A facility holder dies with its interior,
        /// but a hull holder lives as long as its prop, so its disabled/broken latches would outlast the
        /// shutdown sets that set them. Returns every held holder to a fresh holder's security state;
        /// the station order and registry membership stay as they are for <see cref="Tick"/> to rebuild.
        /// </summary>
        internal static void ResetRoundState()
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                CCTVCamera holder = Entries[i].Holder;
                if (holder != null)
                    holder.ResetRoundSecurityState();
            }
        }

        private static void EnsureAttached()
        {
            if (Entries.Count == 0)
                return;

            bool purchased = CCTVTerminalUnlockable.IsPurchased();
            // Not StartOfRound.inShipPhase: it turns false only in openingDoorsSequence, after the landing
            // round's CamerasReady. The ship-phase Unassign clears all three of these instead.
            bool stationRound = QuadCameraAssignment.HasRoundAssignment || SurveillanceBootstrap.CamerasReadyFollowUpsRunning;
            bool gateOpen = InteriorSupportCameraInjector.SupportInjectionGateOpen();
            if (!ShipCameraFeedPolicy.CanAttach(purchased, stationRound, gateOpen))
                return;

            for (int i = 0; i < Entries.Count; i++)
            {
                CCTVCamera holder = Entries[i].Holder;
                var state = new ShipCameraFeedState(
                    purchased,
                    stationRound,
                    gateOpen,
                    QuadCameraAssignment.HoldsCamera(holder),
                    CctvSecurityCameraRegistry.Contains(holder));
                Run(ShipCameraFeedPolicy.Attach(in state), holder);
            }
        }

        private static void Detach(CCTVCamera holder)
        {
            Run(ShipCameraFeedPolicy.Detach(
                QuadCameraAssignment.HoldsCamera(holder),
                CctvSecurityCameraRegistry.Contains(holder),
                holder != null), holder);
        }

        private static void Run(ShipCameraFeedSteps steps, CCTVCamera holder)
        {
            for (int i = 0; i < steps.Count; i++)
            {
                switch (steps[i])
                {
                    case ShipCameraFeedStep.RegisterFeed:
                        QuadCameraAssignment.RegisterSupplementaryCamera(holder);
                        break;
                    case ShipCameraFeedStep.RegisterDetection:
                        CctvSecurityCameraRegistry.RegisterSupplementaryCamera(holder);
                        // The crew's own hull camera never hunts: a security-active one would raise the
                        // facility alarm on players walking out of the ship (the detection probe has no
                        // inside-factory test). Same standing exclusion as CctvMainEntranceTileRule.
                        CctvSecurityCameraState state = CctvSecurityCameraRegistry.Find(holder);
                        if (state != null)
                        {
                            state.SecurityExclusionReason = SecurityExclusionReason;
                            state.ClearActive();
                        }
                        break;
                    case ShipCameraFeedStep.RemoveFeed:
                        QuadCameraAssignment.RemoveCamera(holder);
                        break;
                    case ShipCameraFeedStep.RemoveDetection:
                        CctvSecurityCameraRegistry.UnregisterCamera(holder);
                        break;
                    case ShipCameraFeedStep.DestroyHolder:
                        if (holder != null)
                            UnityEngine.Object.Destroy(holder.gameObject);
                        break;
                }
            }
        }

        /// <summary>Drops entries whose root or holder Unity object died (scene unload, a prop destroyed
        /// without Unregister) and takes their holders out of the station and the registry.</summary>
        private static void Prune()
        {
            for (int i = Entries.Count - 1; i >= 0; i--)
            {
                Entry entry = Entries[i];
                if (entry.Root != null && entry.Holder != null)
                    continue;

                Entries.RemoveAt(i);
                Detach(entry.Holder);
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] Ship hull feed index={entry.CameraIndex} dropped: its camera root or holder was destroyed (#1525).");
            }
        }

        // Same field set as InteriorSupportCameraInjector.InstantiateAtPose, minus what a hull mount has
        // no use for: no tile or placement corner, no CCTVCameraVisual (the caller's prop is the visual)
        // and no CctvDetectionIndicator (the feed never joins the hostile rotation, so its cone could never
        // light and the component would only cost a LateUpdate). No CaptureBaseline either: it decomposes a
        // world-space aim for ApplyOffsets, which nothing calls on a feed that takes no operator or sweep
        // rotation and rides a moving ship.
        private static CCTVCamera CreateHolder(Component cameraRoot, string label, int cameraIndex)
        {
            var go = new GameObject(HolderNamePrefix + label);
            Transform transform = go.transform;
            transform.SetParent(cameraRoot.transform, worldPositionStays: false);
            transform.localPosition = Vector3.zero;
            transform.localRotation = Quaternion.identity;
            transform.localScale = Vector3.one;

            Camera cam = go.AddComponent<Camera>();
            CCTVCamera holder = go.AddComponent<CCTVCamera>();
            holder.CameraIndex = cameraIndex;
            holder.DisplayLabel = label;
            holder.Cam = cam;
            holder.HdrpData = null;
            holder.IsShipHullFeed = true;
            // The prop's Swivel is the caller's; steering the holder would turn the view away from the lens.
            holder.AllowsOperatorRotation = false;
            holder.ConfigureDisabled();
            return holder;
        }

        private static void Relabel(CCTVCamera holder, string label)
        {
            if (string.Equals(holder.DisplayLabel, label, System.StringComparison.Ordinal))
                return;

            holder.DisplayLabel = label;
            holder.gameObject.name = HolderNamePrefix + label;
            // CctvSecurityCameraState.Label is fixed at registration, so a held registration is dropped and
            // the ensure re-makes it under the new label. The index stays: it is the entry's identity.
            if (CctvSecurityCameraRegistry.Contains(holder))
                CctvSecurityCameraRegistry.UnregisterCamera(holder);
        }

        private static int IndexOfEntry(Component cameraRoot)
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                if (ReferenceEquals(Entries[i].Root, cameraRoot))
                    return i;
            }
            return -1;
        }

        private static bool IsCameraIndexInUse(int cameraIndex)
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                if (Entries[i].CameraIndex == cameraIndex)
                    return true;
            }
            return false;
        }

        private sealed class Entry
        {
            internal readonly Component Root;
            internal readonly CCTVCamera Holder;
            // Kept off the holder so a destroyed holder still logs and frees its index.
            internal readonly int CameraIndex;

            internal Entry(Component root, CCTVCamera holder)
            {
                Root = root;
                Holder = holder;
                CameraIndex = holder.CameraIndex;
            }
        }
    }
}
