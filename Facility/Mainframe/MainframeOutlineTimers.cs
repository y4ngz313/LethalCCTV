using System;
using System.Collections.Generic;

namespace Y4NGZCompany.Facility.Mainframe
{
    /// <summary>
    /// Pure, UnityEngine-free dual outline timer tracker (#2226 D5) separating the 5s SCRAP SCAN
    /// root list from the 15s OPEN STORAGE LOCKERS unlock root list so running SCRAP SCAN (or expiry
    /// of an earlier SCRAP SCAN) never cancels, overwrites, or drops the gameplay-camera hold of an
    /// active 15s Green Storage Locker unlock outline, while round reset tears down both cleanly.
    ///
    /// Both <see cref="PulseScan"/> and <see cref="PulseLockers"/> clear their own previous root
    /// requests BEFORE invoking <c>showRoot</c> on the replacement candidates so a repeated pulse
    /// containing overlapping roots renews their outlines instead of clearing the newly refreshed requests.
    /// </summary>
    internal sealed class MainframeOutlineTimerTracker<TRoot> where TRoot : class
    {
        internal const float ScrapScanSeconds = 5f;
        internal const float LockerUnlockSeconds = 15f;

        private readonly List<TRoot> _scanRoots = new List<TRoot>(64);
        private readonly List<TRoot> _lockerRoots = new List<TRoot>(8);

        internal IReadOnlyList<TRoot> ScanRoots => _scanRoots;
        internal IReadOnlyList<TRoot> LockerRoots => _lockerRoots;
        internal float ScanEndsAt { get; private set; }
        internal float LockerEndsAt { get; private set; }

        internal bool HasActiveOutlines => _scanRoots.Count > 0 || _lockerRoots.Count > 0;

        internal void PulseScan(
            IEnumerable<TRoot> candidates,
            float now,
            Func<TRoot, bool> showRoot,
            Action<TRoot> clearRoot)
        {
            ReplaceChannel(_scanRoots, candidates, showRoot, clearRoot);
            ScanEndsAt = _scanRoots.Count > 0 ? now + ScrapScanSeconds : 0f;
        }

        internal void PulseLockers(
            IEnumerable<TRoot> candidates,
            float now,
            Func<TRoot, bool> showRoot,
            Action<TRoot> clearRoot)
        {
            ReplaceChannel(_lockerRoots, candidates, showRoot, clearRoot);
            LockerEndsAt = _lockerRoots.Count > 0 ? now + LockerUnlockSeconds : 0f;
        }

        /// <summary>
        /// Advances both timers independently and returns true while the local gameplay camera's
        /// shared squad-ping outline effect must remain armed (<see cref="HasActiveOutlines"/>).
        /// </summary>
        internal bool Tick(float now, Action<TRoot> clearRoot)
        {
            if (_scanRoots.Count > 0 && now >= ScanEndsAt)
            {
                ClearList(_scanRoots, clearRoot);
                ScanEndsAt = 0f;
            }

            if (_lockerRoots.Count > 0 && now >= LockerEndsAt)
            {
                ClearList(_lockerRoots, clearRoot);
                LockerEndsAt = 0f;
            }

            return HasActiveOutlines;
        }

        internal void ClearAll(Action<TRoot> clearRoot)
        {
            ClearList(_scanRoots, clearRoot);
            ClearList(_lockerRoots, clearRoot);
            ScanEndsAt = 0f;
            LockerEndsAt = 0f;
        }

        private static void ReplaceChannel(
            List<TRoot> channelRoots,
            IEnumerable<TRoot> candidates,
            Func<TRoot, bool> showRoot,
            Action<TRoot> clearRoot)
        {
            // Clear every previous request on this channel FIRST, before showing replacements,
            // so overlapping roots present in back-to-back pulses end in the active shown state.
            ClearList(channelRoots, clearRoot);
            if (candidates == null)
                return;

            foreach (TRoot candidate in candidates)
            {
                if (candidate == null || channelRoots.Contains(candidate))
                    continue;
                if (showRoot == null || showRoot(candidate))
                    channelRoots.Add(candidate);
            }
        }

        private static void ClearList(List<TRoot> list, Action<TRoot> clearRoot)
        {
            if (clearRoot != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    TRoot item = list[i];
                    if (item != null)
                        clearRoot(item);
                }
            }

            list.Clear();
        }
    }
}
