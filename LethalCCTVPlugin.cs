using System.Collections.Generic;
using System.IO;
using BepInEx;
using BepInEx.Logging;
using UnityEngine;
using Y4NGZCompany.Core;
using Y4NGZCore;
using Y4NGZCore.Diagnostics;

namespace LethalCCTV
{
    /// <summary>
    /// Surveillance and CCTV systems. The GUID is the standalone LethalCCTV identity,
    /// kept so existing configs and dependants keep resolving to this plugin.
    /// </summary>
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    // Hard: Core 1.0.12 supplies the HUD theme-package registry (HudThemePackages, HudSurfaceSlot) consumed by CCTV;
    // Core 1.0.13 supplies the outline module (OutlineEffect, Outline, OutlineRuntimeAssets) the CCTV feed draws through;
    // Core 1.0.14 supplies Outline.opacity, which carries the halo's pop-in and fade (docs/CCTV_OPERATIONS.md "Outline effect");
    // Core 1.0.16 supplies BindingLabel, which names the player's bound keys in every CCTV prompt;
    // Core 1.0.17 supplies HudRoundEndCard.Encloses, which keeps the station focus off the round-end card;
    // Core 1.0.21 supplies architectural backing validation for floor fixtures.
    [BepInDependency(CorePlugin.PluginGuid, "1.0.22")]
    [BepInDependency("com.y4ngz.interactions", BepInDependency.DependencyFlags.HardDependency)]
    [BepInDependency("com.rune580.LethalCompanyInputUtils", BepInDependency.DependencyFlags.HardDependency)]
    [BepInDependency("com.sigurd.csync", BepInDependency.DependencyFlags.HardDependency)]
    [BepInDependency("com.github.teamxiaolan.dawnlib", BepInDependency.DependencyFlags.HardDependency)]
    [BepInDependency("Zaggy1024.OpenBodyCams", BepInDependency.DependencyFlags.SoftDependency)]
    // BetterArmory's world trace intentionally ignores trigger colliders. CCTV camera
    // hitboxes must remain triggers, so LethalCCTV adds a matching optional damage pass.
    [BepInDependency("com.y4ngz.betterarmory", BepInDependency.DependencyFlags.SoftDependency)]
    // Soft: the split Ship Systems module may own CCTV Terminal purchasing. It must
    // chainload first so the terminal entitlement bridge can resolve its public API.
    [BepInDependency(Y4NGZCore.Lifecycle.ModuleHarmonyIds.ShipSystems, BepInDependency.DependencyFlags.SoftDependency)]

    // GeneralImprovements' UseBetterMonitors replaces the whole monitor wall. Soft, and
    // one-directional like the contracts dependency below: LethalCCTV runs standalone, but when
    // GI is installed it must chainload first so its MonitorsAPI type is registered before the
    // reflection bridge in GeneralImprovementsMonitorCompat looks for it.
    [BepInDependency("ShaosilGaming.GeneralImprovements", BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("imabatby.lethallevelloader", BepInDependency.DependencyFlags.SoftDependency)]
    // LethalPhones chainloads before this plugin, so Chainloader.PluginInfos already lists it
    // when LethalPhonesCompat latches ContainsKey at type-init.
    [BepInDependency(Y4NGZCompany.Core.Compat.LethalPhonesCompat.PLUGIN_GUID, BepInDependency.DependencyFlags.SoftDependency)]
    // First Person View chainloads before this plugin, so FirstPersonViewCompat can patch it at
    // load, before its per-frame tick is compiled (#2012).
    [BepInDependency(Y4NGZCompany.Core.Compat.FirstPersonViewCompat.PLUGIN_GUID, BepInDependency.DependencyFlags.SoftDependency)]
    [BepInDependency("me.loaforc.facilitymeltdown", BepInDependency.DependencyFlags.SoftDependency)]
    // Soft, and deliberately one-directional: this plugin runs standalone, but when the
    // contracts plugin is installed it must chainload first so the reflection bridges here
    // (objective markers, HUD host, Bundy world noise) see its types already registered.
    // Y4NGZCompany must never declare the mirror dependency - that would invert load order.
    [BepInDependency("com.y4ngz.company", BepInDependency.DependencyFlags.SoftDependency)]
    // Soft, same shape: the HUD host / visibility substrate lives in the Y4NGZUI
    // plugin, and GameplayHudHostBridge probes it first. When it is installed it must
    // chainload before this plugin so the bridge's memoized probe sees it registered.
    [BepInDependency(Y4NGZCore.Lifecycle.ModuleHarmonyIds.Ui, BepInDependency.DependencyFlags.SoftDependency)]
    public sealed class LethalCCTVPlugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.y4ngz.company.lethalcctv";
        public const string PluginName = "LethalCCTV";
        public const string PluginVersion = "1.3.12";

        /// <summary>
        /// This build's wire-protocol revision for the module handshake. Covers
        /// camera shutdown, coded facility-device commands, the six CCTV named-message channels and
        /// the MainframeSupport spawn payload. Bump on a payload or authority change independently
        /// of <see cref="PluginVersion"/>. 12: MainframeSupport replicates when a lockdown drill began, ahead of its sighting
        /// list, so an older peer reads another layout. 11 adds excluded slots to sightings, an incident cue ClientRpc and distinguishes
        /// a three-second burst from a disruptive alarm in the replicated reason code.
        /// 10: <c>y4ngz_cctv_feed_v1</c> adds feed kind/target and
        /// quantized pan/tilt/zoom fields, <c>y4ngz_cctv_anim_v1</c> adds mainframe target network id,
        /// and <c>MainframeSupport</c> adds operator occupancy and profile grace network variables.
        /// 9: <c>y4ngz_cctv_feed_v1</c> carries the 3-state monitor
        /// mode (Vanilla/Cctv/Off) so all peers stay synchronized on bezel monitor power cycles.
        /// 8: MainframeSupport no longer has the scrap scan total
        /// network variable, so its later variables sit one place earlier. 7: each entry of
        /// MainframeSupport's camera sighting list carries the drone alert flag, and the Security
        /// Drone's shock is the five charge, cancel, zap, spotted and launch ClientRpcs.
        /// </summary>
        public const int CctvProtocolRevision = 12;

        public static LethalCCTVPlugin Instance { get; private set; }

        public static ManualLogSource Log { get; private set; }

        private Y4NGZCompany.Bootstrap.SurveillanceBootstrap _host;

        /// <summary>
        /// Name of the GameObject that owns <see cref="Y4NGZCompany.Bootstrap.SurveillanceBootstrap"/>.
        /// Every CCTV runtime system hangs off this object's lifetime, directly (LateUpdate) or
        /// through the parent chain (marker roots, audio proxies).
        /// </summary>
        internal const string HostObjectName = "LethalCCTV_Host";

        private void Awake()
        {
            Instance = this;
            Log = Logger;

            // One readable error per hard dependency a profile resolved older than we
            // compiled against, before anything here can fail with an opaque TypeLoadException.
            DependencyVersionAudit.RunForLethalCCTV(Logger);

            // Netcode RPC registration is per-assembly: the shared bootstrap must be told
            // which assembly to scan, otherwise the CCTV RPCs here are never registered.
            NetcodeRuntimeBootstrap.Initialize(Logger, typeof(LethalCCTVPlugin).Assembly);

            // The cross-plugin module handshake. CCTV joins for the same reason
            // the other two do: the handshake compares the module SET of the whole install, and a
            // plugin that never announces cannot be told apart from one that is not installed.
            // Covers the module's network payloads and host authority, including coded devices.
            Y4NGZCore.Modules.Net.ModuleHandshakeService.Publish(
                Y4NGZCore.Lifecycle.ModuleIds.Cctv,
                CctvProtocolRevision,
                PluginVersion);

            // The bootstrap lives on a host object this plugin owns, not on BepInEx's own plugin
            // GameObject ("BepInEx_Manager"). Verified against the IL of BepInEx 5.4.23.5
            // Chainloader.Start: DontDestroyOnLoad(ManagerObject) is unconditional, and the
            // core setting Chainloader/HideManagerGameObject gates *only* the
            // hideFlags = HideAndDontSave store. So the manager object persists across scene
            // loads either way — but with the BepInEx default (false) it has no hide flags and
            // is therefore fully discoverable by GameObject.Find("BepInEx_Manager"). Any other
            // mod doing Find-based cleanup can destroy it, and every plugin component riding
            // on it goes with it: SurveillanceBootstrap.OnDestroy would take down the dungeon
            // subscription, the LateUpdate that re-subscribes it, and every Harmony patch this
            // plugin applies (OnDestroy calls Harmony.UnpatchSelf), leaving no cameras, no
            // interior support, and not a single round-time log line to say why.
            //
            // The design is blast-radius isolation, not persistence: own the host object instead of
            // sharing one whose lifetime every other plugin (and any Find-based cleanup) also
            // touches. DontDestroyOnLoad gives it the persistence; HideAndDontSave keeps it out
            // of GameObject.Find, so nothing external can reach it by name.
            //
            // Standing convention: every Y4NGZ plugin owns its host object. Do not move
            // components onto BepInEx_Manager.
            var hostObject = new GameObject(HostObjectName)
            {
                hideFlags = HideFlags.HideAndDontSave,
            };
            Object.DontDestroyOnLoad(hostObject);

            _host = hostObject.AddComponent<Y4NGZCompany.Bootstrap.SurveillanceBootstrap>();
            _host.Initialize(Config, Logger);

            // Read-only camera security state for the Y4NGZDebugTools pilot bus.
            Y4NGZCompany.Facility.Security.CctvPilotSection.TryRegister(Logger);
            Y4NGZCompany.Facility.Security.Drone.SecurityDronePilotSection.TryRegister(Logger);

            Log.LogInfo($"{PluginName} {PluginVersion} loaded.");
            LoadReceipt.Register(
                this,
                Log,
                "LethalCCTV.Receipt",
                ReceiptBundles,
                Y4NGZCompany.Core.Compat.Y4NGZUpgradesCompat.PLUGIN_GUID,
                Y4NGZCompany.Core.Compat.CullFactoryCompat.PLUGIN_GUID,
                Y4NGZCompany.Core.Compat.MobIgnoreBridge.DebugToolsGuid);
        }

        // Read at print time and loads nothing: each state comes from the loader's own flags, a scan of
        // the bundles already open, or File.Exists over the folders that loader reads.
        private static IEnumerable<KeyValuePair<string, BundleState>> ReceiptBundles()
        {
            string dir = Path.GetDirectoryName(typeof(LethalCCTVPlugin).Assembly.Location) ?? string.Empty;

            yield return Bundle(Y4NGZCompany.Facility.Interior.CctvFixtureAssets.CctvFixtureBundleFileName, Y4NGZCompany.Facility.Interior.CctvFixtureAssets.OwnBundleState());
            if (Y4NGZCompany.Facility.Interior.CctvFixtureAssets.ContractsFallbackHeld)
                yield return Bundle(Y4NGZCompany.Facility.Interior.CctvFixtureAssets.ContractsBundleFileName, BundleState.Loaded);

            yield return Bundle(
                Y4NGZCompany.Facility.Cameras.PhysicalCameraVisualLoader.BundleFileName,
                Y4NGZCompany.Facility.Cameras.PhysicalCameraVisualLoader.ReceiptState());

            const string nightVision = "lethalcctv-nightvision.shaderbundle";
            yield return Bundle(
                nightVision,
                !File.Exists(Path.Combine(dir, nightVision)) ? BundleState.Missing
                : Y4NGZCompany.ShipSystems.Surveillance.NightVisionShader.IsAvailable ? BundleState.Loaded
                : Y4NGZCompany.ShipSystems.Surveillance.NightVisionShader.LoadAttempted ? BundleState.Failed
                : BundleState.Later);

            // The station loader reuses an open bundle with this internal name before reading the file.
            const string stationProps = "y4ngz-cctv-stationprops.stationbundle";
            yield return Bundle(
                stationProps,
                IsBundleOpen("y4ngz-cctv-stationprops") ? BundleState.Loaded
                : File.Exists(Path.Combine(dir, stationProps)) || File.Exists(Path.Combine(dir, "Assets", stationProps)) ? BundleState.Later
                : BundleState.Missing);

            // Both are loaded lazily by loaders whose flags are private, so a present file reads as later.
            const string playerAnimations = "y4ngz-cctv-playeranimations.animationbundle";
            yield return Bundle(
                playerAnimations,
                File.Exists(Path.Combine(dir, playerAnimations)) ? BundleState.Later
                : BundleState.Missing);

            const string viewmodel = "y4ngz-cctv-viewmodel.animationbundle";
            yield return Bundle(viewmodel, File.Exists(Path.Combine(dir, viewmodel)) ? BundleState.Later : BundleState.Missing);
        }

        private static KeyValuePair<string, BundleState> Bundle(string file, BundleState state)
        {
            return new KeyValuePair<string, BundleState>(file, state);
        }

        private static bool IsBundleOpen(string internalName)
        {
            foreach (AssetBundle bundle in AssetBundle.GetAllLoadedAssetBundles())
            {
                if (bundle != null && string.Equals(bundle.name, internalName, System.StringComparison.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }
    }
}
