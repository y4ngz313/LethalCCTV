using System;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class CCTVVanillaMonitorDisplay
    {
        /// <summary>Blank both owned monitors while the ship is unpowered. The
        /// monitor cameras are manually rendered (enabled=false), so one clear
        /// holds until power returns — no per-frame work beyond the gate.</summary>
        private static void ApplyMonitorPowerBlank()
        {
            VanillaRadarFeed.SetActive(false);
            if (_powerBlanked)
                return;

            _powerBlanked = true;
            CctvFeedFraming.ClearTake();
            ClearRenderTextureToBlack(_leftRenderTexture);
            ClearRenderTextureToBlack(_rightRenderTexture);
            SurveillanceBootstrap.Log?.LogInfo(
                "[LethalCCTV] Ship power offline; CCTV feed and radar monitors blanked.");
        }

        private static void ClearMonitorPowerBlank()
        {
            if (!_powerBlanked)
                return;

            _powerBlanked = false;
            if (CCTVMonitorFeedSync.IsObserverTarget(MonitorFocus.GetActiveCamera()))
                RequestObserverRefresh(MonitorFocus.GetActiveCamera(), immediate: true);
            // Force a full repaint on the first powered frame: the cached
            // schedule would otherwise leave the cleared textures on screen
            // until the next ambient compositor interval.
            _compositorDirty = true;
            _rightCompositorDirty = true;
            _forceFastMaterialVerify = true;
            _lastCompositorRenderAt = 0f;
            _nextBindMaintenanceAt = 0f;
            SurveillanceBootstrap.Log?.LogInfo(
                "[LethalCCTV] Ship power restored; CCTV feed and radar monitors resumed.");
        }

        private static void ClearRenderTextureToBlack(RenderTexture texture)
        {
            if (texture == null)
                return;

            RenderTexture previous = RenderTexture.active;
            try
            {
                RenderTexture.active = texture;
                GL.Clear(clearDepth: true, clearColor: true, backgroundColor: Color.black);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] CCTV monitor power blank failed: {ex.Message}");
            }
            finally
            {
                RenderTexture.active = previous;
            }
        }

        private static void SetActive(bool active)
        {
            if (!active)
            {
                VanillaRadarFeed.SetActive(false);
                // Cheap no-op when nothing is held — this runs every frame while
                // CCTV mode is off.
                if (!_lowerLeftBinding.IsBound &&
                    !_lowerRightBinding.IsBound &&
                    !_lowerRightAuxBinding.IsBound)
                {
                    return;
                }

                // Reverse bind order: aux saved its slot AFTER left/right bound, so
                // it must release first for the originals to land back intact.
                _lowerRightAuxBinding.Restore();
                _lowerRightBinding.Restore();
                _lowerLeftBinding.Restore();
                _nextBindMaintenanceAt = 0f;
                _nextReassertAt = 0f;
                _nextFastMaterialVerifyAt = 0f;
                _lastAfterVanillaUpdateReassertFrame = -1;
                _lastAfterVanillaLateUpdateReassertFrame = -1;
                _forceFastMaterialVerify = false;
                _lastCompositorRenderAt = 0f;
                _compositorDirty = true;
            }
        }

    }
}
