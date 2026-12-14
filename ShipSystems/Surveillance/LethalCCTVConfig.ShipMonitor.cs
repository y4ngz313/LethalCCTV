using System;
using BepInEx.Configuration;
using CSync.Extensions;
using CSync.Lib;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    public partial class LethalCCTVConfig
    {
        [SyncedEntryField] public SyncedEntry<bool> ShipStartsWithCctvTerminal;
        public ConfigEntry<float> FeedAudioVolume { get; private set; }

        // Seller registration is identical on every peer, regardless of this host setting.
        private void BindShipTerminalStore(ConfigFile cfg)
        {
            ShipStartsWithCctvTerminal = cfg.BindSyncedEntry(
                new ConfigDefinition(GeneralSection, "Ship Starts With CCTV Terminal"),
                true,
                new ConfigDescription(
                    "On by default: the ship already has the CCTV terminal, so nobody has to buy it. Turn off to sell it in the store for CCTV Terminal Price. Host decides."));

            CctvTerminalPrice = cfg.BindSyncedEntry(
                new ConfigDefinition(GeneralSection, "CCTV Terminal Price"),
                200,
                new ConfigDescription(
                    "Credits the vanilla store, and any terminal that lists vanilla unlockables such as ShipSystems, charges for the CCTV terminal when Ship Starts With CCTV Terminal is off. The default is 200; a change applies the next time the store shows or sells the terminal. Host decides."));
        }

        private void BindShipMonitorHijack(ConfigFile cfg)
        {
            // === GeneralImprovements "UseBetterMonitors" screen placement ===
            // Deliberately NOT synced. GI's UseBetterMonitors / AddMoreBetterMonitors are
            // per-client settings, so a host that runs 14 screens and a client that runs 9
            // do not even have the same set of indices; forcing one client's choice onto
            // another would point at a screen that does not exist there.
            GeneralImprovementsFeedScreenIndex = cfg.Bind(
                ShipMonitorSection,
                "General Improvements Feed Screen",
                -1,
                new ConfigDescription(
                    "Picks which General Improvements screen shows the camera feed, counted in General Improvements' own order: 0 is its first monitor (ShipMonitor1), 12 and 13 are the big left and right screens when its extra monitors are on, and -2 is its big middle map screen. At the default of -1 the mod chooses, which puts the feed on the big middle map screen; only used when General Improvements replaces the monitor wall. Your own setting.",
                    new AcceptableValueRange<int>(-2, 13)));

            GeneralImprovementsRadarScreenIndex = cfg.Bind(
                ShipMonitorSection,
                "General Improvements Radar Screen",
                -1,
                new ConfigDescription(
                    "Picks which General Improvements screen shows the radar, using the same numbers as General Improvements Feed Screen: 0 is its first monitor (ShipMonitor1), 12 and 13 are the big left and right screens when its extra monitors are on, and -2 is its big middle map screen. At the default of -1 the mod chooses, which puts the radar on the big right screen; picking the same screen as the feed leaves the radar off, and this is only used when General Improvements replaces the monitor wall. Your own setting.",
                    new AcceptableValueRange<int>(-2, 13)));

            // Own setting: it only gates this client's vanilla monitor cameras.
            VanillaMonitorRenderGateEnabled = cfg.Bind(
                ShipMonitorSection,
                "Vanilla Monitor Render Gate",
                true,
                "Stops the vanilla ship monitor cameras (radar map, head cam, front-door and interior cams) from rendering while none of their screens is in your view within 20 m, you are not at the terminal and you are not seated at the CCTV station. Saves about 2 ms per frame away from the ship. Turn it off to restore vanilla behaviour. Your own setting.");

            // Own setting: the listener's level for the CCTV station speaker.
            FeedAudioVolume = cfg.Bind(
                ShipMonitorSection,
                "Feed Audio Volume",
                CctvFeedSoundPolicy.DefaultVolume,
                new ConfigDescription(
                    "How loud the camera feed plays from the speaker on the ship's CCTV station, from 0 (silent) to 2 (twice as loud). The default is 1. Your own setting.",
                    new AcceptableValueRange<float>(
                        CctvFeedSoundPolicy.MinVolume,
                        CctvFeedSoundPolicy.MaxVolume)));
        }
    }
}
