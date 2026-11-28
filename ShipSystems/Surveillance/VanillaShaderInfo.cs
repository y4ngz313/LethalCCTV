using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Probe. Reads the vanilla on-wall monitor's material at first construction
    /// time and caches the shader + texture-property name to use when cloning for our Quad
    /// MeshRenderers (HDRP/Unlit mesh display);
    /// this class knows what to bind on the clone.
    /// </summary>
    internal static class VanillaShaderInfo
    {
        internal static bool ProbeSucceeded { get; private set; }
        internal static Material SourceMaterial { get; private set; }
        internal static string ShaderName { get; private set; }
        internal static string MainTexturePropertyName { get; private set; }

        private static bool _probed;

        /// <summary>True once <see cref="EnsureProbed"/> has run, so the bootstrap stages the
        /// probe on its own frame only the first time.</summary>
        internal static bool Probed => _probed;

        internal static void EnsureProbed()
        {
            if (_probed) return;
            _probed = true;

            Material vanillaMat = TryResolveVanillaScreenMaterial();
            if (vanillaMat == null || vanillaMat.shader == null)
            {
                SurveillanceBootstrap.Log.LogError(
                    "[LethalCCTV][VanillaProbe] ERROR — could not resolve vanilla mapScreen material. " +
                    "Aborting QuadMonitor construction. Cameras remain spawned; focus mode unavailable. " +
                    "See Phase 1.5 retrospective.");
                ProbeSucceeded = false;
                return;
            }

            var textureProps = new List<string>();
            int count = vanillaMat.shader.GetPropertyCount();
            for (int i = 0; i < count; i++)
            {
                if (vanillaMat.shader.GetPropertyType(i) == ShaderPropertyType.Texture)
                {
                    textureProps.Add(vanillaMat.shader.GetPropertyName(i));
                }
            }

            if (textureProps.Count == 0)
            {
                SurveillanceBootstrap.Log.LogError(
                    "[LethalCCTV][VanillaProbe] ERROR — vanilla material shader exposes no texture properties. " +
                    "Aborting QuadMonitor construction. Cameras remain spawned; focus mode unavailable. " +
                    "See Phase 1.5 retrospective.");
                ProbeSucceeded = false;
                return;
            }

            // Selection precedence: HDRP/Unlit's canonical _UnlitColorMap, then HDRP/Lit's
            // _BaseColorMap, then first texture property by shader-declared order. If we
            // end up on the index-0 fallback the WARNING flags it.
            string chosen;
            if (textureProps.Contains("_UnlitColorMap"))
            {
                chosen = "_UnlitColorMap";
            }
            else if (textureProps.Contains("_BaseColorMap"))
            {
                chosen = "_BaseColorMap";
            }
            else
            {
                chosen = textureProps[0];
                SurveillanceBootstrap.Log.LogWarning(
                    $"[LethalCCTV][VanillaProbe] Neither _UnlitColorMap nor _BaseColorMap present. " +
                    $"Falling back to shader-order index 0 ('{chosen}'). Verify in Round 2 if display is empty.");
            }

            SourceMaterial = vanillaMat;
            ShaderName = vanillaMat.shader.name;
            MainTexturePropertyName = chosen;
            ProbeSucceeded = true;
        }

        private static Material TryResolveVanillaScreenMaterial()
        {
            // Primary path — the wall mesh holding the on-wall monitor material
            // (see QuadCameraAssignment.LogVanillaWallMaterials).
            try
            {
                var renderer = MonitorWallLookup.FindScreenRenderer(MonitorWallScreen.Cube001);
                if (renderer != null)
                {
                    Material picked = PickScreenMaterial(renderer.sharedMaterials);
                    if (picked != null) return picked;
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log.LogWarning($"[LethalCCTV][VanillaProbe] Primary path threw: {ex.Message}");
            }

            // Secondary path — broad scene-search for any GameObject named Cube.001 with a
            // MeshRenderer. Survives a future LC patch that re-parents the wall.
            try
            {
                var allRenderers = UnityEngine.Object.FindObjectsOfType<MeshRenderer>();
                for (int i = 0; i < allRenderers.Length; i++)
                {
                    var r = allRenderers[i];
                    if (r != null && r.gameObject.name == "Cube.001")
                    {
                        Material picked = PickScreenMaterial(r.sharedMaterials);
                        if (picked != null) return picked;
                    }
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log.LogWarning($"[LethalCCTV][VanillaProbe] Secondary path threw: {ex.Message}");
            }

            return null;
        }

        private static Material PickScreenMaterial(Material[] mats)
        {
            if (mats == null) return null;
            // Index 1 is the screen material on Cube.001.
            if (mats.Length > 1 && mats[1] != null && mats[1].shader != null)
            {
                return mats[1];
            }
            // Defensive fallback if the slot count changes — first non-null material.
            for (int i = 0; i < mats.Length; i++)
            {
                if (mats[i] != null && mats[i].shader != null) return mats[i];
            }
            return null;
        }
    }
}
