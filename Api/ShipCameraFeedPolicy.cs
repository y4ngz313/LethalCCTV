using System;

namespace LethalCCTV.Api
{
    /// <summary>One action <see cref="ShipCameraFeeds"/> takes on the station order or the security registry.</summary>
    internal enum ShipCameraFeedStep
    {
        None,
        /// <summary><c>QuadCameraAssignment.RegisterSupplementaryCamera</c>: the feed joins the station's page order.</summary>
        RegisterFeed,
        /// <summary><c>CctvSecurityCameraRegistry.RegisterSupplementaryCamera</c>, excluded from the hostile rotation.</summary>
        RegisterDetection,
        /// <summary><c>QuadCameraAssignment.RemoveCamera</c>: the station rebinds away from the feed.</summary>
        RemoveFeed,
        /// <summary><c>CctvSecurityCameraRegistry.UnregisterCamera</c>.</summary>
        RemoveDetection,
        /// <summary>The holder GameObject LethalCCTV created under the caller's camera root.</summary>
        DestroyHolder,
    }

    internal readonly struct ShipCameraFeedState
    {
        /// <summary>The CCTV Terminal is bought.</summary>
        internal readonly bool Purchased;
        /// <summary>A base station assignment exists, a prepared order waits for its Assign, or the cameras-ready
        /// follow-ups that build both are running.</summary>
        internal readonly bool StationRound;
        /// <summary>The support-camera injection gate: no camera pass running and this round's registry rebuilt.</summary>
        internal readonly bool GateOpen;
        /// <summary>The page order, its supplementary list or its pending queue holds the feed.</summary>
        internal readonly bool InAssignment;
        /// <summary>The security registry holds the feed.</summary>
        internal readonly bool InRegistry;

        internal ShipCameraFeedState(bool purchased, bool stationRound, bool gateOpen, bool inAssignment, bool inRegistry)
        {
            Purchased = purchased;
            StationRound = stationRound;
            GateOpen = gateOpen;
            InAssignment = inAssignment;
            InRegistry = inRegistry;
        }
    }

    /// <summary>An ordered plan of at most three steps; a value type so the per-frame ensure allocates nothing.</summary>
    internal readonly struct ShipCameraFeedSteps
    {
        private readonly ShipCameraFeedStep _first;
        private readonly ShipCameraFeedStep _second;
        private readonly ShipCameraFeedStep _third;
        internal readonly int Count;

        private ShipCameraFeedSteps(ShipCameraFeedStep first, ShipCameraFeedStep second, ShipCameraFeedStep third, int count)
        {
            _first = first;
            _second = second;
            _third = third;
            Count = count;
        }

        internal ShipCameraFeedStep this[int index]
        {
            get
            {
                if (index < 0 || index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
                return index == 0 ? _first : index == 1 ? _second : _third;
            }
        }

        internal ShipCameraFeedSteps Then(ShipCameraFeedStep step)
        {
            switch (Count)
            {
                case 0: return new ShipCameraFeedSteps(step, ShipCameraFeedStep.None, ShipCameraFeedStep.None, 1);
                case 1: return new ShipCameraFeedSteps(_first, step, ShipCameraFeedStep.None, 2);
                case 2: return new ShipCameraFeedSteps(_first, _second, step, 3);
                default: throw new InvalidOperationException("A ship feed plan holds at most three steps.");
            }
        }
    }

    /// <summary>
    /// The Unity-free decisions behind <see cref="ShipCameraFeeds"/>: when a ship hull feed may join
    /// the station and the security registry, the order it leaves them in, its camera index and caption location.
    /// </summary>
    internal static class ShipCameraFeedPolicy
    {
        // Camera index audit. CCTVCamera.CameraIndex is read by: the page order's identity
        // tie-break (QuadCameraAssignment.CompareCameraIdentity); the security registry's duplicate
        // check and its rebuild's previous-state match (CctvSecurityCameraRegistry.RegisterSupplementaryCamera,
        // FindPreviousState); the rotation score (CctvSecurityDirector.ScoreForRotation); the replicated
        // shutdown/break sets and their break request (CctvCameraShutdownSync); the companion camera ids
        // (CctvSupportApi.GetCameraIds/GetCameraLabel/TryDisableCamera); the device-command and squad-ping
        // requests the host resolves against its own assigned cameras (CctvDeviceCommands, CctvSquadPing);
        // the marker message (CCTVMarkerManager, carried, not read back); the breakable map
        // (CctvBreakableCamera, never attached to a ship feed); the spotting HUD slots (CctvSpottingAlertHud,
        // whose free-slot sentinel is int.MinValue); the radar short labels, which fall back to the list
        // position for a negative index (RadarOverlay.DrawCameraDots, VanillaRadarFeed.FormatCameraShortLabel);
        // and the "next index = max + 1" scan of the support injector.
        // Dungeon cameras take 0..N-1 in spawn order and support cameras max + 1, so every one of
        // them is >= 0 and none is saved or synced outside the round. Ship feeds therefore take a reserved
        // negative range that no other camera can reach and that leaves every max + 1 scan unchanged, and
        // the index is a pure function of the mount label, so every peer that registers the same labels
        // agrees on it (the index-keyed shutdown sync, device commands and squad pings depend on that).
        internal const int ReservedIndexCeiling = -1000000;
        internal const int ReservedIndexSpan = 1000000000;
        internal const int ReservedIndexFloor = ReservedIndexCeiling - ReservedIndexSpan + 1;

        /// <summary>
        /// Caption suffix for a facility-kind feed. Hull and exterior-entrance cameras look outside; a dynamic
        /// (drone) feed has no fixed tile, so it reads INTERIOR only once the tile culler has resolved its tile
        /// and shows no suffix until then.
        /// </summary>
        internal static string CaptionLocationSuffix(bool hullOrExterior, bool dynamicFeed, bool dynamicTileKnown)
        {
            if (hullOrExterior) return " / EXTERIOR";
            if (dynamicFeed) return dynamicTileKnown ? " / INTERIOR" : string.Empty;
            return " / INTERIOR";
        }

        /// <summary>Whether the station can take a ship feed at all; the per-frame ensure checks this before
        /// it pays for the membership scans <see cref="Attach"/> needs.</summary>
        internal static bool CanAttach(bool purchased, bool stationRound, bool gateOpen)
        {
            // Unpurchased: RegisterSupplementaryCamera destroys the camera it is handed.
            // No station round (ship phase, orbit, the Company): nothing to page into; the next
            // cameras-ready follow-up opens one. Gate closed: the registry rebuild that opens it
            // would drop a detection registration made now.
            return purchased && stationRound && gateOpen;
        }

        internal static ShipCameraFeedSteps Attach(in ShipCameraFeedState state)
        {
            ShipCameraFeedSteps steps = default;
            if (!CanAttach(state.Purchased, state.StationRound, state.GateOpen))
                return steps;

            // Feed first, then detection: the order InteriorSupportCameraInjector registers its holders in.
            if (!state.InAssignment)
                steps = steps.Then(ShipCameraFeedStep.RegisterFeed);
            if (!state.InRegistry)
                steps = steps.Then(ShipCameraFeedStep.RegisterDetection);
            return steps;
        }

        internal static ShipCameraFeedSteps Detach(bool inAssignment, bool inRegistry, bool holderAlive)
        {
            // The station rebinds away from the feed before its registry entry goes, and both before the
            // holder is destroyed. A step for a list that does not hold the feed is skipped: removing an
            // assigned camera re-orders every page.
            ShipCameraFeedSteps steps = default;
            if (inAssignment)
                steps = steps.Then(ShipCameraFeedStep.RemoveFeed);
            if (inRegistry)
                steps = steps.Then(ShipCameraFeedStep.RemoveDetection);
            if (holderAlive)
                steps = steps.Then(ShipCameraFeedStep.DestroyHolder);
            return steps;
        }

        /// <summary>
        /// The feed's camera index: an FNV-1a hash of <paramref name="label"/> folded into the reserved range.
        /// When <paramref name="inUse"/> reports a live feed already holds it (two roots with one label), it steps
        /// down through the range, wrapping at the floor; peers agree on a probed index only when they
        /// register in the same order, so labels should be unique.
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

            int index = ReservedIndexCeiling - (int)(hash % (uint)ReservedIndexSpan);
            if (inUse == null)
                return index;

            for (int probes = 0; probes < ReservedIndexSpan && inUse(index); probes++)
                index = index == ReservedIndexFloor ? ReservedIndexCeiling : index - 1;
            return index;
        }
    }
}
