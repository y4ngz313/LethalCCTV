using System.Collections.Generic;
using DunGen;
using UnityEngine;

namespace Y4NGZCompany.Facility.Cameras.Placement
{
    // The room an entrance pad stands in: of the tiles whose bounds contain it, the one with the
    // nearest centre, the earlier tile on a tie. The nearest centre alone is not enough: the
    // factory's start room is 65 m tall, so a neighbour's centre is closer to its door.
    internal static class EntrancePadRoom
    {
        internal static Tile Find(IReadOnlyList<Tile> tiles, Vector3 pad, out int index)
        {
            Tile found = null;
            index = -1;
            float nearest = float.PositiveInfinity;
            for (int i = 0; i < tiles.Count; i++)
            {
                Tile tile = tiles[i];
                if (tile == null || tile.Placement == null || !tile.Placement.Bounds.Contains(pad)) continue;
                float distance = (tile.Placement.Bounds.center - pad).sqrMagnitude;
                if (distance >= nearest) continue;
                nearest = distance;
                found = tile;
                index = i;
            }
            return found;
        }
    }
}
