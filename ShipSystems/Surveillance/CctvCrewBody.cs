using System;
using UnityEngine;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    // Body points belong to the third-person rig. The operator camera, held
    // items, effects and first-person arms can all move independently of it.
    internal readonly struct CctvCrewBody
    {
        internal readonly Vector3 Feet, Waist, Chest, Helmet;
        internal readonly Vector3 Left, Right;

        internal CctvCrewBody(Vector3 feet, Vector3 waist, Vector3 chest, Vector3 helmet, Vector3 shoulder)
        {
            Feet = feet;
            Waist = waist;
            Chest = chest;
            Helmet = helmet;
            Left = chest - shoulder;
            Right = chest + shoulder;
        }

        internal bool MovedFrom(CctvCrewBody other) =>
            (Helmet - other.Helmet).sqrMagnitude > 0.0001f || (Waist - other.Waist).sqrMagnitude > 0.0001f ||
            (Left - other.Left).sqrMagnitude > 0.0001f || (Right - other.Right).sqrMagnitude > 0.0001f;

        // Prefer a readable torso, then a partially exposed torso or helmet.
        // Never infer an unobstructed body from a ray to empty box corners.
        internal static float Score(float chest, float waist, float helmet, float left, float right)
        {
            float best = Math.Max(Math.Max(chest, waist), Math.Max(helmet, Math.Max(left, right)));
            if (best < 0f) return -1f;
            float coverage = (chest >= 0f ? 0.32f : 0f) + (waist >= 0f ? 0.22f : 0f) +
                (helmet >= 0f ? 0.20f : 0f) + (left >= 0f ? 0.13f : 0f) + (right >= 0f ? 0.13f : 0f);
            return best * coverage;
        }
    }
}
