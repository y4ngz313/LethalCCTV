using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using UnityEngine;
using Y4NGZCompany.Experience.UITheme;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Station focus's hold on the shared HUD suppression stack. MonitorFocus decides which groups
    /// to hide; this owns what the hold took and the CanvasGroups CCTV added that wait to be destroyed.
    /// Every release ends in <see cref="HudSuppressionRegistry.ReleaseAll(string, float)"/>, which also
    /// reaches a group destroyed since it was taken (Release(group) refuses a dead group).
    ///
    /// <para>A vanilla element's group is held group-only and instantly, never with its element and never
    /// with a fade (<see cref="HoldFade"/>): the registry captures an element's target once, so a hold that
    /// brought the element would hand back the pre-hold target over any write vanilla made meanwhile (a
    /// chat ping's delayed 0.2), and a timed group-only fade on an element group fights HUDManager's lerp.
    /// The focus re-asserts every frame, which keeps such a group hidden.</para>
    ///
    /// <para>A CCTV-added group is destroyed only while nothing holds it and no fade-in is moving it:
    /// Monitor Takeover may have stacked on it, and destroying it under that hold or mid-fade would pop
    /// the HUD back at once. No logging, scene reads or Unity destruction here (destruction is passed
    /// in), so the off-engine HUD harness runs this file as shipped.</para>
    /// </summary>
    internal sealed class CctvFocusHudHold
    {
        internal const string Holder = "LethalCCTV.Focus";

        // Value: the group is a vanilla element's, so it is held and released instantly (HoldFade).
        private readonly Dictionary<CanvasGroup, bool> _held = new Dictionary<CanvasGroup, bool>(ReferenceComparer.Instance);
        private readonly List<CanvasGroup> _pendingDestroy = new List<CanvasGroup>();

        internal int HeldCount => _held.Count;

        internal bool IsHolding => _held.Count > 0;

        internal int PendingDestroyCount => _pendingDestroy.Count;

        /// <summary>
        /// Takes or re-asserts the hold on <paramref name="group"/>; <paramref name="element"/> is the
        /// vanilla <see cref="HUDElement"/> whose group it is, else null. It is never passed to the registry:
        /// it only makes the hold instant. A timed re-assert of another group joins the fade-out already
        /// running. Takes nothing and returns false while <paramref name="enabled"/> is off.
        /// </summary>
        internal bool Take(CanvasGroup group, HUDElement element, bool enabled, float fadeSeconds)
        {
            if (!enabled || group == null)
                return false;

            bool elementGroup = element != null;
            HudSuppressionRegistry.Suppress(group, Holder, null, HoldFade(elementGroup, fadeSeconds));
            _held[group] = elementGroup;
            return true;
        }

        /// <summary>
        /// Releases every group this hold took: element groups one by one and instantly, then the rest
        /// fading back in over <paramref name="fadeSeconds"/>, so the timed sweep never fades an element
        /// group (one destroyed meanwhile has nothing to fade and restores at once). Returns how many it held.
        /// </summary>
        internal int ReleaseAll(float fadeSeconds)
        {
            int released = _held.Count;
            foreach (KeyValuePair<CanvasGroup, bool> held in _held)
            {
                if (held.Value)
                    HudSuppressionRegistry.Release(held.Key, Holder, HoldFade(true, fadeSeconds));
            }

            _held.Clear();
            HudSuppressionRegistry.ReleaseAll(Holder, fadeSeconds);
            return released;
        }

        /// <summary>Teardown: releases every group at once, with no fade left to run.</summary>
        internal int ReleaseAllInstant()
        {
            int released = _held.Count;
            _held.Clear();
            HudSuppressionRegistry.ReleaseAll(Holder);
            return released;
        }

        /// <summary>A CCTV-added group the focus no longer uses; <see cref="PumpPendingDestroy"/> destroys it once free.</summary>
        internal void QueueDestroy(CanvasGroup group)
        {
            if ((object)group != null && !_pendingDestroy.Contains(group))
                _pendingDestroy.Add(group);
        }

        /// <summary>
        /// A rescan found <paramref name="group"/> while it waited to be destroyed. True when it was
        /// waiting: it is no longer destroyed, and the caller keeps it as a CCTV-added group.
        /// </summary>
        internal bool Reclaim(CanvasGroup group) =>
            (object)group != null && _pendingDestroy.Remove(group);

        /// <summary>
        /// Destroys each waiting group nothing holds and no fade-in moves; drops one already destroyed.
        /// Returns how many it destroyed. Allocation-free.
        /// </summary>
        internal int PumpPendingDestroy(Action<CanvasGroup> destroy)
        {
            int destroyed = 0;
            for (int i = _pendingDestroy.Count - 1; i >= 0; i--)
            {
                CanvasGroup group = _pendingDestroy[i];
                if (group == null)
                {
                    _pendingDestroy.RemoveAt(i);
                    continue;
                }

                if (HudSuppressionRegistry.IsSuppressed(group) || HudSuppressionRegistry.IsFadingIn(group))
                    continue;

                _pendingDestroy.RemoveAt(i);
                destroy(group);
                destroyed++;
            }

            return destroyed;
        }

        /// <summary>
        /// Shutdown: nothing pumps after this, so each waiting group no other holder holds is destroyed now,
        /// mid fade-in or not. One another holder (Monitor Takeover) still holds is forgotten and left in
        /// place: that holder's release restores it.
        /// </summary>
        internal int DestroyAllPendingNow(Action<CanvasGroup> destroy)
        {
            int destroyed = 0;
            for (int i = 0; i < _pendingDestroy.Count; i++)
            {
                CanvasGroup group = _pendingDestroy[i];
                if (group == null || IsHeldByAnother(group))
                    continue;

                destroy(group);
                destroyed++;
            }

            _pendingDestroy.Clear();
            return destroyed;
        }

        private static bool IsHeldByAnother(CanvasGroup group) =>
            HudSuppressionRegistry.HolderCount(group) > (HudSuppressionRegistry.IsHeldBy(group, Holder) ? 1 : 0);

        // The one place an element group's hold turns instant (see the class remarks).
        // Core follow-up: once Core tracks vanilla's writes to a held element target, element groups take timed element-backed holds here.
        private static float HoldFade(bool elementGroup, float fadeSeconds) => elementGroup ? 0f : fadeSeconds;

        /// <summary>
        /// True when hiding <paramref name="candidate"/>'s subtree would hide <paramref name="protectedRoot"/>:
        /// the candidate is that root, sits inside it, or encloses it. The focus scan never takes such a
        /// candidate, so the controls overlay, the hacking panel and the game view stay up.
        /// </summary>
        internal static bool TouchesProtected(Transform candidate, Transform protectedRoot)
        {
            if (candidate == null || protectedRoot == null)
                return false;

            return candidate == protectedRoot
                || candidate.IsChildOf(protectedRoot)
                || protectedRoot.IsChildOf(candidate);
        }

        /// <summary>
        /// True when <paramref name="candidate"/> is round-end presentation or sits inside it: vanilla's
        /// <paramref name="endgameStats"/> (the report, XP and fines pages) or a live round-end card. Each keeps its own
        /// visibility: vanilla's Animator drives the pages, and the card repairs its own hide, which a held group refuses.
        /// The focus scan never takes such a candidate. One that only encloses it stays admitted: hiding an ancestor
        /// never raises a hidden child.
        /// </summary>
        internal static bool IsRoundEndPresentation(Transform candidate, Transform endgameStats)
        {
            if (candidate == null)
                return false;

            return (endgameStats != null && candidate.IsChildOf(endgameStats)) || HudRoundEndCard.Encloses(candidate);
        }

        // Held groups are matched by reference, as the registry matches them, so a group destroyed
        // while held still clears out of the set.
        private sealed class ReferenceComparer : IEqualityComparer<CanvasGroup>
        {
            internal static readonly ReferenceComparer Instance = new ReferenceComparer();

            public bool Equals(CanvasGroup x, CanvasGroup y) => ReferenceEquals(x, y);

            public int GetHashCode(CanvasGroup obj) => RuntimeHelpers.GetHashCode(obj);
        }
    }
}
