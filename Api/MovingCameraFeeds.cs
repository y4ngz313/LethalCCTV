using System;
using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Cameras;

namespace LethalCCTV.Api
{
    /// <summary>
    /// Station feeds for cameras another plugin carries on a moving body (Y4NGZMonsters' TYPE-05 robot
    /// heads). The caller never references LethalCCTV at compile time: it resolves this type by name in
    /// the <c>com.y4ngz.company.lethalcctv</c> assembly and each method by its exact parameter types, so
    /// the namespace, names, signatures and constants are a cross-plugin contract.
    /// <para>
    /// Every method takes only <see cref="Transform"/>, <see cref="Vector3"/>, string, int, float and bool
    /// and never throws: a failure logs once per method and returns 0 or false. Calls act on this peer
    /// only; there is no networking. Each peer registers its own feeds, and every peer pages them alike
    /// because dynamic feeds page in label order (ordinal, then camera index), not registration order.
    /// </para>
    /// <para>
    /// A feed is never in the security registry, never jammed by the facility shutdown, has no radar
    /// marker and shows only once the CCTV Terminal is bought (the station's own gate). Every feed is
    /// removed at the CCTV round reset (ship leave, ready-to-land, end of game, disconnect) and when its
    /// camera object dies with its root; after that its handle is unknown and every call returns false.
    /// </para>
    /// </summary>
    public static class MovingCameraFeeds
    {
        /// <summary>The fixed-camera frame, what a drone feed shows.</summary>
        public const string StyleFacility = MovingFeedRules.StyleFacility;
        /// <summary>The TYPE-05 machine-vision look.</summary>
        public const string StyleType05 = MovingFeedRules.StyleType05;
        /// <summary>Dim four-bar frame, light word (DORMANT, SHUTDOWN, ACTIVE).</summary>
        public const string ToneDim = MovingFeedRules.ToneDim;
        /// <summary>Red frame and red word, blinking (WAKING).</summary>
        public const string ToneWarning = MovingFeedRules.ToneWarning;
        /// <summary>Solid red plate, dark word (HUNTING).</summary>
        public const string ToneAlert = MovingFeedRules.ToneAlert;

        private static readonly List<Entry> Entries = new List<Entry>(8);
        // The last handle handed out; handles are monotonic per process and never reused.
        private static int _lastFeed;

        private static bool _registerFailureLogged;
        private static bool _setRootFailureLogged;
        private static bool _setStatusFailureLogged;
        private static bool _setTargetFailureLogged;
        private static bool _setTargetPointFailureLogged;
        private static bool _clearTargetFailureLogged;
        private static bool _setSignalLostFailureLogged;
        private static bool _unregisterFailureLogged;
        private static bool _tickFailureLogged;
        private static bool _resetRoundFailureLogged;

        internal static bool HasFeeds => Entries.Count > 0;

        /// <summary>
        /// Adds a station feed whose disabled camera sits at <paramref name="root"/>'s local origin, looking
        /// along its +Z, and returns its handle (1 or more). A blank label becomes <c>FEED</c>; an unknown
        /// style becomes <see cref="StyleFacility"/>. The feed starts with an empty status, tone dim, no
        /// target and its signal live. 0 for a null or destroyed root.
        /// </summary>
        public static int Register(Transform root, string label, string style)
        {
            try
            {
                if (root == null)
                    return 0;

                string resolvedLabel = MovingFeedRules.ResolveLabel(label);
                var state = new MovingFeedState { Style = MovingFeedRules.ResolveStyle(style) };
                MovingFeedCamera camera = MovingFeedCamera.Create(root, resolvedLabel, state);
                int feed = ++_lastFeed;
                Entries.Add(new Entry(feed, resolvedLabel, state, camera));
                return feed;
            }
            catch (Exception ex)
            {
                LogFailure(ref _registerFailureLogged, nameof(Register), ex);
                return 0;
            }
        }

        /// <summary>
        /// Moves the feed's camera to <paramref name="root"/>'s local origin (a hand-over between bodies).
        /// False, and nothing changes, for an unknown handle or a null or destroyed root.
        /// </summary>
        public static bool SetRoot(int feed, Transform root)
        {
            try
            {
                Entry entry = Find(feed);
                if (entry == null || root == null)
                    return false;
                return entry.Camera.Reparent(root);
            }
            catch (Exception ex)
            {
                LogFailure(ref _setRootFailureLogged, nameof(SetRoot), ex);
                return false;
            }
        }

        /// <summary>
        /// The state word and the tone of its plate (<see cref="ToneDim"/>, <see cref="ToneWarning"/>,
        /// <see cref="ToneAlert"/>). An unknown tone is dim; null text is empty. False for an unknown handle.
        /// </summary>
        public static bool SetStatus(int feed, string text, string tone)
        {
            try
            {
                Entry entry = Find(feed);
                if (entry == null)
                    return false;

                string resolvedText = text ?? string.Empty;
                MovingFeedTone resolvedTone = MovingFeedRules.ResolveTone(tone);
                MovingFeedState state = entry.State;
                if (string.Equals(state.StatusText, resolvedText, StringComparison.Ordinal) && state.Tone == resolvedTone)
                    return true;

                state.StatusText = resolvedText;
                state.Tone = resolvedTone;
                entry.Camera.Changed(signalLostChanged: false);
                return true;
            }
            catch (Exception ex)
            {
                LogFailure(ref _setStatusFailureLogged, nameof(SetStatus), ex);
                return false;
            }
        }

        /// <summary>
        /// Frames an upright person-sized volume (0.6 m wide, 1.9 m tall) standing at
        /// <paramref name="target"/>'s position, projected through the feed camera each repaint. A
        /// <paramref name="distance"/> of 0 or more is shown as given; below 0 the station measures it each
        /// repaint from the feed camera to the volume's centre. A null target clears the target. False for
        /// an unknown handle.
        /// </summary>
        public static bool SetTarget(int feed, Transform target, float distance)
        {
            try
            {
                Entry entry = Find(feed);
                if (entry == null)
                    return false;
                if (target == null)
                {
                    Clear(entry);
                    return true;
                }

                float resolvedDistance = MovingFeedRules.ResolveDistance(distance);
                MovingFeedState state = entry.State;
                if (ReferenceEquals(state.Target, target) && !state.HasTargetPoint && state.TargetDistance == resolvedDistance)
                    return true;

                state.Target = target;
                state.HasTargetPoint = false;
                state.TargetDistance = resolvedDistance;
                entry.Camera.Changed(signalLostChanged: false);
                return true;
            }
            catch (Exception ex)
            {
                LogFailure(ref _setTargetFailureLogged, nameof(SetTarget), ex);
                return false;
            }
        }

        /// <summary>
        /// <see cref="SetTarget"/> with the volume standing on a fixed world point. False for an unknown handle.
        /// </summary>
        public static bool SetTargetPoint(int feed, Vector3 point, float distance)
        {
            try
            {
                Entry entry = Find(feed);
                if (entry == null)
                    return false;

                float resolvedDistance = MovingFeedRules.ResolveDistance(distance);
                MovingFeedState state = entry.State;
                Vector3 held = state.TargetPoint;
                if (ReferenceEquals(state.Target, null) && state.HasTargetPoint && state.TargetDistance == resolvedDistance &&
                    held.x == point.x && held.y == point.y && held.z == point.z)
                    return true;

                state.Target = null;
                state.HasTargetPoint = true;
                state.TargetPoint = point;
                state.TargetDistance = resolvedDistance;
                entry.Camera.Changed(signalLostChanged: false);
                return true;
            }
            catch (Exception ex)
            {
                LogFailure(ref _setTargetPointFailureLogged, nameof(SetTargetPoint), ex);
                return false;
            }
        }

        /// <summary>No target: the style shows its idle window. False for an unknown handle.</summary>
        public static bool ClearTarget(int feed)
        {
            try
            {
                Entry entry = Find(feed);
                if (entry == null)
                    return false;
                Clear(entry);
                return true;
            }
            catch (Exception ex)
            {
                LogFailure(ref _clearTargetFailureLogged, nameof(ClearTarget), ex);
                return false;
            }
        }

        /// <summary>
        /// Lost binds the feed offline (black picture, camera not rendered) and the style shows SIGNAL LOST;
        /// not lost brings the picture back. False for an unknown handle.
        /// </summary>
        public static bool SetSignalLost(int feed, bool lost)
        {
            try
            {
                Entry entry = Find(feed);
                if (entry == null)
                    return false;
                if (entry.State.SignalLost == lost)
                    return true;

                entry.State.SignalLost = lost;
                entry.Camera.Changed(signalLostChanged: true);
                return true;
            }
            catch (Exception ex)
            {
                LogFailure(ref _setSignalLostFailureLogged, nameof(SetSignalLost), ex);
                return false;
            }
        }

        /// <summary>
        /// Removes the feed from the station and destroys the camera object LethalCCTV made. True when the
        /// handle was held; later calls with it return false.
        /// </summary>
        public static bool Unregister(int feed)
        {
            try
            {
                int index = IndexOf(feed);
                if (index < 0)
                    return false;

                Entry entry = Entries[index];
                Entries.RemoveAt(index);
                entry.Camera.Dispose();
                return true;
            }
            catch (Exception ex)
            {
                LogFailure(ref _unregisterFailureLogged, nameof(Unregister), ex);
                return false;
            }
        }

        /// <summary>
        /// The bootstrap's per-frame step while any feed is held: drops every feed whose camera object died
        /// with its root (a body destroyed without <see cref="Unregister"/>) and takes it off the station.
        /// </summary>
        internal static void Tick()
        {
            for (int i = Entries.Count - 1; i >= 0; i--)
            {
                Entry entry = Entries[i];
                if (entry.Camera.Alive)
                    continue;

                Entries.RemoveAt(i);
                try
                {
                    entry.Camera.Dispose();
                }
                catch (Exception ex)
                {
                    LogFailure(ref _tickFailureLogged, nameof(Tick), ex);
                }
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] Moving feed {entry.Feed} '{entry.Label}' dropped: its camera object was destroyed with its root.");
            }
        }

        /// <summary>
        /// Called from <c>CctvRoundLifecyclePatches.ResetRound</c>, which every peer runs at each round
        /// boundary: removes every feed, so every handle becomes unknown.
        /// </summary>
        internal static void ResetRound()
        {
            for (int i = Entries.Count - 1; i >= 0; i--)
            {
                Entry entry = Entries[i];
                Entries.RemoveAt(i);
                try
                {
                    entry.Camera.Dispose();
                }
                catch (Exception ex)
                {
                    LogFailure(ref _resetRoundFailureLogged, nameof(ResetRound), ex);
                }
            }
        }

        private static void Clear(Entry entry)
        {
            MovingFeedState state = entry.State;
            if (ReferenceEquals(state.Target, null) && !state.HasTargetPoint)
                return;

            state.Target = null;
            state.HasTargetPoint = false;
            entry.Camera.Changed(signalLostChanged: false);
        }

        private static Entry Find(int feed)
        {
            int index = IndexOf(feed);
            return index >= 0 ? Entries[index] : null;
        }

        private static int IndexOf(int feed)
        {
            for (int i = 0; i < Entries.Count; i++)
            {
                if (Entries[i].Feed == feed)
                    return i;
            }
            return -1;
        }

        private static void LogFailure(ref bool logged, string method, Exception ex)
        {
            if (logged)
                return;
            logged = true;
            SurveillanceBootstrap.Log?.LogError($"[LethalCCTV] MovingCameraFeeds.{method} failed (logged once): {ex}");
        }

        private sealed class Entry
        {
            internal readonly int Feed;
            internal readonly string Label;
            internal readonly MovingFeedState State;
            internal readonly MovingFeedCamera Camera;

            internal Entry(int feed, string label, MovingFeedState state, MovingFeedCamera camera)
            {
                Feed = feed;
                Label = label;
                State = state;
                Camera = camera;
            }
        }
    }
}
