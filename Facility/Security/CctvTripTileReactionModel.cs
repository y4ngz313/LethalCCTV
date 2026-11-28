using System.Collections.Generic;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// #1741 Y1: the rules of the tile reaction at a camera lock, as plain data. A lock edge flickers
    /// the camera tile's powered lights for <see cref="FlickerSeconds"/> and turns the nearest light
    /// bar steady red until the lock ends. <see cref="CctvTripTileReaction"/> and
    /// <see cref="InteriorAlarmFixture"/> step these on every peer. UnityEngine-free so the
    /// regression harness links it.
    /// </summary>
    internal static class CctvTripTileReactionModel
    {
        internal const float FlickerSeconds = 0.6f;

        // The lights cut at the lock, then toggle at each edge: on, off, on, off, on. An odd edge
        // count ends the flicker lit; the restore at FlickerSeconds writes the captured state back.
        private static readonly float[] FlickerEdgesSeconds = { 0.08f, 0.14f, 0.3f, 0.38f, 0.52f };

        internal enum LockEdge { None, Adopt, React }

        internal enum BarMode { Normal, TripRed, Alarm }

        /// <summary>Whether the flickered lights are lit <paramref name="elapsedSeconds"/> after the
        /// lock edge. Lit before the edge and from <see cref="FlickerSeconds"/> on.</summary>
        internal static bool LightsOnAt(float elapsedSeconds)
        {
            if (elapsedSeconds < 0f || elapsedSeconds >= FlickerSeconds)
                return true;

            int edges = 0;
            while (edges < FlickerEdgesSeconds.Length && elapsedSeconds >= FlickerEdgesSeconds[edges])
                edges++;
            return (edges & 1) == 1;
        }

        /// <summary>
        /// One camera's lock against the last lock this peer reacted to. A running lock that differs
        /// from it is an edge: <see cref="LockEdge.React"/> (flicker and bar), or
        /// <see cref="LockEdge.Adopt"/> (bar only, for the remainder) on the first tick after a round
        /// reset or the carrier's arrival (<paramref name="adoptAll"/>), or for a camera this peer
        /// has not seen yet (<paramref name="seen"/> false), whose lock is one a late joiner missed.
        /// </summary>
        internal static LockEdge ClassifyLock(bool seen, float reactedLockUntil, float lockUntil, float serverNow,
            bool adoptAll)
        {
            if (lockUntil <= serverNow)
                return LockEdge.None;
            if (seen && reactedLockUntil == lockUntil)
                return LockEdge.None;
            return adoptAll || !seen ? LockEdge.Adopt : LockEdge.React;
        }

        /// <summary>
        /// The bar nearest <paramref name="camera"/> among the bars in the camera's tile or in a tile
        /// connected to it through a used doorway (<paramref name="neighbourTileIds"/>). Ties keep the
        /// first. -1 when no bar qualifies.
        /// </summary>
        internal static int PickNearestBar(Point3 camera, int cameraTileId, ICollection<int> neighbourTileIds,
            IReadOnlyList<BarCandidate> bars)
        {
            if (bars == null)
                return -1;

            int best = -1;
            float bestSqrDistance = float.MaxValue;
            for (int i = 0; i < bars.Count; i++)
            {
                BarCandidate bar = bars[i];
                bool eligible = bar.TileId == cameraTileId ||
                                (neighbourTileIds != null && neighbourTileIds.Contains(bar.TileId));
                if (!eligible)
                    continue;

                float sqrDistance = camera.SqrDistance(bar.Position);
                if (sqrDistance < bestSqrDistance)
                {
                    bestSqrDistance = sqrDistance;
                    best = i;
                }
            }

            return best;
        }

        internal readonly struct Point3
        {
            internal readonly float X;
            internal readonly float Y;
            internal readonly float Z;

            internal Point3(float x, float y, float z)
            {
                X = x;
                Y = y;
                Z = z;
            }

            internal float SqrDistance(Point3 other)
            {
                float dx = X - other.X;
                float dy = Y - other.Y;
                float dz = Z - other.Z;
                return dx * dx + dy * dy + dz * dz;
            }
        }

        internal readonly struct BarCandidate
        {
            internal readonly Point3 Position;
            internal readonly int TileId;

            internal BarCandidate(Point3 position, int tileId)
            {
                Position = position;
                TileId = tileId;
            }
        }

        internal readonly struct Rgba
        {
            internal readonly float R;
            internal readonly float G;
            internal readonly float B;
            internal readonly float A;

            internal Rgba(float r, float g, float b, float a)
            {
                R = r;
                G = g;
                B = b;
                A = a;
            }
        }

        /// <summary>
        /// Handles with the state each had before a flicker first touched it. A handle already held
        /// keeps its first capture, so a second lock during a flicker never records a flickered-off
        /// light as its previous state. The restore walks <see cref="Count"/>, <see cref="HandleAt"/>
        /// and <see cref="StateAt"/>, writes each first capture back, then calls <see cref="Clear"/>.
        /// Allocates only when it grows past its capacity.
        /// </summary>
        internal sealed class CaptureLedger<THandle, TState> where THandle : class
        {
            private readonly List<THandle> _handles = new List<THandle>();
            private readonly List<TState> _states = new List<TState>();

            internal int Count => _handles.Count;

            internal THandle HandleAt(int index) => _handles[index];

            internal TState StateAt(int index) => _states[index];

            internal bool Contains(THandle handle)
            {
                for (int i = 0; i < _handles.Count; i++)
                {
                    if (ReferenceEquals(_handles[i], handle))
                        return true;
                }

                return false;
            }

            /// <summary>Records <paramref name="state"/> for <paramref name="handle"/>; false, and
            /// nothing recorded, when the handle is already held.</summary>
            internal bool Capture(THandle handle, TState state)
            {
                if (handle == null || Contains(handle))
                    return false;

                _handles.Add(handle);
                _states.Add(state);
                return true;
            }

            internal void Clear()
            {
                _handles.Clear();
                _states.Clear();
            }
        }

        /// <summary>
        /// One light bar's trip override. The first <see cref="Begin"/> saves the colour the bar had;
        /// a lock that overlaps (the override still active, expired or not) only extends
        /// <see cref="Until"/> and keeps that first saved colour. <see cref="End"/> hands it back.
        /// Times are server time, so every peer ends the red at the lock's end.
        /// </summary>
        internal sealed class BarOverride
        {
            internal bool Active { get; private set; }
            internal float Until { get; private set; }
            internal Rgba SavedColour { get; private set; }

            /// <summary>True when this call started the override and saved
            /// <paramref name="currentColour"/>; false when it only extended a running one, or the
            /// lock has already ended.</summary>
            internal bool Begin(float now, float until, Rgba currentColour)
            {
                if (until <= now)
                    return false;

                if (Active)
                {
                    if (until > Until)
                        Until = until;
                    return false;
                }

                Active = true;
                Until = until;
                SavedColour = currentColour;
                return true;
            }

            /// <summary>The siren, a protocol alarm or the meltdown warning (<paramref name="alarm"/>)
            /// outranks the trip red; the red shows while the override runs; otherwise the bar's
            /// normal idle path.</summary>
            internal BarMode Resolve(float now, bool alarm)
            {
                if (alarm)
                    return BarMode.Alarm;
                return Active && now < Until ? BarMode.TripRed : BarMode.Normal;
            }

            internal bool IsExpired(float now) => Active && now >= Until;

            /// <summary>Ends the override. False when none ran; otherwise
            /// <paramref name="savedColour"/> is the colour saved at its first Begin.</summary>
            internal bool End(out Rgba savedColour)
            {
                savedColour = SavedColour;
                if (!Active)
                    return false;

                Active = false;
                Until = 0f;
                SavedColour = default;
                return true;
            }
        }
    }
}
