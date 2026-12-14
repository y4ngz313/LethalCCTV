using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Stash;
using Y4NGZCompany.ShipSystems.Surveillance;

namespace Y4NGZCompany.Facility.Mainframe
{
    /// <summary>
    /// World effects of the mainframe actions (#1741): the host's SECURITY OFF hazard shutdown,
    /// scrap total and interior spawn hold, and every peer's SCRAP SCAN and ENTRANCE BEACON
    /// outlines, drawn through walls on the local gameplay camera: the scan via the squad-ping
    /// outline path, the beacon on its own registry-only effect, same halo.
    /// </summary>
    internal static class MainframeActionEffects
    {
        private const string LogPrefix = "[MoonContracts.CctvSecurity]";
        internal const float ScrapScanOutlineSeconds = MainframeOutlineTimerTracker<GameObject>.ScrapScanSeconds;
        internal const float LockerUnlockOutlineSeconds = MainframeOutlineTimerTracker<GameObject>.LockerUnlockSeconds;
        // The beacon is a short outline renewed while its network variable is on, so a destroyed
        // mainframe or a missed reset lets it lapse by itself.
        private const float BeaconRenewSeconds = 1f;
        private const float BeaconOutlineSeconds = 3f;

        private static MainframeSupport _spawnHoldOwner;
        private static bool _spawnHoldActive;
        private static float _spawnHoldStartedAt;
        private static float _spawnHoldUntil;

        private static readonly MainframeOutlineTimerTracker<GameObject> OutlineTimers =
            new MainframeOutlineTimerTracker<GameObject>();
        private static readonly List<GameObject> ScratchRoots = new List<GameObject>(64);
        private static readonly List<GameObject> BeaconRoots = new List<GameObject>(8);
        private static MainframeSupport _presentationOwner;
        private static bool _beaconShown;
        private static float _nextBeaconRenewAt;
        private static int _beaconEntrancesVersion = -1;
        private static bool _holdingGameplayCamera;

        /// <summary>Host: every turret, live landmine and spike trap off through its vanilla toggle.</summary>
        internal static void DisableHazardsServer()
        {
            int turrets = 0, mines = 0, spikes = 0, failed = 0;
            string firstError = null;

            foreach (Turret turret in Object.FindObjectsByType<Turret>(FindObjectsSortMode.None))
            {
                if (turret == null || !turret.turretActive)
                    continue;
                try { turret.ToggleTurretEnabled(false); turrets++; }
                catch (System.Exception ex) { failed++; firstError = firstError ?? ex.Message; }
            }

            foreach (Landmine mine in Object.FindObjectsByType<Landmine>(FindObjectsSortMode.None))
            {
                if (mine == null || mine.hasExploded)
                    continue;
                try { mine.ToggleMine(false); mines++; }
                catch (System.Exception ex) { failed++; firstError = firstError ?? ex.Message; }
            }

            foreach (SpikeRoofTrap trap in Object.FindObjectsByType<SpikeRoofTrap>(FindObjectsSortMode.None))
            {
                if (trap == null || !trap.trapActive)
                    continue;
                try { trap.ToggleSpikesEnabled(false); spikes++; }
                catch (System.Exception ex) { failed++; firstError = firstError ?? ex.Message; }
            }

            CctvModuleConfig.Log?.LogInfo(
                $"{LogPrefix} SECURITY_OFF_HAZARDS turrets={turrets} mines={mines} spikes={spikes} failed={failed}" +
                (firstError != null ? $" error='{firstError}'." : "."));
        }

        /// <summary>Host: total value of the facility's loose scrap.</summary>
        internal static int TotalFacilityScrapValue()
        {
            int total = 0;
            foreach (GrabbableObject item in Object.FindObjectsByType<GrabbableObject>(FindObjectsSortMode.None))
            {
                if (IsFacilityScrap(item))
                    total += Mathf.Max(0, item.scrapValue);
            }

            return total;
        }

        /// <summary>Host: holds the interior vent spawns for <paramref name="minutes"/> of host game time (Time.time, follows the time scale).</summary>
        internal static void HoldInsideSpawnsServer(MainframeSupport owner, float minutes)
        {
            float now = Time.time;
            _spawnHoldOwner = owner;
            _spawnHoldActive = true;
            _spawnHoldStartedAt = now;
            _spawnHoldUntil = now + minutes * 60f;

            RoundManager round = RoundManager.Instance;
            int pending = round != null && round.enemySpawnTimes != null
                ? Mathf.Max(0, round.enemySpawnTimes.Count - round.currentEnemySpawnIndex)
                : 0;
            CctvModuleConfig.Log?.LogInfo(
                $"{LogPrefix} MAINFRAME_SPAWN_HOLD minutes={minutes:0.##} until={_spawnHoldUntil:0.0} pendingSpawnTimes={pending}.");
        }

        /// <summary>Host, from the spawn-clock prefix: true while the hold lasts; logs the release.</summary>
        internal static bool IsSpawnHoldActiveServer()
        {
            if (!_spawnHoldActive)
                return false;

            float now = Time.time;
            if (_spawnHoldOwner != null && _spawnHoldOwner == MainframeSupport.Active && now < _spawnHoldUntil)
                return true;

            ReleaseSpawnHold(now >= _spawnHoldUntil ? "expired" : "mainframe-gone");
            return false;
        }

        /// <summary>The mainframe is going away with its round: drop what it held.</summary>
        internal static void ReleaseMainframe(MainframeSupport mainframe)
        {
            if (_spawnHoldActive && ReferenceEquals(_spawnHoldOwner, mainframe))
                ReleaseSpawnHold("mainframe-destroyed");
            if (ReferenceEquals(_presentationOwner, mainframe))
                ClearPresentation();
        }

        /// <summary>Deterministic round-boundary teardown for scan, locker-unlock, beacon and spawn-hold state.</summary>
        internal static void ResetRound()
        {
            if (_spawnHoldActive)
                ReleaseSpawnHold("round-reset");
            ClearPresentation();
        }

        /// <summary>Every peer, from the scan ClientRpc: outlines the facility's scrap for 5 s.</summary>
        internal static void PulseScrapOutlines(MainframeSupport owner)
        {
            ScratchRoots.Clear();
            Camera camera = LocalGameplayCamera();
            if (camera == null)
            {
                OutlineTimers.PulseScan(null, Time.unscaledTime, null, ClearSingleOutlineRoot);
                return;
            }

            _presentationOwner = owner;
            foreach (GrabbableObject item in Object.FindObjectsByType<GrabbableObject>(FindObjectsSortMode.None))
            {
                // A pocketed item's renderers are off; the squad-ping path would still draw them.
                if (!IsFacilityScrap(item) || item.isPocketed)
                    continue;
                ScratchRoots.Add(item.gameObject);
            }

            OutlineTimers.PulseScan(
                ScratchRoots,
                Time.unscaledTime,
                root => CctvOutlineEffectBridge.ShowSquadPing(camera, root, CctvOutlineChannel.Item, ScrapScanOutlineSeconds),
                ClearSingleOutlineRoot);
            ScratchRoots.Clear();
            if (OutlineTimers.HasActiveOutlines)
            {
                CctvOutlineEffectBridge.PrepareSquadCamera(camera);
                _holdingGameplayCamera = true;
            }
            CctvModuleConfig.Log?.LogInfo($"{LogPrefix} SCRAP_SCAN_OUTLINE items={OutlineTimers.ScanRoots.Count}.");
        }

        /// <summary>
        /// Every peer, from OPEN STORAGE LOCKERS (#2226 D5): pulses a 15 s Green (<see cref="CctvOutlineChannel.Item"/>)
        /// through-wall outline on the newly unlocked Storage Lockers, tracked on its own <c>LockerRoots</c> timer list
        /// independent of <c>SCRAP SCAN</c>.
        /// </summary>
        internal static void PulseUnlockedLockerOutlines(MainframeSupport owner, ulong[] unlockedNetworkObjectIds)
        {
            ScratchRoots.Clear();
            Camera camera = LocalGameplayCamera();
            if (camera == null)
            {
                OutlineTimers.PulseLockers(null, Time.unscaledTime, null, ClearSingleOutlineRoot);
                return;
            }

            _presentationOwner = owner;
            CompanyStashController.ResolveLockerObjectsByNetworkIds(unlockedNetworkObjectIds, ScratchRoots);
            OutlineTimers.PulseLockers(
                ScratchRoots,
                Time.unscaledTime,
                root => CctvOutlineEffectBridge.ShowSquadPing(camera, root, CctvOutlineChannel.Item, LockerUnlockOutlineSeconds),
                ClearSingleOutlineRoot);
            ScratchRoots.Clear();
            if (OutlineTimers.HasActiveOutlines)
            {
                CctvOutlineEffectBridge.PrepareSquadCamera(camera);
                _holdingGameplayCamera = true;
            }
            CctvModuleConfig.Log?.LogInfo($"{LogPrefix} LOCKER_UNLOCK_OUTLINE lockers={OutlineTimers.LockerRoots.Count}.");
        }

        /// <summary>Every peer, every frame from the active physical mainframe.</summary>
        internal static void TickPresentation(MainframeSupport owner, bool beaconOn)
        {
            _presentationOwner = owner;
            float now = Time.unscaledTime;
            bool holdCamera = OutlineTimers.Tick(now, ClearSingleOutlineRoot);

            if (beaconOn)
            {
                if (!_beaconShown || now >= _nextBeaconRenewAt)
                    RenewBeacon(now);
            }
            else if (_beaconShown)
            {
                ClearBeacon();
                _beaconShown = false;
                _beaconEntrancesVersion = -1;
            }

            Camera camera = holdCamera ? LocalGameplayCamera() : null;
            if (camera != null)
            {
                // Squad pings disable the shared effect when their own pings end; re-arm it while
                // either SCRAP SCAN (5 s) or Storage Locker unlock outlines (15 s) remain active.
                CctvOutlineEffectBridge.PrepareSquadCamera(camera);
                _holdingGameplayCamera = true;
            }
            else
            {
                ReleaseGameplayCamera();
            }
        }

        private static void RenewBeacon(float now)
        {
            _nextBeaconRenewAt = now + BeaconRenewSeconds;
            Camera camera = LocalGameplayCamera();
            if (camera == null)
                return;

            CctvTargetRegistry.RegistrySet<EntranceTeleport> entrances = CctvTargetRegistry.Entrances;
            entrances.Prune();
            if (!_beaconShown || _beaconEntrancesVersion != entrances.Version)
            {
                _beaconEntrancesVersion = entrances.Version;
                BeaconRoots.Clear();
                for (int i = 0; i < entrances.Count; i++)
                {
                    EntranceTeleport entrance = entrances[i];
                    if (entrance != null && !entrance.isEntranceToBuilding && entrance.gameObject.activeInHierarchy)
                        BeaconRoots.Add(entrance.gameObject);
                }
            }

            int outlined = CctvOutlineEffectBridge.ShowBeacon(camera, BeaconRoots, BeaconOutlineSeconds);

            if (!_beaconShown)
                CctvModuleConfig.Log?.LogInfo($"{LogPrefix} ENTRANCE_BEACON_SHOWN entrances={BeaconRoots.Count} outlined={outlined}.");
            _beaconShown = true;
        }

        private static void ClearPresentation()
        {
            OutlineTimers.ClearAll(ClearSingleOutlineRoot);
            ScratchRoots.Clear();
            ClearBeacon();
            _beaconShown = false;
            _beaconEntrancesVersion = -1;
            _presentationOwner = null;
            ReleaseGameplayCamera();
        }

        private static void ReleaseGameplayCamera()
        {
            if (!_holdingGameplayCamera)
                return;

            _holdingGameplayCamera = false;
            if (!CctvSquadPing.HasActivePings)
                CctvOutlineEffectBridge.ClearSquadCameras();
        }

        private static void ReleaseSpawnHold(string reason)
        {
            _spawnHoldActive = false;
            _spawnHoldOwner = null;
            CctvModuleConfig.Log?.LogInfo(
                $"{LogPrefix} MAINFRAME_SPAWN_RELEASE reason={reason} heldSeconds={Time.time - _spawnHoldStartedAt:0.0}.");
        }

        private static void ClearSingleOutlineRoot(GameObject root)
        {
            if (root != null)
                CctvOutlineEffectBridge.ClearSquadPing(root);
        }

        private static void ClearBeacon()
        {
            CctvOutlineEffectBridge.ClearBeacon();
            BeaconRoots.Clear();
        }

        // The radar's loose-scrap filter (VanillaRadarFeed).
        private static bool IsFacilityScrap(GrabbableObject item)
        {
            return item != null && item.itemProperties != null && item.itemProperties.isScrap &&
                   !item.isInShipRoom && !item.isInElevator && item.isInFactory;
        }

        private static Camera LocalGameplayCamera()
        {
            GameNetworkManager network = GameNetworkManager.Instance;
            PlayerControllerB player = network != null ? network.localPlayerController : null;
            return player != null ? player.gameplayCamera : null;
        }
    }
}
