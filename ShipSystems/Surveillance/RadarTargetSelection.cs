using System;
using System.Collections.Generic;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal enum RadarSelectionOrigin
    {
        Local,
        Radar
    }

    internal enum RadarObservation
    {
        Unchanged,
        LocalAcknowledgement,
        ExternalSelection
    }

    // Unity-free rules shared by the live adapter and the behavioral regression fixture.
    internal static class RadarTargetSelection
    {
        internal static bool IsAcceptedPlayer(bool controlled, bool dead, bool redirected)
        {
            return controlled || dead || redirected;
        }

        internal static bool IsConnectedPlayer<T>(
            IReadOnlyList<T> players, Dictionary<ulong, int> clients, T player) where T : class
        {
            if (players == null || clients == null || player == null)
                return false;
            for (int slot = 0; slot < players.Count; slot++)
            {
                if (ReferenceEquals(players[slot], player))
                    return clients.ContainsValue(slot);
            }
            return false;
        }

        internal static int FindIdentityIndex<T>(
            IReadOnlyList<T> entries, object identity, Func<T, object> getIdentity, int cachedIndex)
        {
            if (entries == null || identity == null)
                return -1;
            if (cachedIndex >= 0 && cachedIndex < entries.Count
                && ReferenceEquals(getIdentity(entries[cachedIndex]), identity))
                return cachedIndex;

            for (int index = 0; index < entries.Count; index++)
            {
                if (ReferenceEquals(getIdentity(entries[index]), identity))
                    return index;
            }
            return -1;
        }

        internal static bool ShouldApplyIncoming(
            RadarObservation observation, bool localOperator, bool bodycamActive, bool feedAvailable)
        {
            return observation == RadarObservation.ExternalSelection
                && localOperator && bodycamActive && feedAvailable;
        }
    }

    // Local assignment is not completion: vanilla's later ClientRpc can cancel another
    // in-flight coroutine. Serialize local requests until the matching delivery arrives.
    // A different delivered index/reference immediately abandons the queued local choice.
    internal sealed class RadarTargetObservation<T> where T : class
    {
        private T _observed;
        private T _acknowledgedPlayer;
        private T _externalPlayer;
        private int _pendingIndex = -1;
        private bool _deliveryAcknowledged;
        private bool _hasExternalDelivery;
        internal T PendingPlayer { get; private set; }
        internal T DesiredPlayer { get; private set; }

        internal void Reset(T observed = null)
        {
            _observed = observed;
            _acknowledgedPlayer = null;
            _externalPlayer = null;
            _hasExternalDelivery = false;
            _pendingIndex = -1;
            _deliveryAcknowledged = false;
            PendingPlayer = null;
            DesiredPlayer = null;
        }

        internal void StopFollowing(T observed)
        {
            // UI intent ends here, but vanilla's send/receive coroutine can survive the
            // feed or chair transition. Preserve its pending/delivered transport state.
            _observed = observed;
            DesiredPlayer = null;
        }

        internal bool Request(
            T player, T observed, int targetIndex, int currentIndex,
            bool localOperator, RadarSelectionOrigin origin)
        {
            if (!localOperator || origin != RadarSelectionOrigin.Local || player == null || targetIndex < 0)
                return false;

            _observed = observed;
            DesiredPlayer = player;
            if (PendingPlayer != null)
                return false;

            bool incomingWillChangeTarget = _hasExternalDelivery && !ReferenceEquals(player, _externalPlayer);
            _externalPlayer = null;
            _hasExternalDelivery = false;
            _deliveryAcknowledged = false;
            if (targetIndex == currentIndex && !incomingWillChangeTarget)
                return false;

            PendingPlayer = player;
            _pendingIndex = targetIndex;
            return true;
        }

        internal void Delivered(int targetIndex, T player)
        {
            bool ownEcho = PendingPlayer != null && targetIndex == _pendingIndex
                && ReferenceEquals(player, PendingPlayer);
            _acknowledgedPlayer = ownEcho ? player : null;
            _deliveryAcknowledged = ownEcho;
            _externalPlayer = ownEcho ? null : player;
            _hasExternalDelivery = !ownEcho;
            PendingPlayer = null;
            _pendingIndex = -1;
            if (!ownEcho)
                DesiredPlayer = null;
        }

        internal T GetDeferredPlayer(T current)
        {
            if (!_deliveryAcknowledged)
                return null;
            _deliveryAcknowledged = false;
            return !ReferenceEquals(DesiredPlayer, current) ? DesiredPlayer : null;
        }

        internal RadarObservation Observe(T player)
        {
            if (_hasExternalDelivery)
            {
                if (!ReferenceEquals(player, _externalPlayer))
                    return RadarObservation.Unchanged;

                // A delivered external choice can cancel our local coroutine while leaving
                // the current reference unchanged. Reflect that real event exactly once.
                Reset(player);
                return RadarObservation.ExternalSelection;
            }

            if (ReferenceEquals(player, _observed))
                return RadarObservation.Unchanged;

            _observed = player;
            if ((PendingPlayer != null && ReferenceEquals(player, PendingPlayer))
                || (_acknowledgedPlayer != null && ReferenceEquals(player, _acknowledgedPlayer)))
            {
                _acknowledgedPlayer = null;
                return RadarObservation.LocalAcknowledgement;
            }

            Reset(player);
            return RadarObservation.ExternalSelection;
        }
    }
}
