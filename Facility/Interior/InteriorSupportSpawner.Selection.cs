using System;
using System.Collections.Generic;
using System.Linq;
using DunGen;
using DunGen.Graph;
using Y4NGZCompany.Facility.Interior.Placement;
using Y4NGZCompany.Facility.Interior.Placement.Authored;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
namespace Y4NGZCompany.Facility.Interior
{
    internal static partial class InteriorSupportSpawner
    {
        private static int BuildSelectionSeed(string salt)
        {
            unchecked
            {
                int seed = StartOfRound.Instance != null ? StartOfRound.Instance.randomMapSeed : Environment.TickCount;
                SelectableLevel level = StartOfRound.Instance?.currentLevel ?? RoundManager.Instance?.currentLevel;
                seed = (seed * 397) ^ StableHash(salt);
                seed = (seed * 397) ^ (level != null ? level.levelID : 0);
                seed = (seed * 397) ^ StableHash(level != null ? level.PlanetName : string.Empty);
                seed = (seed * 397) ^ StableHash(ResolveCurrentDungeonFlowName());
                return seed;
            }
        }

        private static string ResolveCurrentDungeonFlowName()
        {
            DungeonFlow flow = RoundManager.Instance?.dungeonGenerator?.Generator?.DungeonFlow;
            return flow != null && !string.IsNullOrWhiteSpace(flow.name) ? flow.name : "unknown-flow";
        }

        private static int StableHash(string value)
        {
            unchecked
            {
                int hash = (int)2166136261;
                if (!string.IsNullOrEmpty(value))
                {
                    for (int i = 0; i < value.Length; i++)
                        hash = (hash ^ value[i]) * 16777619;
                }
                return hash;
            }
        }

        private static void Shuffle<T>(IList<T> values, System.Random rng)
        {
            if (values == null || rng == null)
                return;

            for (int i = values.Count - 1; i > 0; i--)
            {
                int j = rng.Next(i + 1);
                T tmp = values[i];
                values[i] = values[j];
                values[j] = tmp;
            }
        }

        private static int CompareAuthoredPoseForDisplay(AuthoredInteriorPlacementPose a, AuthoredInteriorPlacementPose b)
        {
            int id = string.Compare(a.Record?.objectId ?? string.Empty, b.Record?.objectId ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            if (id != 0)
                return id;

            int tile = string.Compare(a.Tile?.name ?? string.Empty, b.Tile?.name ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            if (tile != 0)
                return tile;

            return a.WorldPosition.sqrMagnitude.CompareTo(b.WorldPosition.sqrMagnitude);
        }

        private static Tile FindCurrentDungeonTileByName(string expectedName)
        {
            Dungeon dungeon = RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
            if (dungeon?.AllTiles == null || dungeon.AllTiles.Count == 0) return null;
            string expected = NormalizeTileName(expectedName);
            for (int i = 0; i < dungeon.AllTiles.Count; i++)
            {
                Tile tile = dungeon.AllTiles[i];
                if (tile == null) continue;
                if (NormalizeTileName(tile.name) == expected)
                    return tile;
            }
            return null;
        }

        private static Tile FindCurrentDungeonTileContainingPosition(Vector3 position)
        {
            Dungeon dungeon = RoundManager.Instance?.dungeonGenerator?.Generator?.CurrentDungeon;
            if (dungeon?.AllTiles == null || dungeon.AllTiles.Count == 0) return null;

            for (int i = 0; i < dungeon.AllTiles.Count; i++)
            {
                Tile tile = dungeon.AllTiles[i];
                if (tile == null) continue;

                Bounds bounds = tile.Bounds;
                bounds.Expand(new Vector3(0.5f, 8f, 0.5f));
                if (bounds.Contains(position))
                    return tile;
            }

            return null;
        }

        private static string NormalizeTileName(string name)
        {
            if (string.IsNullOrEmpty(name)) return string.Empty;
            return new string(name.Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        }

        private static string FormatTileName(Tile tile)
        {
            return tile != null && !string.IsNullOrEmpty(tile.name) ? tile.name : "missing";
        }

        private static bool ValidateAuthoredPlacementPose(
            InteriorPlacementRequest request,
            Tile tile,
            Vector3 position,
            Quaternion rotation,
            string label,
            string source,
            float score,
            out PlacementPose pose,
            out PlayerRouteResult route,
            AuthoredInteriorPlacementRecord reportRecord = null)
        {
            pose = default;
            if (!PlacementValidator.ValidateAuthoredRelaxed(
                    request,
                    tile,
                    position,
                    rotation,
                    out Vector3 snappedPosition,
                    out PlacementValidationResult validation,
                    out route))
            {
                IReadOnlyList<string> reasons = validation.Reasons;
                AuthoredPlacementRoundReport.RecordValidationFailed(reportRecord, reasons);
                string kind = reportRecord?.objectKind ?? request?.Role.ToString() ?? "<unknown>";
                string id = reportRecord?.objectId ?? "<legacy-or-unreported>";
                string tileName = tile != null ? tile.name : "<null>";
                CctvModuleConfig.Log?.LogWarning(
                    $"[Y4NGZ.AuthoredPlacement] AUTHORED_RELAXED_REJECT profile=relaxed kind='{kind}' id='{id}' label='{label}' source='{source ?? "<unknown>"}' tile='{tileName}' " +
                    $"Skipped authored placement pos=({position.x:F2},{position.y:F2},{position.z:F2}) yaw={rotation.eulerAngles.y:F1} reasons={InteriorProbeExporter.FormatReasons(reasons)}");
                return false;
            }

            Vector3 forward = ResolveLogicalForward(rotation, request.Footprint);
            Vector3 interactionPoint = snappedPosition
                + forward * Mathf.Max(0.65f, request.Footprint.FrontClearance * 0.55f)
                + Vector3.up * request.Footprint.InteractionHeight;
            Vector3 wallNormal = forward;
            List<Vector3> entrances = InteriorAnchorService.GetInteriorEntrancePositions();
            float path = InteriorAnchorService.EstimateNearestPathDistance(entrances, snappedPosition);
            pose = new PlacementPose(
                snappedPosition,
                rotation,
                wallNormal,
                interactionPoint,
                tile,
                string.IsNullOrWhiteSpace(source) ? "authored" : source,
                score,
                path,
                forward);
            return true;
        }

        private static Vector3 ResolveLogicalForward(Quaternion rotation, FixtureFootprint footprint)
        {
            Vector3 forward = rotation * footprint.LocalFront;
            forward.y = 0f;
            if (forward.sqrMagnitude >= 1e-6f)
                return forward.normalized;

            Vector3 fallback = rotation * Vector3.forward;
            fallback.y = 0f;
            if (fallback.sqrMagnitude >= 1e-6f)
                return fallback.normalized;

            return Vector3.forward;
        }

        internal static int BuildSecurityLotterySeed()
        {
            return BuildSelectionSeed("security-lottery");
        }
    }
}
