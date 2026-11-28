using System;
using System.Collections.Generic;
using System.Numerics;

namespace Y4NGZCompany.Facility.Cameras.Placement
{
    internal static class FixtureRendererOverlapLogic
    {
        internal readonly struct Box
        {
            internal readonly Vector3 Center;
            internal readonly Vector3 HalfExtents;
            internal readonly Vector3 AxisX;
            internal readonly Vector3 AxisY;
            internal readonly Vector3 AxisZ;

            // Axes are unit-length world directions; extents include the mesh scale.
            internal Box(Vector3 center, Vector3 halfExtents, Vector3 axisX, Vector3 axisY, Vector3 axisZ)
            {
                Center = center;
                HalfExtents = halfExtents;
                AxisX = axisX;
                AxisY = axisY;
                AxisZ = axisZ;
            }
        }

        internal static bool MatchesFixtureToken(IReadOnlyList<string> namesFromLeafToRoot, out string token)
        {
            token = null;
            if (namesFromLeafToRoot == null) return false;
            for (int i = 0; i < namesFromLeafToRoot.Count; i++)
            {
                string name = namesFromLeafToRoot[i];
                token = StructuralPatchLogic.FixtureToken(name);
                if (token != null) return true;
                if (!string.IsNullOrEmpty(name) && name.IndexOf("cable", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    token = "cable";
                    return true;
                }
            }
            return false;
        }

        internal static bool IsRoomShell(Vector3 extents)
            => extents.X >= 2f && extents.Y >= 2f && extents.Z >= 2f;

        // The same 15-axis SAT as FixtureReservationRegistry, without Unity or heap scratch.
        internal static bool Overlaps(in Box a, in Box b)
        {
            ReadOnlySpan<Vector3> axesA = stackalloc Vector3[] { a.AxisX, a.AxisY, a.AxisZ };
            ReadOnlySpan<Vector3> axesB = stackalloc Vector3[] { b.AxisX, b.AxisY, b.AxisZ };
            ReadOnlySpan<float> extentsA = stackalloc float[] { a.HalfExtents.X, a.HalfExtents.Y, a.HalfExtents.Z };
            ReadOnlySpan<float> extentsB = stackalloc float[] { b.HalfExtents.X, b.HalfExtents.Y, b.HalfExtents.Z };
            Span<float> rotation = stackalloc float[9];
            Span<float> absoluteRotation = stackalloc float[9];
            const float parallelAxisEpsilon = 1e-6f;
            for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
            {
                int index = i * 3 + j;
                rotation[index] = Vector3.Dot(axesA[i], axesB[j]);
                absoluteRotation[index] = Math.Abs(rotation[index]) + parallelAxisEpsilon;
            }

            Vector3 delta = b.Center - a.Center;
            ReadOnlySpan<float> translation = stackalloc float[]
            {
                Vector3.Dot(delta, axesA[0]), Vector3.Dot(delta, axesA[1]), Vector3.Dot(delta, axesA[2])
            };
            for (int i = 0; i < 3; i++)
            {
                int row = i * 3;
                float radiusB = extentsB[0] * absoluteRotation[row]
                              + extentsB[1] * absoluteRotation[row + 1]
                              + extentsB[2] * absoluteRotation[row + 2];
                if (Math.Abs(translation[i]) > extentsA[i] + radiusB) return false;
            }
            for (int j = 0; j < 3; j++)
            {
                float distance = Math.Abs(translation[0] * rotation[j]
                                       + translation[1] * rotation[3 + j]
                                       + translation[2] * rotation[6 + j]);
                float radiusA = extentsA[0] * absoluteRotation[j]
                              + extentsA[1] * absoluteRotation[3 + j]
                              + extentsA[2] * absoluteRotation[6 + j];
                if (distance > radiusA + extentsB[j]) return false;
            }
            for (int i = 0; i < 3; i++)
            {
                int i1 = (i + 1) % 3;
                int i2 = (i + 2) % 3;
                for (int j = 0; j < 3; j++)
                {
                    int j1 = (j + 1) % 3;
                    int j2 = (j + 2) % 3;
                    float distance = Math.Abs(translation[i2] * rotation[i1 * 3 + j]
                                           - translation[i1] * rotation[i2 * 3 + j]);
                    float radiusA = extentsA[i1] * absoluteRotation[i2 * 3 + j]
                                  + extentsA[i2] * absoluteRotation[i1 * 3 + j];
                    float radiusB = extentsB[j1] * absoluteRotation[i * 3 + j2]
                                  + extentsB[j2] * absoluteRotation[i * 3 + j1];
                    if (distance > radiusA + radiusB) return false;
                }
            }
            return true;
        }
    }
}
