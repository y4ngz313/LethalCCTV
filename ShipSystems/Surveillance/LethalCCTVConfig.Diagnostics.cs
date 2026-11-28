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
        private void BindDiagnostics(ConfigFile cfg)
        {
            // === Diagnostics ===
            ReconLoggingEnabled = cfg.Bind(
                DiagnosticsSection,
                "Recon Logging Enabled",
                false,
                "When on, writes a one-time report to the log at the start of a session about what the mod found (the ship monitor, the map screen, the ship cameras, the sound setup and whether OpenBodyCams is sending a feed) and adds extra logging for cameras, rooms and monitors. Off by default; leave it off for normal play. Your own setting.");

            PlacementDebugLoggingEnabled = cfg.Bind(
                DiagnosticsSection,
                "Placement Debug Logging Enabled",
                false,
                "When on, writes detailed reports to the log about how rooms were sorted and where cameras went whenever a building is generated. Off by default; it only adds logging and never changes where cameras are placed. Your own setting.");

            PerformanceTimingLogging = cfg.Bind(
                DiagnosticsSection,
                "Performance Timing Logging",
                false,
                "When on, the mod reports even small delays in its own per-frame work as log warnings, which helps when looking into stutter. Off by default: then only work that takes longer than a whole frame is noted quietly, though extremely slow work is always reported. Your own setting.");
        }
    }
}
