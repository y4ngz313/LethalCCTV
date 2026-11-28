using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace Y4NGZCompany.Core.Compat
{
    /// <summary>
    /// Soft bridge to Y4NGZCompany's themed gameplay HUD.
    ///
    /// The CCTV spotting-alert arcs want to live inside <c>GameplayHudHost</c>'s
    /// <c>EdgeAlertLayer</c> so they sort and fade with every other Y4NGZ edge alert, and
    /// they want to disappear when <c>GameplayUiVisibility</c> hides the HUD. Both of those
    /// types belong to the contracts plugin, which LethalCCTV must run without (#393), so
    /// they are resolved by name once and cached.
    ///
    /// With Y4NGZCompany absent the arcs still draw: the caller falls back to vanilla's own
    /// HUD canvas, and <see cref="GameplayUiVisible"/> answers true so nothing is suppressed.
    /// Losing the shared layer costs sorting niceties, not the effect.
    /// </summary>
    internal static class GameplayHudHostBridge
    {
        // #660: the substrate lives in Y4NGZUI.dll now. Probe there first; fall back to the
        // pre-move Contracted names so this build still bridges an older companion set.
        private const string UiHostTypeName = "Y4NGZUI.GameplayHudHost";
        private const string UiVisibilityTypeName = "Y4NGZUI.GameplayUiVisibility";

        private const string HostTypeName =
            "Y4NGZCompany.Experience.UITheme.GameplayHudHost";

        private const string VisibilityTypeName =
            "Y4NGZCompany.Experience.UITheme.GameplayUiVisibility";

        private static bool _resolved;
        private static PropertyInfo _instanceProperty;
        private static PropertyInfo _sourceCanvasProperty;
        private static PropertyInfo _edgeAlertLayerProperty;
        private static PropertyInfo _isVisibleProperty;
        private static bool _readReported;

        private const string ArcsEffect = "CCTV spotting arcs draw on vanilla's HUD canvas instead of the shared HUD layer for the session";

        /// <summary>
        /// The themed HUD canvas when the contracts plugin is present and has built one,
        /// otherwise null so the caller can fall back.
        /// </summary>
        internal static Canvas SourceCanvas
        {
            get
            {
                object host = ResolveHost();
                if (host == null || _sourceCanvasProperty == null)
                    return null;

                try
                {
                    return _sourceCanvasProperty.GetValue(host) as Canvas;
                }
                catch (Exception ex)
                {
                    ReadFailed(_sourceCanvasProperty, ex, ArcsEffect);
                    return null;
                }
            }
        }

        /// <summary>
        /// The shared edge-alert layer transform, or null when unavailable. Callers parent
        /// to the canvas root instead.
        /// </summary>
        internal static Transform EdgeAlertLayer
        {
            get
            {
                object host = ResolveHost();
                if (host == null || _edgeAlertLayerProperty == null)
                    return null;

                try
                {
                    return _edgeAlertLayerProperty.GetValue(host) as Transform;
                }
                catch (Exception ex)
                {
                    ReadFailed(_edgeAlertLayerProperty, ex, ArcsEffect);
                    return null;
                }
            }
        }

        /// <summary>
        /// Whether gameplay HUD elements should be drawn at all. Defaults to true, so an
        /// absent contracts plugin never silently hides this plugin's overlay.
        /// </summary>
        internal static bool GameplayUiVisible
        {
            get
            {
                Resolve();
                if (_isVisibleProperty == null)
                    return true;

                try
                {
                    return !(_isVisibleProperty.GetValue(null) is bool visible) || visible;
                }
                catch (Exception ex)
                {
                    ReadFailed(_isVisibleProperty, ex, "CCTV overlays ignore the gameplay-HUD visibility gate for the session");
                    _isVisibleProperty = null;
                    return true;
                }
            }
        }

        private static object ResolveHost()
        {
            Resolve();
            if (_instanceProperty == null)
                return null;

            try
            {
                // GameplayHudHost is a MonoBehaviour, so a destroyed instance must be
                // filtered through Unity's fake-null check rather than a plain != null.
                var instance = _instanceProperty.GetValue(null) as UnityEngine.Object;
                return instance != null ? instance : null;
            }
            catch (Exception ex)
            {
                ReadFailed(_instanceProperty, ex, ArcsEffect);
                _instanceProperty = null;
                return null;
            }
        }

        // One line per session: the failed reads here repeat per frame, so the latch comes first and
        // nothing is built after the first failure.
        private static void ReadFailed(MemberInfo property, Exception ex, string effect)
        {
            if (_readReported)
                return;
            _readReported = true;

            Exception cause = ex.InnerException ?? ex;
            BridgeShapeWarnings.Report(
                nameof(GameplayHudHostBridge),
                CompanyAssemblyBridge.UI_PLUGIN_GUID,
                $"a working {property.DeclaringType?.Name}.{property.Name} ({cause.GetType().Name}: {cause.Message})",
                effect);
        }

        private static void Resolve()
        {
            if (_resolved)
                return;
            _resolved = true;

            const BindingFlags StaticMembers =
                BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
            const BindingFlags InstanceMembers =
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

            var missing = new List<string>();
            try
            {
                Type hostType = CompanyAssemblyBridge.ResolveUiType(UiHostTypeName)
                    ?? CompanyAssemblyBridge.ResolveContractedType(HostTypeName);
                if (hostType == null)
                {
                    missing.Add(UiHostTypeName);
                }
                else
                {
                    _instanceProperty = CompanyAssemblyBridge.Found(hostType.GetProperty("Instance", StaticMembers), "GameplayHudHost.Instance", missing);
                    _sourceCanvasProperty = CompanyAssemblyBridge.Found(hostType.GetProperty("SourceCanvas", InstanceMembers), "GameplayHudHost.SourceCanvas", missing);
                    _edgeAlertLayerProperty = CompanyAssemblyBridge.Found(hostType.GetProperty("EdgeAlertLayer", InstanceMembers), "GameplayHudHost.EdgeAlertLayer", missing);
                }

                Type visibilityType = CompanyAssemblyBridge.ResolveUiType(UiVisibilityTypeName)
                    ?? CompanyAssemblyBridge.ResolveContractedType(VisibilityTypeName);
                if (visibilityType == null)
                    missing.Add(UiVisibilityTypeName);
                else
                    _isVisibleProperty = CompanyAssemblyBridge.Found(visibilityType.GetProperty("IsVisible", StaticMembers), "GameplayUiVisibility.IsVisible", missing);
            }
            catch (Exception ex)
            {
                _instanceProperty = null;
                _sourceCanvasProperty = null;
                _edgeAlertLayerProperty = null;
                _isVisibleProperty = null;
                Exception cause = ex.InnerException ?? ex;
                missing.Add($"the HUD host types ({cause.GetType().Name}: {cause.Message})");
            }

            if (missing.Count != 0)
                BridgeShapeWarnings.Report(nameof(GameplayHudHostBridge), CompanyAssemblyBridge.UI_PLUGIN_GUID, string.Join(", ", missing), ArcsEffect);
        }
    }
}
