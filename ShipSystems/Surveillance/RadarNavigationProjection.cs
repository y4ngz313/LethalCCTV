using UnityEngine;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// #1741: where things sit on the radar that feeds the physical right monitor, for directional
    /// picks. The renderer choice matches CCTVVanillaMonitorDisplay.SyncRightMonitor: the live map
    /// clone while its texture is up, else the schematic map. Positions use each renderer's marker
    /// projection before layout displacement. Floor tab control is RadarFloorTabs.StepOverride,
    /// ClearOverride and SelectedRank. Every call is cheap and allocation-free.
    /// </summary>
    internal static class RadarNavigationProjection
    {
        /// <summary>
        /// <paramref name="world"/> in the logical pixels (y up) of the radar rectangle as the right
        /// monitor shows it (<see cref="CCTVVanillaMonitorDisplay.RadarDisplayWidth"/> x
        /// <see cref="CCTVVanillaMonitorDisplay.RadarDisplayHeight"/>), not in texture pixels: the
        /// texture is stretched into that rectangle, so only display space keeps angles and distances
        /// what the player sees. False when no radar is live. A point outside the radar view lands
        /// outside the rectangle.
        /// </summary>
        internal static bool TryProject(Vector3 world, out Vector2 radarPixels)
        {
            Vector2 texturePixels;
            int width, height;
            if (VanillaRadarFeed.HasLiveTexture)
            {
                Texture texture = VanillaRadarFeed.PeekTexture();
                if (texture == null || !VanillaRadarFeed.TryProjectToTexture(world, out texturePixels))
                {
                    radarPixels = Vector2.zero;
                    return false;
                }
                width = texture.width;
                height = texture.height;
            }
            else
            {
                if (!RadarOverlay.TryProjectToMap(world, out texturePixels))
                {
                    radarPixels = Vector2.zero;
                    return false;
                }
                width = RadarOverlay.MAP_TEXTURE_WIDTH;
                height = RadarOverlay.MAP_TEXTURE_HEIGHT;
            }

            OperatorRadarNavigation.ToDisplay(
                texturePixels.x, texturePixels.y, width, height,
                CCTVVanillaMonitorDisplay.RadarDisplayWidth, CCTVVanillaMonitorDisplay.RadarDisplayHeight,
                out float displayX, out float displayY);
            radarPixels = new Vector2(displayX, displayY);
            return true;
        }

        /// <summary>
        /// True when the radar on the right monitor draws <paramref name="cam"/> as a camera marker
        /// and it is on the selected floor tab. Drone (dynamic) feeds never are; hull and exterior
        /// feeds only when that renderer draws them in the current indoor/outdoor view.
        /// </summary>
        internal static bool IsCameraRadarCandidate(CCTVCamera cam)
        {
            if (VanillaRadarFeed.HasLiveTexture)
                return VanillaRadarFeed.DrawsCameraMarker(cam);
            return RadarOverlay.DrawsCameraMarker(cam);
        }

        /// <summary>The camera's floor rank: its owning tile's band, else the band nearest its height.</summary>
        internal static int GetCameraFloorRank(CCTVCamera cam)
        {
            return RadarOverlay.ResolveCameraFloorRank(cam);
        }
    }
}
