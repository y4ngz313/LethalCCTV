using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>
    /// Unity-free page-order rules for runtime feeds registered through
    /// <c>QuadCameraAssignment.RegisterDynamicFeed</c> (#1741). Kept generic so the rows exercise the
    /// production composition and page-preservation code with plain reference types.
    /// </summary>
    internal static class DynamicFeedOrder
    {
        // Dungeon cameras use indices >= 0, the EXT feed -900000 and ship hull feeds <= -1000000, so
        // dynamic feeds hash into the gap between them. The index is an identity peers agree on
        // (squad pings and device commands resolve a camera by it), so it derives from the label only.
        internal const int CameraIndexCeiling = -900001;
        internal const int CameraIndexSpan = 99999;
        internal const int CameraIndexFloor = CameraIndexCeiling - CameraIndexSpan + 1;

        /// <summary>
        /// Station page order: the EXT feed first, then support cameras, then dynamic feeds, then the
        /// ordinary interior cameras, then ship hull feeds. Each bucket keeps the order it is given (the
        /// dynamic, EXT and hull buckets arrive sorted by <see cref="CompareByLabel"/>). A null bucket is empty.
        /// </summary>
        internal static List<T> Compose<T>(
            IReadOnlyList<T> entrance,
            IReadOnlyList<T> support,
            IReadOnlyList<T> dynamicFeeds,
            IReadOnlyList<T> ordinary,
            IReadOnlyList<T> shipHull)
        {
            var combined = new List<T>(Count(entrance) + Count(support) + Count(dynamicFeeds) + Count(ordinary) + Count(shipHull));
            Append(combined, entrance);
            Append(combined, support);
            Append(combined, dynamicFeeds);
            Append(combined, ordinary);
            Append(combined, shipHull);
            return combined;
        }

        /// <summary>
        /// Label order for the dynamic, EXT and ship hull buckets: ordinal by label, then by camera index
        /// (derived from the label). Registration order never enters, so every peer, and a late joiner,
        /// pages the same feeds alike; <c>DRONE n</c> sorts before <c>T05 UNIT n</c>.
        /// </summary>
        internal static int CompareByLabel(string labelA, int indexA, string labelB, int indexB)
        {
            int cmp = string.CompareOrdinal(labelA, labelB);
            return cmp != 0 ? cmp : indexA.CompareTo(indexB);
        }

        /// <summary>
        /// The page that keeps the operator on the feed they were watching after the order changed: the
        /// index of <c>oldOrder[oldPage]</c> in <paramref name="newOrder"/> by reference; when that feed is
        /// gone (or <paramref name="oldPage"/> was out of range) <paramref name="oldPage"/> clamped to the
        /// new order. 0 for an empty order.
        /// </summary>
        internal static int PreservePage<T>(IReadOnlyList<T> oldOrder, int oldPage, IReadOnlyList<T> newOrder) where T : class
        {
            int count = Count(newOrder);
            if (count == 0)
                return 0;

            if (oldOrder != null && oldPage >= 0 && oldPage < oldOrder.Count)
            {
                T current = oldOrder[oldPage];
                if (current != null)
                {
                    for (int i = 0; i < count; i++)
                    {
                        if (ReferenceEquals(newOrder[i], current))
                            return i;
                    }
                }
            }

            return Math.Max(0, Math.Min(oldPage, count - 1));
        }

        /// <summary>
        /// FNV-1a of <paramref name="label"/> folded into the dynamic range. When <paramref name="inUse"/>
        /// reports a live feed holds the index (two feeds with one label) it steps down, wrapping at the floor.
        /// </summary>
        internal static int CameraIndexFor(string label, Predicate<int> inUse)
        {
            uint hash = 2166136261u;
            if (label != null)
            {
                unchecked
                {
                    for (int i = 0; i < label.Length; i++)
                    {
                        hash ^= label[i];
                        hash *= 16777619u;
                    }
                }
            }

            int index = CameraIndexCeiling - (int)(hash % (uint)CameraIndexSpan);
            if (inUse == null)
                return index;

            for (int probes = 0; probes < CameraIndexSpan && inUse(index); probes++)
                index = index == CameraIndexFloor ? CameraIndexCeiling : index - 1;
            return index;
        }

        private static int Count<T>(IReadOnlyList<T> list) => list != null ? list.Count : 0;

        private static void Append<T>(List<T> target, IReadOnlyList<T> source)
        {
            for (int i = 0, n = Count(source); i < n; i++)
                target.Add(source[i]);
        }
    }

    /// <summary>
    /// Insertion-ordered set of live dynamic feeds. <see cref="Add"/> returns a handle whose
    /// <c>Dispose</c> removes the item once, then runs the removal callback; later calls do nothing.
    /// </summary>
    internal sealed class DynamicFeedRegistry<T> where T : class
    {
        private readonly List<T> _items = new List<T>(4);

        internal IReadOnlyList<T> Items => _items;

        internal IDisposable Add(T item, Action onRemoved)
        {
            if (item == null)
                throw new ArgumentNullException(nameof(item));

            _items.Add(item);
            return new Handle(this, item, onRemoved);
        }

        internal int IndexOf(T item)
        {
            for (int i = 0; i < _items.Count; i++)
            {
                if (ReferenceEquals(_items[i], item))
                    return i;
            }
            return -1;
        }

        private void Remove(T item)
        {
            int index = IndexOf(item);
            if (index >= 0)
                _items.RemoveAt(index);
        }

        private sealed class Handle : IDisposable
        {
            private DynamicFeedRegistry<T> _registry;
            private readonly T _item;
            private Action _onRemoved;

            internal Handle(DynamicFeedRegistry<T> registry, T item, Action onRemoved)
            {
                _registry = registry;
                _item = item;
                _onRemoved = onRemoved;
            }

            public void Dispose()
            {
                DynamicFeedRegistry<T> registry = _registry;
                if (registry == null)
                    return;

                _registry = null;
                Action onRemoved = _onRemoved;
                _onRemoved = null;
                registry.Remove(_item);
                onRemoved?.Invoke();
            }
        }
    }
}
