using System;
using System.Collections.Generic;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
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

        // Use the map's order, including when another mod reordered it. A roster can
        // also contain boosters, unoccupied slots and duplicate transforms.
        internal static T Choose<T>(T[] crew, int count, T current, T shared, int step,
            Func<T, bool> inside) where T : class
        {
            if (count == 0) return null;
            int firstInside = -1;
            int sharedIndex = -1;
            for (int i = 0; i < count; i++)
            {
                if (ReferenceEquals(crew[i], current))
                    return crew[(i + count + step) % count];
                if (ReferenceEquals(crew[i], shared)) sharedIndex = i;
                if (firstInside < 0 && inside(crew[i])) firstInside = i;
            }
            int start = sharedIndex >= 0 ? sharedIndex : firstInside >= 0 ? firstInside : 0;
            return crew[(start + count + step) % count];
        }
    }
}
