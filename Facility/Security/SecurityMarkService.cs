using System.Collections.Generic;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using Y4NGZCompany.Facility.Mainframe;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// Security mark response (#1741): the host marks a tripping player for a while and sends
    /// enemies after them; every peer presents the mark.
    ///
    /// The mark itself is two <see cref="MainframeSupport"/> network variables (player index and a
    /// server-time deadline), so late joiners see it. The host also rolls one tier-weighted interior
    /// enemy at a vent away from the player. Every peer steers the enemies it owns toward the marked
    /// player, because only an enemy's owner runs its navigation (vanilla <c>EnemyAI.Update</c>).
    /// </summary>
    internal static class SecurityMarkService
    {
        private const float DefaultMarkDurationSeconds = 30f;
        private const float MinVentDistance = 15f;
        private const float SteerRadius = 40f;
        private const float SteerIntervalSeconds = 5f;
        private const int SpawnSeedSalt = 1741;

        private static readonly List<EnemyAI> SteerBuffer = new List<EnemyAI>(8);
        private static readonly List<float> CandidateWeights = new List<float>(16);
        private static System.Random _spawnRandom;
        private static float _nextSteerAt;
        private static int _presentedMarked = -1;

        /// <summary>Every peer: the marked player's index, or -1 when nobody is marked or the mark has run out.</summary>
        internal static int MarkedPlayerIndexNow
        {
            get
            {
                MainframeSupport carrier = MainframeSupport.Active;
                if (carrier == null)
                    return -1;

                int marked = carrier.MarkedPlayerIndex;
                return marked >= 0 && MainframeSupport.ServerTimeNow() < carrier.MarkEndsAt ? marked : -1;
            }
        }

        internal static bool IsMarked(PlayerControllerB player)
        {
            return player != null && (int)player.playerClientId == MarkedPlayerIndexNow;
        }

        /// <summary>Radius multiplier for a marked player's radar glyph: stronger and faster than the enemy pulse.</summary>
        internal static float RadarPulse(float timeSeconds)
        {
            return 1f + 0.3f * Mathf.Sin(timeSeconds * Mathf.PI * 4f);
        }

        /// <summary>Every peer: seconds left on the local player's mark; false when the local player is not marked.</summary>
        internal static bool TryGetLocalMarkSecondsLeft(out float secondsLeft)
        {
            secondsLeft = 0f;
            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier == null || carrier.MarkedPlayerIndex < 0)
                return false;

            PlayerControllerB local = GameNetworkManager.Instance != null ? GameNetworkManager.Instance.localPlayerController : null;
            if (local == null || local.isPlayerDead || (int)local.playerClientId != carrier.MarkedPlayerIndex)
                return false;

            secondsLeft = carrier.MarkEndsAt - MainframeSupport.ServerTimeNow();
            return secondsLeft > 0f;
        }

        internal static void MarkServer(ulong playerClientId, int heatTier)
        {
            if (!CctvNetworkRole.IsServer())
                return;

            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier == null)
            {
                CctvModuleConfig.Log?.LogWarning(
                    $"[MoonContracts.CctvSecurity] SECURITY_MARK skipped player={playerClientId}: no security carrier this round.");
                return;
            }

            PlayerControllerB player = ResolvePlayer(playerClientId);
            if (player == null || !player.isPlayerControlled || player.isPlayerDead)
            {
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts.CctvSecurity] SECURITY_MARK skipped player={playerClientId}: not a live player.");
                return;
            }

            int index = (int)playerClientId;
            int tier = Mathf.Clamp(heatTier, 1, 4);
            float duration = CctvModuleConfig.CctvSecurityMarkDurationSeconds?.Value ?? DefaultMarkDurationSeconds;
            float now = MainframeSupport.ServerTimeNow();
            bool renewed = carrier.MarkedPlayerIndex == index && carrier.MarkEndsAt > now;
            carrier.SetMarkServer(index, now + duration);
            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.CctvSecurity] SECURITY_MARK player={index} tier={tier} seconds={duration:0} renewed={renewed}");

            SpawnMarkEnemyServer(player, tier);
        }

        internal static void ClearServer()
        {
            if (!CctvNetworkRole.IsServer())
                return;

            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier != null)
                ClearMarkServer(carrier, "security-off");
        }

        internal static void Tick()
        {
            MainframeSupport carrier = MainframeSupport.Active;
            if (carrier != null && carrier.IsServer)
                ExpireMarkServer(carrier);

            int marked = MarkedPlayerIndexNow;
            if (marked != _presentedMarked)
            {
                _presentedMarked = marked;
                _nextSteerAt = 0f;
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts.CctvSecurity] SECURITY_MARK_SEEN player={marked}");
            }

            if (marked < 0)
                return;

            if (TryGetLocalMarkSecondsLeft(out _))
                SecurityMarkHud.Ensure();

            float now = Time.unscaledTime;
            if (now < _nextSteerAt)
                return;

            _nextSteerAt = now + SteerIntervalSeconds;
            PlayerControllerB player = ResolvePlayer((ulong)marked);
            if (player != null && player.isPlayerControlled && !player.isPlayerDead && player.isInsideFactory)
                SteerOwnedEnemies(player.transform.position, now);
        }

        internal static void ResetRound()
        {
            _spawnRandom = null;
            _nextSteerAt = 0f;
            _presentedMarked = -1;
            SteerBuffer.Clear();
            CandidateWeights.Clear();
            // The steering holds live in Core's shared per-enemy table; Contracted clears it too
            // when installed, and clearing twice at a round boundary is harmless.
            EnemyLocationPulseService.ResetRunState();
        }

        private static void ExpireMarkServer(MainframeSupport carrier)
        {
            int marked = carrier.MarkedPlayerIndex;
            if (marked < 0)
                return;

            if (MainframeSupport.ServerTimeNow() >= carrier.MarkEndsAt)
            {
                ClearMarkServer(carrier, "expired");
                return;
            }

            PlayerControllerB player = ResolvePlayer((ulong)marked);
            if (player == null || !player.isPlayerControlled || player.isPlayerDead)
                ClearMarkServer(carrier, "player-gone");
        }

        private static void ClearMarkServer(MainframeSupport carrier, string reason)
        {
            int marked = carrier.MarkedPlayerIndex;
            if (marked < 0)
                return;

            carrier.SetMarkServer(-1, 0f);
            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.CctvSecurity] SECURITY_MARK_END player={marked} reason={reason}");
        }

        private static void SteerOwnedEnemies(Vector3 target, float now)
        {
            RoundManager round = RoundManager.Instance;
            if (round == null || round.SpawnedEnemies == null)
                return;

            const float radiusSqr = SteerRadius * SteerRadius;
            SteerBuffer.Clear();
            for (int i = 0; i < round.SpawnedEnemies.Count; i++)
            {
                EnemyAI enemy = round.SpawnedEnemies[i];
                if (enemy == null || !enemy.IsOwner || !EnemyLocationPulseService.IsValidInteriorEnemy(enemy))
                    continue;
                if ((enemy.transform.position - target).sqrMagnitude > radiusSqr)
                    continue;
                SteerBuffer.Add(enemy);
            }

            if (SteerBuffer.Count > 0)
                EnemyLocationPulseService.PulseEnemiesToward(SteerBuffer, target, now, SteerIntervalSeconds);
            SteerBuffer.Clear();
        }

        // Reimplements the Containment Breach wave spawn (MoonContractState.SpawnPendingContainmentWaveEnemy)
        // with a tier weight; LethalCCTV cannot reference Y4NGZCompany.
        private static void SpawnMarkEnemyServer(PlayerControllerB player, int tier)
        {
            RoundManager round = RoundManager.Instance;
            if (round == null || !round.IsServer || round.currentLevel == null ||
                round.currentLevel.Enemies == null || round.currentLevel.Enemies.Count == 0)
            {
                CctvModuleConfig.Log?.LogInfo(
                    "[MoonContracts.CctvSecurity] SECURITY_MARK_SPAWN skipped reason=no-indoor-enemy-list");
                return;
            }

            EnemyVent vent = FindSpawnVent(round, player.transform.position, out float ventDistance);
            if (vent == null)
            {
                CctvModuleConfig.Log?.LogInfo(
                    $"[MoonContracts.CctvSecurity] SECURITY_MARK_SPAWN skipped reason=no-vent-{MinVentDistance:0}m");
                return;
            }

            int enemyIndex = PickEnemyIndex(round, round.currentLevel.Enemies, tier);
            if (enemyIndex < 0)
            {
                CctvModuleConfig.Log?.LogInfo(
                    "[MoonContracts.CctvSecurity] SECURITY_MARK_SPAWN skipped reason=no-spawnable-enemy");
                return;
            }

            EnemyType type = round.currentLevel.Enemies[enemyIndex].enemyType;
            bool ventWasFree = !vent.occupied;
            round.SpawnEnemyGameObject(vent.floorNode.position, vent.floorNode.eulerAngles.y, enemyIndex);
            type.numberSpawned++;
            // An occupied vent holds vanilla's own pending spawn; opening it would clear that.
            if (ventWasFree)
                vent.OpenVentClientRpc();
            CctvModuleConfig.Log?.LogInfo(
                $"[MoonContracts.CctvSecurity] SECURITY_MARK_SPAWN enemy={type.enemyName} index={enemyIndex} vent={vent.name} distance={ventDistance:0.0} tier={tier}");
        }

        // Nearest vent at least MinVentDistance from the player, a free one before an occupied one.
        private static EnemyVent FindSpawnVent(RoundManager round, Vector3 playerPosition, out float distance)
        {
            distance = 0f;
            EnemyVent[] vents = round.allEnemyVents;
            if (vents == null)
                return null;

            EnemyVent bestFree = null, bestOccupied = null;
            float bestFreeDistance = float.PositiveInfinity, bestOccupiedDistance = float.PositiveInfinity;
            for (int i = 0; i < vents.Length; i++)
            {
                EnemyVent vent = vents[i];
                if (vent == null || vent.floorNode == null)
                    continue;

                float d = Vector3.Distance(vent.floorNode.position, playerPosition);
                if (d < MinVentDistance)
                    continue;

                if (!vent.occupied)
                {
                    if (d < bestFreeDistance) { bestFree = vent; bestFreeDistance = d; }
                }
                else if (d < bestOccupiedDistance)
                {
                    bestOccupied = vent;
                    bestOccupiedDistance = d;
                }
            }

            if (bestFree != null)
            {
                distance = bestFreeDistance;
                return bestFree;
            }

            distance = bestOccupiedDistance;
            return bestOccupied;
        }

        // weight = rarity * max(1, PowerLevel)^((tier - 1) / 3): tier 1 is the moon's own odds,
        // tier 4 scales every candidate by its full power level.
        private static int PickEnemyIndex(RoundManager round, List<SpawnableEnemyWithRarity> enemies, int tier)
        {
            float exponent = (tier - 1) / 3f;
            float total = 0f;
            CandidateWeights.Clear();
            for (int i = 0; i < enemies.Count; i++)
            {
                SpawnableEnemyWithRarity entry = enemies[i];
                EnemyType type = entry != null ? entry.enemyType : null;
                float weight = 0f;
                if (entry != null && entry.rarity > 0 && type != null && type.enemyPrefab != null &&
                    !type.spawningDisabled && type.numberSpawned < type.MaxCount)
                {
                    weight = entry.rarity * Mathf.Pow(Mathf.Max(1f, type.PowerLevel), exponent);
                }

                CandidateWeights.Add(weight);
                total += weight;
            }

            if (total <= 0f)
                return -1;

            if (_spawnRandom == null)
            {
                int seed = StartOfRound.Instance != null ? StartOfRound.Instance.randomMapSeed : round.GetInstanceID();
                _spawnRandom = new System.Random(unchecked(seed + SpawnSeedSalt));
            }

            double roll = _spawnRandom.NextDouble() * total;
            int last = -1;
            for (int i = 0; i < CandidateWeights.Count; i++)
            {
                float weight = CandidateWeights[i];
                if (weight <= 0f)
                    continue;

                last = i;
                if (roll < weight)
                    return i;
                roll -= weight;
            }

            return last;
        }

        private static PlayerControllerB ResolvePlayer(ulong playerClientId)
        {
            PlayerControllerB[] players = StartOfRound.Instance != null ? StartOfRound.Instance.allPlayerScripts : null;
            if (players == null || playerClientId >= (ulong)players.Length)
                return null;
            return players[(int)playerClientId];
        }
    }
}
