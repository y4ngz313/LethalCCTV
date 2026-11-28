using System.Collections.Generic;

namespace Y4NGZCompany.Facility.Cameras
{
    /// <summary>
    /// #1433. What a tile's memoised AABB was computed against: the dungeon root's identity,
    /// the root's whole-hierarchy transform count, and the tile's own direct child count.
    /// </summary>
    internal readonly struct TileAabbStamp
    {
        internal TileAabbStamp(int rootId, int rootHierarchyCount, int tileChildCount)
        {
            RootId = rootId;
            RootHierarchyCount = rootHierarchyCount;
            TileChildCount = tileChildCount;
        }

        internal int RootId { get; }
        internal int RootHierarchyCount { get; }
        internal int TileChildCount { get; }
    }

    /// <summary>
    /// #1433. Per-tile memo for <c>DungeonCameraSpawner.ComputeWorldAabbLocal</c>. Unity-free
    /// so the regression suite drives the invalidation rule directly.
    ///
    /// An entry is stale only when the root identity changes (a new dungeon: every entry is
    /// dropped) or the tile's own direct child count changes (something was parented into or
    /// out of that tile). The root's hierarchy count never makes an entry stale: transforms
    /// added or removed elsewhere under the root (soldiers, gibs, bullets) do not touch the
    /// tile. It is kept only to count <see cref="ChurnHits"/>, the recomputes the #1271
    /// whole-root key would have forced. Changes deeper inside a tile are invalidated
    /// explicitly by the code that makes them (<see cref="Invalidate"/>).
    /// </summary>
    internal sealed class TileAabbMemo<TValue>
    {
        private struct Entry
        {
            internal int RootHierarchyCount;
            internal int TileChildCount;
            internal TValue Value;
        }

        private readonly Dictionary<int, Entry> _entries = new Dictionary<int, Entry>();
        private bool _hasRoot;
        private int _rootId;

        /// <summary>Lookups that found no usable entry; each one costs a recompute.</summary>
        internal long Misses { get; private set; }

        /// <summary>Hits whose root hierarchy count differed from the last one seen for the
        /// tile: the recomputes the whole-root key would have forced.</summary>
        internal long ChurnHits { get; private set; }

        internal bool TryGet(int tileId, TileAabbStamp stamp, out TValue value)
        {
            AdoptRoot(stamp.RootId);
            if (_entries.TryGetValue(tileId, out Entry entry) && entry.TileChildCount == stamp.TileChildCount)
            {
                if (entry.RootHierarchyCount != stamp.RootHierarchyCount)
                {
                    // The whole-root key recomputed once per new count, then hit again.
                    ChurnHits++;
                    entry.RootHierarchyCount = stamp.RootHierarchyCount;
                    _entries[tileId] = entry;
                }
                value = entry.Value;
                return true;
            }

            Misses++;
            value = default;
            return false;
        }

        internal void Store(int tileId, TileAabbStamp stamp, TValue value)
        {
            AdoptRoot(stamp.RootId);
            _entries[tileId] = new Entry
            {
                RootHierarchyCount = stamp.RootHierarchyCount,
                TileChildCount = stamp.TileChildCount,
                Value = value,
            };
        }

        internal void Invalidate(int tileId)
        {
            _entries.Remove(tileId);
        }

        /// <summary>Drops every entry and forgets the root. The counters are monotonic and
        /// survive.</summary>
        internal void Clear()
        {
            _entries.Clear();
            _hasRoot = false;
            _rootId = 0;
        }

        private void AdoptRoot(int rootId)
        {
            if (_hasRoot && rootId == _rootId)
                return;
            _entries.Clear();
            _hasRoot = true;
            _rootId = rootId;
        }
    }
}
