using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Facility.Stash
{
    /// <summary>
    /// Minimal client-side item port for <see cref="LockerLootClientSyncTable"/> so the exact
    /// immediate, deferred-spawn, duplicate-tombstone, ship-carry guard, and round-reset logic
    /// runs identically in Unity and in unit tests (#2226 W2-S3 B2).
    /// </summary>
    internal interface ILockerLootClientTarget
    {
        int ScrapValue { get; }
        bool IsInFactory { get; set; }
        bool CanApplyPlacementState { get; }
        void SetScrapValue(int value);
    }

    /// <summary>
    /// Pure, UnityEngine-free client reconciler for Storage Locker loot <c>scrapValue</c> and
    /// <c>isInFactory</c> replication (#2226 W2-S3 B2). Handles immediate resolution, deferred
    /// <c>NetworkObject</c> spawn arrival across subsequent ticks, late-joiner replay without
    /// clobbering items already carried to the ship/elevator, revision tombstones against
    /// duplicate/out-of-order RPCs, and clean round-reset teardown — without ever calling
    /// <c>RoundManager.SyncScrapValuesClientRpc</c> or overwriting <c>totalScrapValueInLevel</c>.
    /// Each item's value is added to that total once, when its message arrives: the host adds it just before
    /// it sends the message, so the game's own total sync falls on the same side of both additions.
    /// </summary>
    internal sealed class LockerLootClientSyncTable
    {
        private struct Entry
        {
            public ulong Revision;
            public int ScrapValue;
            public bool IsInFactory;
            public bool Applied;
        }

        private readonly Dictionary<ulong, Entry> _entries = new Dictionary<ulong, Entry>();
        private readonly List<ulong> _pendingIds = new List<ulong>();

        internal bool HasPending => _pendingIds.Count > 0;
        internal int PendingCount => _pendingIds.Count;
        internal int TrackedCount => _entries.Count;

        internal bool Receive<TTarget>(
            ulong networkObjectId,
            ulong revision,
            int scrapValue,
            bool isInFactory,
            Func<ulong, TTarget> tryResolveTarget,
            Action<int> addToLevelTotal)
            where TTarget : class, ILockerLootClientTarget
        {
            if (revision == 0UL)
                return false;

            if (_entries.TryGetValue(networkObjectId, out Entry existing) && existing.Revision >= revision)
                return existing.Applied;

            var entry = new Entry
            {
                Revision = revision,
                ScrapValue = scrapValue < 0 ? 0 : scrapValue,
                IsInFactory = isInFactory,
                Applied = false,
            };
            addToLevelTotal(entry.ScrapValue);

            TTarget target = tryResolveTarget?.Invoke(networkObjectId);
            if (target != null)
            {
                ApplyToTarget(target, entry.ScrapValue, entry.IsInFactory);
                entry.Applied = true;
                _entries[networkObjectId] = entry;
                _pendingIds.Remove(networkObjectId);
                return true;
            }

            _entries[networkObjectId] = entry;
            if (!_pendingIds.Contains(networkObjectId))
                _pendingIds.Add(networkObjectId);
            return false;
        }

        internal int TickPending<TTarget>(Func<ulong, TTarget> tryResolveTarget)
            where TTarget : class, ILockerLootClientTarget
        {
            if (_pendingIds.Count == 0 || tryResolveTarget == null)
                return 0;

            int resolved = 0;
            for (int i = _pendingIds.Count - 1; i >= 0; i--)
            {
                ulong id = _pendingIds[i];
                if (!_entries.TryGetValue(id, out Entry entry) || entry.Applied)
                {
                    _pendingIds.RemoveAt(i);
                    continue;
                }

                TTarget target = tryResolveTarget(id);
                if (target == null)
                    continue;

                ApplyToTarget(target, entry.ScrapValue, entry.IsInFactory);
                entry.Applied = true;
                _entries[id] = entry;
                _pendingIds.RemoveAt(i);
                resolved++;
            }

            return resolved;
        }

        internal void Reset()
        {
            _entries.Clear();
            _pendingIds.Clear();
        }

        private static void ApplyToTarget(ILockerLootClientTarget target, int scrapValue, bool isInFactory)
        {
            if (target.CanApplyPlacementState)
                target.IsInFactory = isInFactory;

            if (scrapValue > 0 && target.ScrapValue != scrapValue)
                target.SetScrapValue(scrapValue);
        }
    }
}
