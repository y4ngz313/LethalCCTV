using System;
using System.Collections.Generic;
using HarmonyLib;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core;
using GameNetcodeStuff;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    // Only the local seated operator requests vanilla synchronization. Reflected selections
    // remain local; vanilla owns the replicated target and its ServerRpc/ClientRpc pair.
    internal static class RadarTargetSync
    {
        private static readonly RadarTargetObservation<PlayerControllerB> Observation =
            new RadarTargetObservation<PlayerControllerB>();
        private static readonly Func<TransformAndName, object> TargetIdentity = GetTargetIdentity;
        private static ManualCameraRenderer _map;
        private static List<TransformAndName> _cachedTargets;
        private static PlayerControllerB _cachedPlayer;
        private static int _cachedCount;
        private static int _cachedIndex = -1;
        private static Harmony _receivePatch;

        internal static void Initialize()
        {
            if (_receivePatch != null)
                return;
            try
            {
                // A host enters this method for both send and receive; only Execute is delivery.
                if (!CctvRpcStage.IsBound)
                    throw new InvalidOperationException("NGO RPC execute stage is unavailable.");
                var harmony = new Harmony(SurveillancePluginInfo.PLUGIN_GUID + ".RadarTargetSync");
                harmony.Patch(
                    AccessTools.Method(typeof(ManualCameraRenderer), nameof(ManualCameraRenderer.SwitchRadarTargetClientRpc)),
                    prefix: new HarmonyMethod(AccessTools.Method(typeof(RadarTargetSync), nameof(OnRadarTargetDelivered))));
                _receivePatch = harmony;
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogError(
                    "[LethalCCTV] Radar target synchronization disabled: cannot observe vanilla RPC delivery. " + ex);
            }
        }

        internal static void Shutdown()
        {
            _receivePatch?.UnpatchSelf();
            _receivePatch = null;
            Reset();
        }

        private static void OnRadarTargetDelivered(ManualCameraRenderer __instance, int switchToIndex)
        {
            if (!CctvRpcStage.IsExecuting(__instance) || !ReferenceEquals(__instance, _map))
                return;

            List<TransformAndName> targets = __instance.radarTargets;
            PlayerControllerB player = targets != null && switchToIndex >= 0 && switchToIndex < targets.Count
                ? GetTargetPlayer(targets[switchToIndex]) : null;
            // Observe only; vanilla must run its normal receive body and coroutine. Its
            // index-only protocol cannot distinguish a same-target external call from an echo.
            // Keep bookkeeping while unfocused: an outstanding echo may arrive between
            // chair exit and re-entry. This callback never changes a feed or sends a request.
            Observation.Delivered(switchToIndex, player);
        }

        private static void Reset()
        {
            _map = null;
            _cachedTargets = null;
            _cachedPlayer = null;
            _cachedCount = 0;
            _cachedIndex = -1;
            Observation.Reset();
            VanillaRadarFeed.ClearFollowPlayer();
        }

        internal static void ClearFollow()
        {
            Observation.StopFollowing(_map != null ? _map.targetedPlayer : null);
            VanillaRadarFeed.ClearFollowPlayer();
        }

        internal static void SelectPlayer(
            PlayerControllerB player, bool localOperator, RadarSelectionOrigin origin)
        {
            if (!localOperator || !VanillaRadarFeed.IsValidFollowPlayer(player))
                return;

            VanillaRadarFeed.SetFollowPlayer(player);
            if (!EnsureMap() || origin == RadarSelectionOrigin.Radar || _receivePatch == null)
                return;

            int index = FindPlayerIndex(player);
            if (Observation.Request(
                    player, _map.targetedPlayer, index, _map.targetTransformIndex, localOperator, origin))
            {
                _map.SwitchRadarTargetAndSync(index);
            }
        }

        internal static RadarObservation Tick(bool localOperator, out PlayerControllerB incoming)
        {
            incoming = null;
            if (!localOperator || !EnsureMap())
                return RadarObservation.Unchanged;

            RadarObservation result = Observation.Observe(_map.targetedPlayer);
            PlayerControllerB desired = Observation.GetDeferredPlayer(_map.targetedPlayer);
            if (desired != null)
                SelectPlayer(desired, localOperator, RadarSelectionOrigin.Local);
            if (result == RadarObservation.ExternalSelection)
            {
                incoming = _map.targetedPlayer;
            }
            return result;
        }

        private static bool EnsureMap()
        {
            ManualCameraRenderer map = StartOfRound.Instance != null ? StartOfRound.Instance.mapScreen : null;
            if (!ReferenceEquals(map, _map))
            {
                _map = map;
                _cachedTargets = null;
                _cachedPlayer = null;
                _cachedCount = 0;
                _cachedIndex = -1;
                Observation.Reset(map != null ? map.targetedPlayer : null);
            }
            return _map != null;
        }

        private static int FindPlayerIndex(PlayerControllerB player)
        {
            List<TransformAndName> targets = _map.radarTargets;
            int count = targets != null ? targets.Count : 0;
            bool sameCache = ReferenceEquals(targets, _cachedTargets)
                && ReferenceEquals(player, _cachedPlayer) && count == _cachedCount;
            // Validate the hit every time: vanilla may replace/reorder an entry without
            // replacing its list or changing the count. Misses must also be rescanned.
            _cachedIndex = RadarTargetSelection.FindIdentityIndex(
                targets, player.transform, TargetIdentity, sameCache ? _cachedIndex : -1);
            _cachedTargets = targets;
            _cachedPlayer = player;
            _cachedCount = count;
            return _cachedIndex;
        }

        private static object GetTargetIdentity(TransformAndName target)
        {
            return target != null && target.transform != null ? target.transform : null;
        }

        private static PlayerControllerB GetTargetPlayer(TransformAndName target)
        {
            return target != null && !target.isNonPlayer && target.transform != null
                ? target.transform.GetComponent<PlayerControllerB>()
                : null;
        }
    }
}
