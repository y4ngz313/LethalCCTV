using System;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.Facility.Security
{
    internal static class CctvDetectionProbe
    {
        private const float DetectionRangeM = 28f;
        private const float DetectionHalfAngleDeg = 35f;
        private static readonly Func<PlayerControllerB, bool> GearHides = ArmoryProtectionBridge.TryHideFromMachine;

        /// <summary>
        /// <paramref name="player"/> is the nearest eligible visible crew member — the one the
        /// camera tracks and the alarm is attributed to. <paramref name="sawLocalPlayer"/>
        /// answers the separate question the personal spotting alert needs: was *this*
        /// client's player in the cone at all, even standing behind someone closer. The
        /// loop already tests every player, so this costs no extra casts.
        /// </summary>
        internal static bool TryFindVisiblePlayer(
            CctvSecurityCameraState camera,
            float now,
            bool canScan,
            out PlayerControllerB player,
            out bool sawLocalPlayer)
        {
            player = null;
            sawLocalPlayer = false;
            var counted = camera.CountedPlayers;
            if (!canScan && (counted == null || counted.Count == 0)) return false;
            PlayerControllerB[] players = StartOfRound.Instance?.allPlayerScripts;
            if (players == null) return false;
            PlayerControllerB local = StartOfRound.Instance.localPlayerController;

            float bestSqr = float.PositiveInfinity;
            for (int i = 0; i < players.Length; i++)
            {
                PlayerControllerB candidate = players[i];
                if (candidate == null) continue;
                if ((camera.ReplicatedExcludedSlots & CctvSecurityCameraState.SlotBit(candidate.playerClientId)) != 0)
                    continue;
                CctvSecurityCameraState.CountedSighting sighting = default;
                bool blocked = counted != null && counted.TryGetValue(candidate.playerClientId, out sighting);
                if (blocked && (!ReferenceEquals(sighting.Player, candidate) || sighting.ClientId != candidate.actualClientId))
                {
                    counted.Remove(candidate.playerClientId);
                    blocked = false;
                }
                if (!canScan && !blocked) continue;
                // Eligibility gates new scans only. A player entering the ship can genuinely
                // leave this camera's view while ineligible for detection.
                if (!blocked && !IsValidPlayer(candidate)) continue;
                bool visible = CctvDetectionEligibility.Sees(CanSeePlayer(camera.Transform, candidate, out float sqr), blocked, candidate, GearHides);
                if (blocked)
                {
                    if (visible && sighting.LastMiss == 0f) continue;
                    if (sighting.ObserveBreak(visible, now))
                        counted.Remove(candidate.playerClientId);
                    else
                        counted[candidate.playerClientId] = sighting;
                    continue;
                }
                if (!visible) continue;
                if (candidate == local) sawLocalPlayer = true;
                if (sqr >= bestSqr) continue;
                bestSqr = sqr;
                player = candidate;
            }
            return player != null;
        }

        private static bool IsValidPlayer(PlayerControllerB player)
        {
            return CctvDetectionEligibility.IsDetectable(
                       player,
                       player.actualClientId,
                       player.isPlayerControlled,
                       player.isPlayerDead,
                       player.isInElevator,
                       player.isInHangarShipRoom);
        }

        private static bool CanSeePlayer(Transform camera, PlayerControllerB player, out float distanceSqr)
        {
            Vector3 target = player.transform.position + Vector3.up * 0.8f;
            Vector3 offset = target - camera.position;
            distanceSqr = offset.sqrMagnitude;
            if (distanceSqr > DetectionRangeM * DetectionRangeM) return false;

            Vector3 dir = offset.normalized;
            float dot = Vector3.Dot(camera.forward, dir);
            if (dot < Mathf.Cos(DetectionHalfAngleDeg * Mathf.Deg2Rad)) return false;

            int mask = StartOfRound.Instance != null ? StartOfRound.Instance.collidersAndRoomMaskAndDefault : ~0;
            if (Physics.Linecast(camera.position, target, out RaycastHit hit, mask, QueryTriggerInteraction.Ignore))
            {
                PlayerControllerB hitPlayer = hit.collider != null ? hit.collider.GetComponentInParent<PlayerControllerB>() : null;
                if (hitPlayer != player && (hit.transform == null || !hit.transform.IsChildOf(player.transform)))
                    return false;
            }

            return true;
        }
    }
}
