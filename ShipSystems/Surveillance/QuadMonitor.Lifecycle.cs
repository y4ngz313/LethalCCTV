using System;
using System.Collections.Generic;
using Y4NGZCompany.Facility.Cameras;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class QuadMonitor
    {
        private static void RecordSpawnStep(string name, long startedAt)
        {
            SurveillanceBootstrap.RecordLateUpdateNestedStep(
                name, System.Diagnostics.Stopwatch.GetTimestamp() - startedAt);
        }

        private static int ResolveRenderTextureWidth()
        {
            int configured = SurveillanceBootstrap.Config?.RenderRTWidth?.Value ?? DEFAULT_RT_WIDTH;
            return Mathf.Clamp(configured, MIN_RT_WIDTH, MAX_RT_WIDTH);
        }

        private static int ResolveRenderTextureHeight(int width)
        {
            return Mathf.Max(16, Mathf.RoundToInt(width * 0.75f));
        }

        internal static void Despawn()
        {
            // An unpublished staged build owns render textures and materials of its own;
            // it must go before the published state below is torn down.
            AbortSpawn("despawn");

            if (MonitorFocus.IsFocused)
            {
                MonitorFocus.ExitFocus();
            }

            // FIRST action: drop every camera's targetTexture reference
            // before anything below releases or destroys a render texture.
            // Unassign is idempotent, so a caller that already
            // unassigned pays only a null sweep here. Materials, RTs and the
            // monitor root are all still alive at this point, so the empty-slot
            // rebinds inside Unassign resolve against live objects.
            try
            {
                QuadCameraAssignment.Unassign();
            }
            catch (System.Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] QuadMonitor.Despawn: camera unassign failed: {ex.Message}");
            }

            // Unsubscribe the bake handler and destroy the bake
            // material BEFORE releasing RTs, so a late-firing endCameraRendering
            // callback cannot dereference RTs that are about to be destroyed.
            // Shutdown is idempotent: safe to call when bake was never started.
            NightVisionBaker.Shutdown();

            if (QuadMaterials != null)
            {
                for (int i = 0; i < QuadMaterials.Length; i++)
                {
                    if (QuadMaterials[i] != null)
                    {
                        UnityEngine.Object.Destroy(QuadMaterials[i]);
                    }
                }
                QuadMaterials = null;
            }

            if (QuadOutlineMaterials != null)
            {
                for (int i = 0; i < QuadOutlineMaterials.Length; i++)
                {
                    if (QuadOutlineMaterials[i] != null)
                    {
                        UnityEngine.Object.Destroy(QuadOutlineMaterials[i]);
                    }
                }
                QuadOutlineMaterials = null;
            }
            DestroyMaterial(ref _screenBackingMaterial);
            DestroyMaterial(ref _focusScreenMaterial);
            _screenBacking = null;
            _focusScreen = null;
            _focusChromeRoot = null;
            DestroyFocusChromeMaterials();
            _focusScreenLogged = false;

            if (QuadRTs != null)
            {
                for (int i = 0; i < QuadRTs.Length; i++)
                {
                    if (QuadRTs[i] != null)
                    {
                        QuadRTs[i].Release();
                        UnityEngine.Object.Destroy(QuadRTs[i]);
                    }
                }
                QuadRTs = null;
            }

            if (RawRTs != null)
            {
                for (int i = 0; i < RawRTs.Length; i++)
                {
                    if (RawRTs[i] != null)
                    {
                        RawRTs[i].Release();
                        UnityEngine.Object.Destroy(RawRTs[i]);
                    }
                }
                RawRTs = null;
            }

            if (_slotCurrentDisplayTex != null)
            {
                for (int i = 0; i < _slotCurrentDisplayTex.Length; i++) _slotCurrentDisplayTex[i] = null;
            }

            if (_emptySlotBlackRT != null)
            {
                _emptySlotBlackRT.Release();
                UnityEngine.Object.Destroy(_emptySlotBlackRT);
                _emptySlotBlackRT = null;
            }

            if (MonitorRoot != null)
            {
                UnityEngine.Object.Destroy(MonitorRoot);
            }

            // Anchors are children of MonitorRoot above; Destroy(MonitorRoot) tears the
            // whole subtree down. Null the statics so a follow-up Spawn can re-create
            // cleanly.
            _runtimeFocusViewAnchor = null;
            _physicalMonitorVisualsHidden = false;

            MonitorRoot = null;
            _pageIndicator = null;
            _pageIndicatorLegacy = null;
            _cameraLabels = null;
        }

    }
}
