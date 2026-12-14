using System;
using GameNetcodeStuff;
using UnityEngine;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    // Read-only consumer of the vanilla roster. A station preview must never write
    // the terminal or teleporter target, even when OpenBodyCams is installed.
    internal static class RadarTargetSync
    {
        private static readonly Func<PlayerControllerB, bool> Inside = player => player.isInsideFactory;
        private static PlayerControllerB[] _crew = Array.Empty<PlayerControllerB>();
        private static PlayerControllerB _shared;
        private static bool _pinned;
        private static float _nextRefresh;

        internal static void Reset()
        {
            _shared = null;
            _pinned = false;
            _nextRefresh = 0f;
            VanillaRadarFeed.ClearFollowPlayer();
            RadarCameraSuggestion.Reset();
        }

        internal static bool Refresh(PlayerControllerB operatorPlayer, int step = 0)
        {
            if (step == 0 && Time.unscaledTime < _nextRefresh) return false;
            _nextRefresh = Time.unscaledTime + 0.15f;
            StartOfRound round = StartOfRound.Instance;
            var players = round != null ? round.allPlayerScripts : null;
            if (players == null)
            {
                Reset();
                return false;
            }

            if (_crew.Length < players.Length) _crew = new PlayerControllerB[players.Length];
            int count = 0;
            var map = round.mapScreen;
            var targets = map != null ? map.radarTargets : null;
            if (targets != null)
            {
                foreach (var entry in targets)
                {
                    if (entry == null || entry.isNonPlayer || entry.transform == null) continue;
                    Add(entry.transform.GetComponent<PlayerControllerB>(), operatorPlayer, ref count);
                }
            }
            // During setup the map can be missing or have no player entries yet.
            if (count == 0)
                foreach (var player in players) Add(player, operatorPlayer, ref count);
            if (count == 0) Add(operatorPlayer, null, ref count);

            var previous = VanillaRadarFeed.FollowedPlayer;
            var shared = map != null ? map.targetedPlayer : null;
            if (Array.IndexOf(_crew, previous, 0, count) < 0) _pinned = false;
            bool followShared = !_pinned && shared != _shared && step == 0;
            _shared = shared;
            var next = RadarTargetSelection.Choose(_crew, count, followShared ? null : previous, shared, step, Inside);
            Array.Clear(_crew, 0, count);
            if (step != 0 && next != null) _pinned = true;
            if (ReferenceEquals(next, previous)) return false;
            VanillaRadarFeed.SetFollowPlayer(next);
            RadarCameraSuggestion.Reset();
            return true;
        }

        private static void Add(PlayerControllerB player, PlayerControllerB operatorPlayer, ref int count)
        {
            if (player == operatorPlayer || !VanillaRadarFeed.IsValidFollowPlayer(player)
                || Array.IndexOf(_crew, player, 0, count) >= 0) return;
            _crew[count++] = player;
        }
    }
}
