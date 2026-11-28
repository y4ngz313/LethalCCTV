using System.Collections.Generic;
using DunGen;
using UnityEngine;
using NumericsVector3 = System.Numerics.Vector3;

namespace Y4NGZCompany.Facility.Cameras.Placement
{
    internal static class TileFixtureRendererCache
    {
        private readonly struct Fixture
        {
            internal readonly GameObject Owner;
            internal readonly string Name;
            internal readonly string Token;
            internal readonly FixtureRendererOverlapLogic.Box Box;

            internal Fixture(Renderer renderer, string token, in FixtureRendererOverlapLogic.Box box)
            {
                Owner = renderer.gameObject;
                Name = renderer.name;
                Token = token;
                Box = box;
            }
        }

        private static readonly Dictionary<Tile, List<Fixture>> ByTile = new Dictionary<Tile, List<Fixture>>();
        private static readonly List<Renderer> Renderers = new List<Renderer>();
        private static readonly List<string> Names = new List<string>();
        private static readonly List<Fixture> UncachedFixtures = new List<Fixture>();
        private static int _scopeDepth;
        internal static int FixtureRenderersCached { get; private set; }
        internal static int TilesScanned { get; private set; }

        // Search scope: while at least one scope is open, each tile's fixture list is
        // built once and reused. The outermost BeginScope clears everything and zeroes the
        // counters; the outermost EndScope drops every tile reference (counters stay
        // readable until the next outermost BeginScope). Main thread only. Callers MUST
        // pair EndScope in a finally and MUST NOT hold a scope open across a yield.
        internal static void BeginScope()
        {
            if (_scopeDepth++ != 0) return;
            ClearTiles();
            FixtureRenderersCached = 0;
            TilesScanned = 0;
        }

        internal static void EndScope()
        {
            if (_scopeDepth == 0) return;
            if (--_scopeDepth == 0) ClearTiles();
        }

        private static void ClearTiles()
        {
            ByTile.Clear();
            Renderers.Clear();
            Names.Clear();
            UncachedFixtures.Clear();
        }

        internal static bool TryFindOverlap(Tile tile, Vector3 center, Quaternion rotation, Vector3 halfExtents,
            Collider supportCollider, out string rendererName, out string token)
        {
            rendererName = null;
            token = null;
            if (tile == null) return false;
            List<Fixture> fixtures;
            bool scoped = _scopeDepth > 0;
            if (scoped)
            {
                if (!ByTile.TryGetValue(tile, out fixtures))
                {
                    fixtures = new List<Fixture>();
                    Scan(tile, fixtures);
                    ByTile.Add(tile, fixtures);
                    TilesScanned++;
                    FixtureRenderersCached += fixtures.Count;
                }
            }
            else
            {
                // Support-camera searches also use this gate, but must not retain their tiles.
                fixtures = UncachedFixtures;
            }

            try
            {
                if (!scoped) Scan(tile, fixtures);
                if (fixtures.Count == 0) return false;
                var body = new FixtureRendererOverlapLogic.Box(ToNumerics(center), ToNumerics(halfExtents),
                    ToNumerics(rotation * Vector3.right), ToNumerics(rotation * Vector3.up),
                    ToNumerics(rotation * Vector3.forward));
                GameObject supportOwner = supportCollider != null ? supportCollider.gameObject : null;
                for (int i = 0; i < fixtures.Count; i++)
                {
                    Fixture fixture = fixtures[i];
                    if (fixture.Owner == supportOwner) continue;
                    if (!FixtureRendererOverlapLogic.Overlaps(in body, in fixture.Box)) continue;
                    rendererName = fixture.Name;
                    token = fixture.Token;
                    return true;
                }
                return false;
            }
            finally
            {
                if (!scoped) UncachedFixtures.Clear();
            }
        }

        private static void Scan(Tile tile, List<Fixture> fixtures)
        {
            try
            {
                tile.GetComponentsInChildren(true, Renderers);
                Transform root = tile.transform;
                for (int i = 0; i < Renderers.Count; i++)
                {
                    Renderer renderer = Renderers[i];
                    if (renderer == null || !renderer.gameObject.activeInHierarchy) continue;
                    Mesh mesh;
                    if (renderer is SkinnedMeshRenderer skinned)
                        mesh = skinned.sharedMesh;
                    else if (renderer is MeshRenderer)
                    {
                        MeshFilter filter = renderer.GetComponent<MeshFilter>();
                        mesh = filter != null ? filter.sharedMesh : null;
                    }
                    else continue;
                    if (mesh == null) continue;

                    Transform transform = renderer.transform;
                    Names.Clear();
                    for (Transform node = transform; node != null && node != root && node.GetComponent<Tile>() == null; node = node.parent)
                        Names.Add(node.name);
                    if (!FixtureRendererOverlapLogic.MatchesFixtureToken(Names, out string token)) continue;

                    Bounds bounds = mesh.bounds;
                    Vector3 scale = transform.lossyScale;
                    var extents = new NumericsVector3(bounds.extents.x * Mathf.Abs(scale.x),
                        bounds.extents.y * Mathf.Abs(scale.y), bounds.extents.z * Mathf.Abs(scale.z));
                    if (FixtureRendererOverlapLogic.IsRoomShell(extents)) continue;
                    var box = new FixtureRendererOverlapLogic.Box(
                        ToNumerics(transform.localToWorldMatrix.MultiplyPoint3x4(bounds.center)), extents,
                        ToNumerics(transform.right), ToNumerics(transform.up), ToNumerics(transform.forward));
                    fixtures.Add(new Fixture(renderer, token, in box));
                }
            }
            finally
            {
                Renderers.Clear();
                Names.Clear();
            }
        }

        private static NumericsVector3 ToNumerics(Vector3 value) => new NumericsVector3(value.x, value.y, value.z);
    }
}
