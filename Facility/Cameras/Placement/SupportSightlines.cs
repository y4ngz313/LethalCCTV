using System;
using System.Collections;
using System.Collections.Generic;
using DunGen;
using UnityEngine;
using UnityEngine.Rendering;

namespace Y4NGZCompany.Facility.Cameras.Placement
{
    // Snapshot only the support tile's upright visual partitions, once per pose search.
    internal sealed class SupportSightlines
    {
        private readonly List<MeshRenderer> _renderers = new List<MeshRenderer>();
        private readonly List<Panel> _panels = new List<Panel>();
        private readonly HashSet<Renderer> _culled = new HashSet<Renderer>();

        internal IEnumerator Prepare(Tile tile, Func<bool> shouldYield)
        {
            _panels.Clear();
            tile.GetComponentsInChildren(false, _renderers);
            var culler = StartOfRound.Instance?.occlusionCuller;
            _culled.Clear();
            if (culler != null && culler.enabled && culler.tileRenderers != null &&
                culler.tileRenderers.TryGetValue(tile, out var culled) && culled != null)
                _culled.UnionWith(culled);
            int mask = QuadCameraAssignment.GetFacilityCullingMask();
            for (int i = 0; i < _renderers.Count; i++)
            {
                if ((i & 31) == 0 && shouldYield != null && shouldYield()) yield return null;
                MeshRenderer renderer = _renderers[i];
                // The feed restores vanilla room renderers. Other cullers toggle forceRenderingOff.
                if (renderer == null || !renderer.gameObject.activeInHierarchy || (mask & (1 << renderer.gameObject.layer)) == 0 ||
                    (!renderer.enabled && !_culled.Contains(renderer)) ||
                    renderer.shadowCastingMode == ShadowCastingMode.ShadowsOnly ||
                    !renderer.TryGetComponent(out MeshFilter filter)) continue;

                Mesh mesh = filter.sharedMesh;
                if (mesh == null || mesh.subMeshCount != 1 || mesh.vertexCount > 4096 ||
                    mesh.GetTopology(0) != MeshTopology.Triangles || mesh.GetIndexCount(0) > 12288) continue;
                Transform transform = renderer.transform;
                Vector3 size = Vector3.Scale(mesh.bounds.size, transform.lossyScale);
                int thin = Mathf.Abs(size.x) < Mathf.Abs(size.y) ? 0 : 1;
                if (Mathf.Abs(size.z) < Mathf.Abs(size[thin])) thin = 2;
                float a = Mathf.Abs(size[(thin + 1) % 3]), b = Mathf.Abs(size[(thin + 2) % 3]);
                if (Mathf.Abs(size[thin]) > .35f || Mathf.Min(a, b) < .8f || Mathf.Max(a, b) > 12f ||
                    Mathf.Abs(transform.InverseTransformDirection(Vector3.up)[thin]) > .25f ||
                    !Opaque(renderer.sharedMaterial)) continue;

                _panels.Add(new Panel(mesh, renderer.worldToLocalMatrix, thin));
            }
        }

        private static bool Opaque(Material material) =>
            material != null && material.shader != null && material.renderQueue >= 2000 && material.renderQueue < 2450 &&
            !material.GetTag("RenderType", false).StartsWith("Transparent", StringComparison.Ordinal) &&
            !material.IsKeywordEnabled("_ALPHATEST_ON") && !material.IsKeywordEnabled("_SURFACE_TYPE_TRANSPARENT") &&
            (!material.HasProperty("_SurfaceType") || material.GetFloat("_SurfaceType") == 0f) &&
            (!material.HasProperty("_AlphaCutoffEnable") || material.GetFloat("_AlphaCutoffEnable") == 0f) &&
            material.shader.name.IndexOf("Decal", StringComparison.OrdinalIgnoreCase) < 0;

        internal bool Blocked(Vector3 eye, Vector3 target)
        {
            foreach (Panel panel in _panels)
                if (panel.Blocks(eye, target)) return true;
            return false;
        }

        private sealed class Panel
        {
            private readonly Matrix4x4 _local;
            private readonly Bounds _bounds;
            private readonly int _thin;
            private readonly Mesh _mesh;
            private Vector3[] _vertices;
            private int[] _indices;

            internal Panel(Mesh mesh, Matrix4x4 local, int thin)
            {
                _mesh = mesh;
                _bounds = mesh.bounds;
                _local = local;
                _thin = thin;
            }

            internal bool Blocks(Vector3 eye, Vector3 target)
            {
                Vector3 origin = _local.MultiplyPoint3x4(eye);
                Vector3 delta = _local.MultiplyPoint3x4(target) - origin;
                if (!_bounds.IntersectRay(new Ray(origin, delta), out float entry) || entry > delta.magnitude)
                    return false;
                if (!_mesh.isReadable)
                {
                    // Without triangles require a full crossing well inside the panel edges.
                    if (Mathf.Abs(delta[_thin]) < 1e-6f) return false;
                    float t = (_bounds.center[_thin] - origin[_thin]) / delta[_thin];
                    float radius = _bounds.extents[_thin] / Mathf.Abs(delta[_thin]);
                    Bounds inner = _bounds;
                    inner.size *= .8f;
                    Vector3 middle = origin + t * delta;
                    middle[_thin] = inner.center[_thin];
                    return t > radius && t + radius < 1f && inner.Contains(middle);
                }

                // Cache only meshes reached by a body ray. Test both faces and preserve openings.
                _vertices ??= _mesh.vertices;
                _indices ??= _mesh.triangles;
                for (int i = 0; i < _indices.Length; i += 3)
                {
                    Vector3 a = _vertices[_indices[i]];
                    Vector3 edge = _vertices[_indices[i + 1]] - a, other = _vertices[_indices[i + 2]] - a;
                    Vector3 p = Vector3.Cross(delta, other);
                    float det = Vector3.Dot(edge, p);
                    if (Mathf.Abs(det) < 1e-8f) continue;
                    Vector3 offset = origin - a;
                    float u = Vector3.Dot(offset, p) / det;
                    if (u < 0f || u > 1f) continue;
                    Vector3 q = Vector3.Cross(offset, edge);
                    float v = Vector3.Dot(delta, q) / det;
                    float t = Vector3.Dot(other, q) / det;
                    if (v >= 0f && u + v <= 1f && t > 0f && t < 1f) return true;
                }
                return false;
            }
        }
    }
}
