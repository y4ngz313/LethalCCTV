using BepInEx.Bootstrap;
using UnityEngine;
using Y4NGZCompany.Core.Compat;
using Y4NGZCore.Modules.ShipSystems;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static class CCTVShipSystemsBridge
    {
        // A battery break must darken the monitors promptly, not up to half a second later.
        private const float PowerStateCacheSeconds = 0.15f;

        private static bool? _available;
        private static bool _cachedShipPowerOnline = true;
        private static float _shipPowerCacheValidUntil;

        /// <summary>
        /// True when Ship Systems chainloaded. It is a soft dependency of this plugin, so the
        /// chainloader has listed it before any CCTV code runs and the first answer holds for the
        /// session. The presentation scopes are Core state that Monitor Takeover also holds, so CCTV
        /// reads and writes them only while Ship Systems is installed.
        /// </summary>
        internal static bool IsAvailable =>
            _available ??= Chainloader.PluginInfos.ContainsKey(CompanyAssemblyBridge.SHIP_SYSTEMS_PLUGIN_GUID);

        /// <summary>
        /// Ship power state for presentation gating. Ship Systems folds a broken battery into
        /// this, so a battery destroyed mid-round reads as unpowered here. Reads powered when no
        /// power owner answers, so a CCTV-only install is never dark. Cached: the monitor display
        /// polls this per frame.
        /// </summary>
        internal static bool IsShipPowerOnline()
        {
            float now = Time.unscaledTime;
            if (now < _shipPowerCacheValidUntil)
                return _cachedShipPowerOnline;

            _shipPowerCacheValidUntil = now + PowerStateCacheSeconds;
            _cachedShipPowerOnline = ShipSystemsServices.IsShipPowerOnline;
            return _cachedShipPowerOnline;
        }

        internal static bool IsPrimaryMonitorTakeoverActive() =>
            IsAvailable && ShipSystemsServices.IsPrimaryMonitorTakeoverActive;

        /// <summary>
        /// True while the ship-wide quota presentation (the rewards ceremony) is up. The ceremony
        /// suspends the vanilla monitor producers itself; CCTV's recovery guards must stand down
        /// for the scope's length, same as they do for the primary takeover.
        /// </summary>
        internal static bool IsQuotaPresentationActive() =>
            IsAvailable && ShipPresentationScopes.QuotaPresentationActive;

        internal static bool IsExternalMonitorTakeoverActive() =>
            IsAvailable && ShipSystemsServices.IsExternalMonitorTakeoverActive;

        // CCTV renders only to the two large monitors (Cube.001), so it takes the primary scope
        // and the fuel/quota/deadline overlays on the small monitors keep running.
        internal static void BeginExternalMonitorTakeover()
        {
            if (IsAvailable)
                ShipSystemsServices.SetPrimaryMonitorTakeoverActive(true);
        }

        internal static void EndExternalMonitorTakeover()
        {
            if (IsAvailable)
                ShipSystemsServices.SetPrimaryMonitorTakeoverActive(false);
        }
    }
}
