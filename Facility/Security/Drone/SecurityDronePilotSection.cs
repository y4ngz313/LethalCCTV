using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using BepInEx.Logging;
using Y4NGZCompany.Core;
using UnityEngine;
using UnityEngine.Rendering.HighDefinition;
using Y4NGZCompany.Core.Pilot;

namespace Y4NGZCompany.Facility.Security.Drone
{
    /// <summary>
    /// The <c>cctvdrone</c> section of the Y4NGZDebugTools pilot bus <c>status</c> reply,
    /// read-only. Shape: <c>{isHost, holdDespawn, maxAlive,
    /// clips: {charge, laser, chirpSpotted, chirpLost, chirpHit, powerup, bayLaunch}, drones: [{id, slot, state, target, homeVent, hp,
    /// chasing, dead, blasted, pos, lamp, glow, lensRed, scan, chargesStarted, chargesCancelled, zapsFired, spottedBeeps, lostBeeps, hitBeeps, flinchBeeps,
    /// launchCues, charging, lastChargeCancel, hitReactions, staggered, headDistance, standoff, ringRank, ringOffsetDegrees,
    /// ringTargetDegrees, ringWaiting, known, shocksThisDispatch, secondsSinceContact, flinchCooldown, lookingAround, flinching}],
    /// bays: [{id, open, busy, pos}]}</c>.
    /// <c>lamp</c> is the lens Light <c>{enabled, active, intensity, hdIntensity, unit, layer, range, spotAngle, innerSpotAngle}</c>
    /// (null without a light; <c>hdIntensity</c> and <c>unit</c> come from its HDAdditionalLightData), <c>glow</c> the body glow light
    /// <c>{enabled, lumens, intensity, range, color: [r, g, b]}</c> (null until the first lit frame; <c>intensity</c> is the Unity Light value), <c>lensRed</c> whether the lens takes the
    /// chase red, and <c>scan</c> the scan node <c>{enabled, maxRange, minRange, rigidbody}</c>. Each
    /// <c>clips</c> entry is <c>{name, length, samples, frequency, channels}</c> of the loaded clip (null when not loaded).
    /// <c>chargesStarted</c>, <c>chargesCancelled</c> and <c>zapsFired</c> count the charge, cancel and zap cues this peer presented
    /// for the drone; <c>spottedBeeps</c>, <c>lostBeeps</c>, <c>hitBeeps</c> and <c>flinchBeeps</c> the event beeps it played, and
    /// <c>launchCues</c> the launch sound cues it received. <c>charging</c> (a charge runs) and <c>lastChargeCancel</c> (the
    /// DroneChargeCancel name of the last cancel, null before the first) are host-only.
    /// <c>blasted</c> is true once this peer ran the drone's death blast. <c>hitReactions</c> counts the non-lethal
    /// hit reactions this peer played for the drone. <c>lookingAround</c> (hovering and sweeping the lens where it lost its target)
    /// and <c>flinching</c> are replicated, so every peer reports them.
    /// Host-only (null on clients): <c>state</c>, <c>busy</c>, <c>holdDespawn</c>, <c>staggered</c>,
    /// <c>headDistance</c> (metres from the drone to its target's camera, 2 dp, null without a target) and <c>standoff</c>
    /// (the last chase standoff used, null before the first chase frame). <c>ringRank</c> (0 leads the drones chasing
    /// the same player), <c>ringOffsetDegrees</c> (the eased place angle from the leader's bearing, 1 dp), <c>ringTargetDegrees</c>
    /// (the place angle it eases toward) and <c>ringWaiting</c> (no ring place fits, so it waits behind the leader) are host-only
    /// and null while the drone is not chasing or is dead. <c>known</c> (the drone knew its target at its last sight check) is
    /// host-only and null outside the hunt states. <c>shocksThisDispatch</c>, <c>secondsSinceContact</c> (since the first contact
    /// this dispatch, 1 dp, null before it) and <c>flinchCooldown</c> (seconds until it may flinch again, 1 dp) are host-only.
    /// <c>target</c> is the allPlayerScripts index, null for none. <c>homeVent</c> is the RoundManager.allEnemyVents index a
    /// vent-launched drone returns to, null for a bay home; it is replicated, so a client reports it too.
    /// </summary>
    internal static class SecurityDronePilotSection
    {
        private const string SectionName = "cctvdrone";

        /// <summary>
        /// Registers the section, or logs at debug level and does nothing when the installed
        /// Y4NGZCore predates <c>PilotState</c>.
        /// </summary>
        internal static void TryRegister(ManualLogSource log)
        {
            try
            {
                RegisterCore();
            }
            catch (Exception e) when (e is TypeLoadException || e is MissingMethodException
                || e is MissingMemberException || e is System.IO.FileNotFoundException)
            {
                log.LogDebug("PilotState unavailable (older Y4NGZCore): " + e.GetType().Name);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void RegisterCore()
        {
            PilotState.Register(SectionName, Snapshot);
        }

        private static object Snapshot()
        {
            bool isHost = CctvNetworkRole.IsServer();

            IReadOnlyList<SecurityDroneAI> live = SecurityDroneAI.Live;
            var drones = new List<object>(live.Count);
            for (int i = 0; i < live.Count; i++)
            {
                SecurityDroneAI drone = live[i];
                if (drone == null)
                    continue;
                ulong target = drone.TargetPlayerIndex;
                float? headDistance = isHost ? drone.ServerHeadDistance : null;
                float standoff = drone.ServerStandoff;
                int ringRank = isHost ? drone.ServerRingRank : -1;
                bool ringed = ringRank >= 0;
                bool hunting = isHost && SecurityDroneHunt.IsHunt(drone.ServerState);
                float sinceContact = isHost ? drone.ServerSecondsSinceContact : float.NaN;
                drones.Add(new
                {
                    id = drone.DroneId,
                    slot = drone.FeedSlot,
                    state = isHost ? drone.ServerState.ToString() : null,
                    target = target == SecurityDroneAI.NoTarget ? null : (object)target,
                    homeVent = drone.HomeVentIndex >= 0 ? (object)drone.HomeVentIndex : null,
                    hp = drone.enemyHP,
                    chasing = drone.IsChasing,
                    dead = drone.IsDead,
                    blasted = drone.Blasted,
                    pos = drone.transform.position,
                    lamp = LampInfo(drone.Spotlight),
                    glow = GlowInfo(drone.BodyGlow),
                    lensRed = drone.LensRed,
                    scan = ScanInfo(drone.ScanNode),
                    chargesStarted = drone.ChargesStarted,
                    chargesCancelled = drone.ChargesCancelled,
                    zapsFired = drone.ZapsFired,
                    spottedBeeps = drone.SpottedBeeps,
                    lostBeeps = drone.LostBeeps,
                    hitBeeps = drone.HitBeeps,
                    flinchBeeps = drone.FlinchBeeps,
                    launchCues = drone.LaunchCues,
                    charging = isHost ? (object)drone.ServerCharging : null,
                    lastChargeCancel = isHost && drone.ServerLastChargeCancel != DroneChargeCancel.None
                        ? drone.ServerLastChargeCancel.ToString()
                        : null,
                    hitReactions = drone.HitReactions,
                    staggered = isHost ? (object)drone.ServerStaggered : null,
                    headDistance = headDistance.HasValue ? (object)Math.Round(headDistance.Value, 2) : null,
                    standoff = isHost && !float.IsNaN(standoff) ? (object)standoff : null,
                    ringRank = ringed ? (object)ringRank : null,
                    ringOffsetDegrees = ringed ? (object)Math.Round(drone.ServerRingOffsetDegrees, 1) : null,
                    ringTargetDegrees = ringed ? (object)Math.Round(drone.ServerRingTargetDegrees, 1) : null,
                    ringWaiting = ringed ? (object)drone.ServerRingWaiting : null,
                    known = hunting ? (object)drone.ServerKnowsTarget : null,
                    shocksThisDispatch = isHost ? (object)drone.ServerShocksThisDispatch : null,
                    secondsSinceContact = !float.IsNaN(sinceContact) ? (object)Math.Round(sinceContact, 1) : null,
                    flinchCooldown = isHost ? (object)Math.Round(drone.ServerFlinchCooldownSeconds, 1) : null,
                    lookingAround = drone.IsLookingAround,
                    flinching = drone.IsFlinching,
                });
            }

            IReadOnlyList<SecurityDroneBay> liveBays = SecurityDroneBay.Live;
            var bays = new List<object>(liveBays.Count);
            for (int i = 0; i < liveBays.Count; i++)
            {
                SecurityDroneBay bay = liveBays[i];
                if (bay == null)
                    continue;
                bays.Add(new
                {
                    id = bay.NetworkObjectId,
                    open = bay.IsOpen,
                    busy = isHost ? (object)bay.ServerBusy : null,
                    pos = bay.transform.position,
                });
            }

            return new
            {
                clips = new
                {
                    charge = ClipInfo(SecurityDroneAssets.ChargeClip),
                    laser = ClipInfo(SecurityDroneAssets.LaserClip),
                    chirpSpotted = ClipInfo(SecurityDroneAssets.ChirpSpottedClip),
                    chirpLost = ClipInfo(SecurityDroneAssets.ChirpLostClip),
                    chirpHit = ClipInfo(SecurityDroneAssets.ChirpHitClip),
                    powerup = ClipInfo(SecurityDroneAssets.PowerupClip),
                    bayLaunch = ClipInfo(SecurityDroneAssets.BayLaunchClip),
                },
                isHost,
                holdDespawn = isHost ? (object)SecurityDroneFleet.HoldDespawn : null,
                maxAlive = SecurityDroneSettings.MaxAlive,
                drones,
                bays,
            };
        }

        private static object LampInfo(Light light)
        {
            if (light == null)
                return null;
            HDAdditionalLightData hd = light.GetComponent<HDAdditionalLightData>();
            return new
            {
                enabled = light.enabled,
                active = light.gameObject.activeInHierarchy,
                intensity = light.intensity,
                hdIntensity = hd != null ? (object)hd.intensity : null,
                unit = hd != null ? hd.lightUnit.ToString() : null,
                layer = light.gameObject.layer,
                range = light.range,
                spotAngle = light.spotAngle,
                innerSpotAngle = light.innerSpotAngle,
            };
        }

        private static object GlowInfo(Light light)
        {
            if (light == null)
                return null;
            HDAdditionalLightData hd = light.GetComponent<HDAdditionalLightData>();
            Color color = light.color;
            return new
            {
                enabled = light.enabled,
                lumens = hd != null ? (object)hd.intensity : null,
                intensity = light.intensity,
                range = light.range,
                color = new[] { (float)Math.Round(color.r, 3), (float)Math.Round(color.g, 3), (float)Math.Round(color.b, 3) },
            };
        }

        private static object ScanInfo(ScanNodeProperties node)
        {
            if (node == null)
                return null;
            Collider collider = node.GetComponent<Collider>();
            return new
            {
                enabled = collider != null && collider.enabled,
                maxRange = node.maxRange,
                minRange = node.minRange,
                rigidbody = node.GetComponent<Rigidbody>() != null,
            };
        }

        private static object ClipInfo(AudioClip clip)
        {
            if (clip == null)
                return null;
            return new
            {
                name = clip.name,
                length = clip.length,
                samples = clip.samples,
                frequency = clip.frequency,
                channels = clip.channels,
            };
        }
    }
}
