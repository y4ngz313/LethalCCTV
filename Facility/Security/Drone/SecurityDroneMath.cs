using System;
using System.Collections.Generic;
using System.Globalization;
using UnityEngine;

namespace Y4NGZCompany.Facility.Security.Drone
{
    /// <summary>#1878 C6: the local camera shake a drone's blast gives, mapped to vanilla <c>ScreenShakeType</c>.</summary>
    internal enum DroneBlastShake
    {
        None,
        Small,
        Big
    }

    internal static class SecurityDroneMath
    {
        internal const float HoverHeightMeters = 2f;
        internal const float AvoidanceRadiusMeters = 0.45f;
        // #1878 D7: chase 6 -> 5 m/s, patrol 3 -> 2.5 m/s (DockSpeed and the bay timing are unchanged).
        internal const float ChaseSpeed = 5f;
        internal const float PatrolSpeed = 2.5f;
        // #1878 C8: the chase standoff. The drone keeps 2 m (0.8 m before) from the target's head, cut short to the
        // clear space when a wall is closer, never under 0.8 m. It holds still anywhere within ±0.15 m of the standoff
        // (1.85-2.15 m at the full standoff); outside that band it moves only to the nearest band edge, so it tracks a
        // walking player at the player's own pace with no back-and-forth. It backs off at most 2.5 m/s (slower than a
        // crouching or walking player) and closes in at ChaseSpeed.
        internal const float ChaseStandoffMeters = 2.0f;
        internal const float ChaseMinStandoffMeters = 0.8f;
        // The band's far edge plus one 20 fps frame of a walking player (4.6 / 20 = 0.23 m) is 2.38 m, inside the shock reach.
        internal const float ChaseHoldBandMeters = 0.15f;
        internal const float ChaseRetreatSpeed = 2.5f;
        // The shock reach grew with the standoff (1.2 -> 2.4 m), so it connects from anywhere in the hold band, and while
        // a player walks away from its far edge.
        internal const float ContactDistanceMeters = 2.4f;
        // The gap every flight sphere-cast keeps from what it hits.
        internal const float CastSkinMeters = 0.05f;
        // #1878 C7: a non-lethal hit staggers the drone: the host pushes it 0.75 m away from the attacker over 0.25 s
        // (ease-out) and holds it for 0.8 s in all; every peer wobbles the body, flickers the lamp, lens and LEDs for
        // 0.3 s, throws sparks and plays the hit sound.
        internal const float StaggerPushMeters = 0.75f;
        internal const float StaggerPushSeconds = 0.25f;
        internal const float StaggerSeconds = 0.8f;
        internal const float StaggerTiltDegrees = 25f;
        internal const float StaggerWobbleHz = 3.5f;
        internal const float HitFlickerSeconds = 0.3f;
        internal const float HitFlickerStepSeconds = 0.05f;
        internal const int HitSparkParticles = 12;
        // The wobble's exponential decay rate; a linear taper on top brings it to exactly 0 when the stagger or flinch ends.
        private const float StaggerTiltDecayPerSecond = 3f;
        // A flinch is the hit stagger's push and wobble, held for FlinchSeconds, without sparks, flicker or the metal hit sound (every
        // peer plays the hit beep instead). It comes from a lit flashlight within FlashlightFlinchMeters pointed within
        // FlashlightFlinchDegrees of the lens, or a shovel wind-up within ShovelFlinchMeters, each with a clear line, and not again
        // until FlinchCooldownSeconds after the last one ended.
        internal const float FlinchSeconds = 1f;
        internal const float FlinchCooldownSeconds = 4f;
        internal const float FlashlightFlinchMeters = 8f;
        internal const float FlashlightFlinchDegrees = 10f;
        internal const float ShovelFlinchMeters = 3f;
        // The lens gimbal's reach either side of rest.
        internal const float GimbalMaxPitchDegrees = 60f;
        internal const float GimbalMaxYawDegrees = 70f;
        // A drone looking around sweeps the lens LookAroundSweepDegrees either side of rest, one full sweep every
        // LookAroundSweepPeriodSeconds, tipped LookAroundPitchDegrees down.
        internal const float LookAroundSweepDegrees = 55f;
        internal const float LookAroundSweepPeriodSeconds = 2.5f;
        internal const float LookAroundPitchDegrees = 15f;
        // #1878 C9: drones keep apart. The drone is 0.98 m across its ducts and 0.45 m deep (docs/assets/41-security-drone.md:
        // bounds -0.49..0.49 x -0.22..0.226 m; the UCX_Body hitbox is 0.98 x 0.25 x 0.465 m), so at any yaw its flat outline fits a
        // 0.54 m circle about the pivot and two drones 1.08 m apart centre to centre can touch. No two come closer than 1.2 m, which
        // leaves 0.12 m of air at the worst yaw.
        internal const float MinDroneSeparationMeters = 1.2f;
        // #1904 S6: drones going home to one bay or vent queue. The leader flies to the home point; the follower at queue index k holds
        // where it is once within k × this of the home point, so neighbours in the queue hold 2 m apart on any bearing (over the minimum).
        internal const float HomeQueueSpacingMeters = 2.0f;
        // The ring round a chased player's head, in degrees from the leader's bearing. The leader (the lowest feed slot chasing that
        // player) holds 0 as in C8; the others take places 50 degrees apart, +50, -50, +100 and -100 (1.69 m apart at the 2 m standoff).
        internal const float RingSpacingDegrees = 50f;
        internal const int RingPlaceCount = 4;
        // The place of a drone that has no ring place that fits: it waits behind the leader, on the leader's bearing.
        internal const int RingWaitPlace = -1;
        // A drone's place angle turns toward a new place at most this fast (2.1 m/s round the 2 m ring), so no place snaps.
        internal const float RingEaseDegreesPerSecond = 60f;
        // A drone other than the leader holds still anywhere within 4 degrees of its place angle (0.14 m at 2 m), the angular twin of
        // the radial hold band, so a leader that drifts a little moves nobody.
        internal const float RingHoldBandDegrees = 4f;
        // A place whose bearing has less clear space than this from the head (a corridor or doorway wall) is clipped.
        internal const float RingMinPlaceStandoffMeters = 1.5f;
        // A place a drone already holds is kept until it falls this far short of either test, so a place at the edge of a fit does
        // not flip back and forth.
        internal const float RingKeepMarginMeters = 0.2f;
        // The farthest a holding drone sits from its place: the radial band, and the angular band at the full standoff's far edge (0.21 m).
        internal static readonly float RingHoldSlackMeters = HoldSlackMeters();
        // Two places this far apart keep the drones holding them MinDroneSeparationMeters apart anywhere in their bands (1.62 m).
        internal static readonly float RingPlaceClearanceMeters = MinDroneSeparationMeters + 2f * RingHoldSlackMeters;
        // A waiting drone holds at least this far from the head, so its band's near edge (2.55 m) is outside the 2.4 m shock reach.
        internal const float RingWaitMinRadiusMeters = ContactDistanceMeters + 2f * ChaseHoldBandMeters;
        // A drone closer than MinDroneSeparationMeters to one it gives way to is pushed apart at most this fast.
        internal const float SeparationPushSpeed = 1.5f;
        // A give-way cut that keeps less than this share of the planned step has stopped the drone; such time is not "no progress".
        internal const float GiveWayStallFraction = 0.25f;
        // Vanilla sends a drone's position only past its 0.35 m threshold, so two resting drones 1.2 m apart could show about 0.5 m
        // apart on a client. A drone coming to rest within RestSyncRangeMeters of another sends one sync once it sits more than
        // RestSyncMeters from the position clients last got.
        internal const float RestSyncMeters = 0.05f;
        internal const float RestSyncRangeMeters = MinDroneSeparationMeters + 0.7f;
        internal const float BayOpenLeadSeconds = 0.6f;
        internal const float BayCloseDelaySeconds = 1f;
        // The bay's open and close source and the launch one-shots (power-up and bay launch) share one range: linear to 32 m.
        internal const float BaySoundVolume = 0.9f;
        internal const float BaySoundMinDistanceMeters = 4f;
        internal const float BaySoundMaxDistanceMeters = 32f;
        // The charge and zap, every peer. The lens core's own emissive tint is multiplied up to ChargeLensGlowMultiplier at full
        // charge, and a point light in front of the lens ramps to ChargeLightLumens within ChargeLightRangeMeters. The zap pulses
        // that light to ZapLightLumens within ZapLightRangeMeters, draws a white additive beam BeamWidthMeters wide (emissive x
        // BeamEmissiveIntensity) from the lens to the target's chest and throws ZapSparkParticles white sparks there.
        internal const float ChargeLensGlowMultiplier = 8f;
        internal const float ChargeLightLumens = 150f;
        internal const float ChargeLightRangeMeters = 3f;
        internal const float ZapLightLumens = 1500f;
        internal const float ZapLightRangeMeters = 6f;
        internal const float BeamWidthMeters = 0.02f;
        internal const float BeamEmissiveIntensity = 4f;
        internal const int ZapSparkParticles = 10;
        // #1878 C6: the death is a short failure beat (lamp flicker, lens flicker, sparks, the animator's
        // shudder) that ends in a cosmetic mid-air blast. The host despawns after the blast plus a margin
        // that lets clients reach their own blast frame before the despawn arrives; the Core drops then.
        internal const float DeathBeatSeconds = 0.45f;
        internal const float DeathDespawnAfterBlastSeconds = 0.6f;
        internal static float DeathDespawnSeconds => DeathBeatSeconds + DeathDespawnAfterBlastSeconds;
        internal const float DeathFlickerStepSeconds = 0.05f;
        // The debris: the four fans and the lens per drone, at most 15 live at once across every drone.
        internal const int DebrisMaxPerDrone = 5;
        internal const int DebrisMaxLive = 15;
        internal const float DebrisLifetimeSeconds = 4f;
        internal const float DebrisSpeedMin = 3f;
        internal const float DebrisSpeedMax = 6f;
        internal const float DebrisUpwardBias = 0.6f;
        // The vanilla explosion effect is never destroyed by vanilla; 8 s covers its 5 s smoke.
        internal const float ExplosionEffectLifetimeSeconds = 8f;
        // Vanilla Landmine.SpawnExplosion shake bands (Landmine.cs:384-392): Big under 14 m, Small under 25 m.
        internal const float BlastShakeBigMeters = 14f;
        internal const float BlastShakeSmallMeters = 25f;

        // One entry per flicker step across the beat (9 steps of 0.05 s): an irregular failure pattern.
        private static readonly bool[] DeathFlickerPattern = { true, false, true, true, false, true, false, false, true };
        // One entry per hit flicker step (6 steps of 0.05 s): the lamp cuts out on impact, catches, cuts out again and
        // recovers; false is dark.
        private static readonly bool[] HitFlickerPattern = { false, true, false, false, true, true };
        // Spark bursts inside the beat, in seconds from its start.
        private static readonly float[] SparkBurstTimes = { 0f, 0.15f, 0.3f };

        internal const int DroneCoreMinValue = 40;
        internal const int DroneCoreMaxValue = 80;

        // The lens spotlight reads as a flashlight: every drone applies these values (shadows stay off) each time its lamp turns
        // on, so a value HDRP replaced after the instance was built never stays.
        internal const float SpotlightLumens = 1600f;
        internal const float SpotlightOuterAngleDegrees = 50f;
        internal const float SpotlightInnerPercent = 70f;
        internal const float SpotlightRangeMeters = 15f;

        // The body glow: a shadowless point light at the body's centre, on and off with the lens spotlight.
        internal const float BodyGlowLumens = 200f;
        internal const float BodyGlowRangeMeters = 3f;

        // The body glow light takes its colour from the replicated chase flag alone, so every peer and late joiner agrees: red on
        // the player, white otherwise. The spotlight stays white.
        internal static readonly Color ChaseRed = new Color(1f, 0.036f, 0.015f, 1f);

        internal static Color StateColor(bool chasing) => chasing ? ChaseRed : Color.white;

        // The lens core's own tints, linear HDR multipliers on the material's emissive (the space the material stores it in),
        // chosen by the same chase flag. White is dimmed so the lens off the player matches the red lens's brightness; the red's
        // green and blue whiten the hot core while the rim stays red.
        internal static readonly Color LensWhiteTint = new Color(0.6f, 0.6f, 0.6f, 1f);
        internal static readonly Color LensRedTint = new Color(4f, 0.55f, 0.25f, 1f);

        /// <summary>
        /// The lens core's emissive tint: black while the hit flicker darkens it, otherwise the material's own tint times the lens
        /// tint for the chase state times the charge glow (a multiplier of 1 or less is the material's own).
        /// </summary>
        internal static Color LensEmissive(Color baseEmissive, bool hitDark, bool chasing, float glowMultiplier) =>
            hitDark ? Color.black : baseEmissive * (chasing ? LensRedTint : LensWhiteTint) * Mathf.Max(1f, glowMultiplier);

        // The lens spotlight and the body glow are on for the drone's whole flight - launch, travel, search, return, hold, chase,
        // docking - and off once dead; a docked drone is despawned. The hit flicker cuts them with the hit pattern, and the death
        // beat flickers them with its own pattern until the blast. It derives from replicated state only, so every peer and late
        // joiner agrees.
        internal static bool LampsOn(bool dead, bool deathBeatRunning, bool blasted, float deathElapsed, bool hitFlickerRunning, float hitElapsed) =>
            deathBeatRunning && !blasted
                ? DeathLampOn(deathElapsed)
                : !dead && (!hitFlickerRunning || HitLampOn(hitElapsed));

        internal static bool DeathBlastDue(float elapsed) => elapsed >= DeathBeatSeconds;

        /// <summary>The lamp and lens during the death beat: a fixed on/off pattern in 0.05 s steps, off from the blast on.</summary>
        internal static bool DeathLampOn(float elapsed)
        {
            if (float.IsNaN(elapsed) || elapsed < 0f || elapsed >= DeathBeatSeconds)
                return false;
            int step = (int)(elapsed / DeathFlickerStepSeconds);
            return step < DeathFlickerPattern.Length && DeathFlickerPattern[step];
        }

        /// <summary>
        /// The spark bursts whose time falls in (previous, now]. Pass a negative <paramref name="previous"/> on the
        /// beat's first frame so the burst at 0 counts.
        /// </summary>
        internal static int SparkBurstsBetween(float previous, float now)
        {
            int count = 0;
            for (int i = 0; i < SparkBurstTimes.Length; i++)
            {
                float time = SparkBurstTimes[i];
                if (time > previous && time <= now && time < DeathBeatSeconds)
                    count++;
            }
            return count;
        }

        /// <summary>The local shake for a blast <paramref name="distanceMeters"/> away, as vanilla Landmine.cs:384-392.</summary>
        internal static DroneBlastShake BlastShake(float distanceMeters)
        {
            if (distanceMeters < BlastShakeBigMeters)
                return DroneBlastShake.Big;
            if (distanceMeters < BlastShakeSmallMeters)
                return DroneBlastShake.Small;
            return DroneBlastShake.None;
        }

        internal static bool IsContact(float distanceMeters) => distanceMeters <= ContactDistanceMeters;

        /// <summary>
        /// #1878 C8: the standoff that fits, from the clear distance along the bearing from the head (already minus the
        /// cast skin): the full standoff with room to spare, the gap when it is shorter, never under the minimum.
        /// </summary>
        internal static float ChaseStandoffFor(float freeDistance)
        {
            if (float.IsNaN(freeDistance) || float.IsInfinity(freeDistance))
                return ChaseStandoffMeters;
            return Math.Min(Math.Max(freeDistance, ChaseMinStandoffMeters), ChaseStandoffMeters);
        }

        /// <summary>
        /// The flat radius to hold, a dead zone around <paramref name="standoff"/>: the current radius anywhere inside the
        /// hold band (no radial motion), else the nearest band edge, so a drone outside the band follows the player at the
        /// player's own pace (the retreat capped by <see cref="ChaseRetreatSpeed"/>). A NaN or infinite radius gives the standoff.
        /// </summary>
        internal static float ChaseHoldRadius(float currentRadius, float standoff)
        {
            if (float.IsNaN(currentRadius) || float.IsInfinity(currentRadius))
                return standoff;
            return Math.Min(Math.Max(currentRadius, standoff - ChaseHoldBandMeters), standoff + ChaseHoldBandMeters);
        }

        /// <summary>The chase step speed: the slow retreat when the target radius is farther out, else the chase speed.</summary>
        internal static float ChaseStepSpeed(float currentRadius, float targetRadius)
        {
            return targetRadius > currentRadius + 0.01f ? ChaseRetreatSpeed : ChaseSpeed;
        }

        /// <summary>
        /// #1878 C9: ring place <paramref name="index"/> (0 to <see cref="RingPlaceCount"/> - 1) in degrees from the leader's bearing,
        /// in the fixed order +50, -50, +100, -100.
        /// </summary>
        internal static float RingPlaceDegrees(int index)
        {
            int step = index / 2 + 1;
            return (index % 2 == 0 ? step : -step) * RingSpacingDegrees;
        }

        /// <summary>
        /// #1878 C9: drone A ranks ahead of drone B: the lower feed slot, then the lower id. Among the drones chasing one player the
        /// one nobody ranks ahead of leads the ring; the rank is the number ranked ahead.
        /// </summary>
        internal static bool RanksAhead(int slotA, ulong idA, int slotB, ulong idB) => slotA != slotB ? slotA < slotB : idA < idB;

        /// <summary>
        /// #1878 C9: whether a flying drone gives way to another: to one ranked ahead of it, and to any drone that cannot give way itself
        /// (<see cref="CanGiveWay"/> false: <paramref name="otherGivesWay"/>). Of two flying drones that can, exactly one gives way.
        /// </summary>
        internal static bool GivesWayTo(int ownSlot, ulong ownId, int otherSlot, ulong otherId, bool otherGivesWay)
        {
            return !otherGivesWay || RanksAhead(otherSlot, otherId, ownSlot, ownId);
        }

        /// <summary>
        /// #1878 C9: whether a drone can give way to the drone near it: not while launching or docking (straight in or out of the bay),
        /// staggered, or, toward a drone of its own hunt nearer the player than it (<paramref name="pinnedInHunt"/>,
        /// <see cref="PinnedAgainst"/>), waiting where a wall has pinned it (<see cref="RingWaitPinned"/>: it holds where it is, and its
        /// push apart stops on the wall). Every drone near one that cannot give way gives way to it, so in a dead end the leader stops
        /// short of the pinned waiter instead of backing onto it.
        /// </summary>
        internal static bool CanGiveWay(bool launchingOrDocking, bool staggered, bool pinnedInHunt) => !launchingOrDocking && !staggered && !pinnedInHunt;

        /// <summary>
        /// #1878 C9: whether a pinned waiter (<paramref name="pinned"/>) is pinned against the drone deciding: it sits farther from
        /// their player's head, flat (<paramref name="pinnedRadius"/>), than that drone (<paramref name="ownRadius"/>), so it is
        /// between that drone and the wall that pins it. A drone farther out than the waiter (a new leader joining from behind it) is
        /// not backing onto it: the waiter gives way to it as usual and is pushed toward the player out of its way. A NaN radius is
        /// not pinned against.
        /// </summary>
        internal static bool PinnedAgainst(bool pinned, float ownRadius, float pinnedRadius) => pinned && pinnedRadius > ownRadius;

        /// <summary>
        /// #1904 S6: two drones are in one home queue: both are going home, holding or docking (<paramref name="homingA"/>,
        /// <paramref name="homingB"/>) to the same home, the same vent or (with no vent) the same bay. A bay id of 0 is no bay; a vent
        /// index below 0 is no vent. Drones with one home that are not both on the way home keep apart by the usual rules.
        /// </summary>
        internal static bool SameHomeQueue(ulong bayA, int ventA, bool homingA, ulong bayB, int ventB, bool homingB)
        {
            if (!homingA || !homingB)
                return false;
            if (ventA >= 0 || ventB >= 0)
                return ventA == ventB;
            return bayA != 0UL && bayA == bayB;
        }

        /// <summary>
        /// #1904 S6: drone A ranks ahead of drone B in their home queue: a docking drone first; then the drone already leading the
        /// queue (<paramref name="leadA"/>, kept while it stays in the queue, so the lead never flips while both approach); then the one
        /// nearer its home point; then the lower id. A NaN distance counts as infinitely far. A drone's queue index is the number of
        /// drones of its queue ranked ahead of it; index 0 leads.
        /// </summary>
        internal static bool HomeQueueRanksAhead(bool dockingA, bool leadA, float distanceA, ulong idA, bool dockingB, bool leadB, float distanceB,
            ulong idB)
        {
            if (dockingA != dockingB)
                return dockingA;
            if (leadA != leadB)
                return leadA;
            float a = float.IsNaN(distanceA) ? float.PositiveInfinity : distanceA;
            float b = float.IsNaN(distanceB) ? float.PositiveInfinity : distanceB;
            if (a != b)
                return a < b;
            return idA < idB;
        }

        /// <summary>#1904 S6: how far from the home point the drone at queue <paramref name="index"/> holds: 0 for the leader, which flies to the home point; index × <see cref="HomeQueueSpacingMeters"/> for a follower.</summary>
        internal static float HomeQueueHoldMeters(int index) => index > 0 ? index * HomeQueueSpacingMeters : 0f;

        /// <summary>
        /// #1904 S6: whether the drone at queue <paramref name="index"/>, <paramref name="homeDistance"/> from its home point, holds where it
        /// is: a follower within <see cref="HomeQueueHoldMeters"/>. The leader never holds short of the home point; a NaN distance flies on.
        /// </summary>
        internal static bool HomeQueueHolds(int index, float homeDistance) => index > 0 && homeDistance <= HomeQueueHoldMeters(index);

        /// <summary>
        /// #1904 S6: whether a drone gives way to another drone of its home queue (<see cref="SameHomeQueue"/>), and whether it may not close
        /// on it (<paramref name="hard"/>, <see cref="HoldsBackFrom"/>). The leader (<paramref name="ownLeads"/>) gives way to none of its
        /// followers, so none holds it off the home point or its dock. To a follower its leader (<paramref name="otherLeads"/>) is a drone that
        /// cannot give way, so the follower gives way to it and never closes on it inside the minimum. Two followers give way as any two
        /// drones do (<see cref="GivesWayTo"/>; <paramref name="otherCanGiveWay"/> is <see cref="CanGiveWay"/> for the other drone).
        /// </summary>
        internal static bool GivesWayInHomeQueue(bool ownLeads, bool otherLeads, int ownSlot, ulong ownId, int otherSlot, ulong otherId,
            bool otherCanGiveWay, out bool hard)
        {
            bool otherGivesWay = otherCanGiveWay && !otherLeads;
            hard = HoldsBackFrom(false, otherGivesWay);
            return !ownLeads && GivesWayTo(ownSlot, ownId, otherSlot, otherId, otherGivesWay);
        }

        /// <summary>
        /// #1878 C9: whether a drone giving way to another may not close on it (<see cref="LimitApproach"/>) rather than only being
        /// pushed apart: within one hunt (<paramref name="sameHunt"/>: both travelling to, chasing or searching for the same player)
        /// and toward a drone that cannot give way itself (<see cref="CanGiveWay"/>). Between other drones only the push
        /// applies, so a drone squeezes past another in a narrow corridor instead of stopping behind it.
        /// </summary>
        internal static bool HoldsBackFrom(bool sameHunt, bool otherGivesWay) => sameHunt || !otherGivesWay;

        /// <summary>#1878 C9: a give-way cut that kept <paramref name="kept"/> metres of a <paramref name="planned"/> step stopped the drone.</summary>
        internal static bool GiveWayStalls(float planned, float kept) => planned > 0f && !(kept >= planned * GiveWayStallFraction);

        /// <summary>The signed turn from <paramref name="from"/> to <paramref name="to"/>, in (-180, 180] degrees.</summary>
        internal static float DeltaDegrees(float from, float to)
        {
            double delta = ((double)to - from) % 360.0;
            if (delta > 180.0)
                delta -= 360.0;
            else if (delta <= -180.0)
                delta += 360.0;
            return (float)delta;
        }

        /// <summary>
        /// #1878 C9: a drone's place angle one frame on: <paramref name="current"/> turned toward <paramref name="target"/> the shorter
        /// way round by at most <see cref="RingEaseDegreesPerSecond"/> × <paramref name="dt"/>, in (-180, 180]. A NaN or infinite
        /// current starts at the target; no time gives no turn.
        /// </summary>
        internal static float EaseRingOffset(float current, float target, float dt)
        {
            if (float.IsNaN(current) || float.IsInfinity(current))
                return DeltaDegrees(0f, target);
            if (!(dt > 0f))
                return DeltaDegrees(0f, current);
            float delta = DeltaDegrees(current, target);
            float limit = RingEaseDegreesPerSecond * dt;
            if (Math.Abs(delta) <= limit)
                return DeltaDegrees(0f, target);
            return DeltaDegrees(0f, current + (delta > 0f ? limit : -limit));
        }

        /// <summary>
        /// #1878 C9: the angle a drone other than the leader holds, as <see cref="ChaseHoldRadius"/> does along the bearing: its own
        /// angle <paramref name="actual"/>, returned unchanged, while within <see cref="RingHoldBandDegrees"/> of its place angle
        /// <paramref name="eased"/>, else the nearer band edge. A NaN or infinite angle gives the place angle.
        /// </summary>
        internal static float RingHoldDegrees(float actual, float eased)
        {
            if (float.IsNaN(actual) || float.IsInfinity(actual))
                return eased;
            float delta = DeltaDegrees(eased, actual);
            if (Math.Abs(delta) <= RingHoldBandDegrees)
                return actual;
            return DeltaDegrees(0f, eased + (delta > 0f ? RingHoldBandDegrees : -RingHoldBandDegrees));
        }

        /// <summary>#1878 C9: the distance between two places round one head, each in degrees from the leader's bearing and a flat radius.</summary>
        internal static float RingPlaceDistance(float degreesA, float radiusA, float degreesB, float radiusB)
        {
            double turn = DeltaDegrees(degreesA, degreesB) * Math.PI / 180.0;
            double squared = (double)radiusA * radiusA + (double)radiusB * radiusB - 2.0 * radiusA * radiusB * Math.Cos(turn);
            return (float)Math.Sqrt(Math.Max(squared, 0.0));
        }

        /// <summary>
        /// #1878 C9: the least flat radius at which a place at <paramref name="degrees"/> keeps <see cref="RingPlaceClearanceMeters"/>
        /// from an earlier drone's place, passing behind it (farther from the head, never between it and the player); 0 when every
        /// radius does, or for a NaN input.
        /// </summary>
        internal static float RingClearRadius(float degrees, float otherDegrees, float otherRadius)
        {
            if (float.IsNaN(degrees) || float.IsNaN(otherDegrees) || !(otherRadius > 0f) || float.IsInfinity(otherRadius))
                return 0f;
            double turn = DeltaDegrees(otherDegrees, degrees) * Math.PI / 180.0;
            double along = otherRadius * Math.Cos(turn);
            double across = otherRadius * Math.Sin(turn);
            double clearance = RingPlaceClearanceMeters;
            if (Math.Abs(across) >= clearance)
                return 0f;
            return (float)Math.Max(0.0, along + Math.Sqrt(clearance * clearance - across * across));
        }

        /// <summary>
        /// #1878 C9: the radius a place at <paramref name="degrees"/> asks for: the chase standoff, pushed out past every earlier drone's
        /// place it would come within <see cref="RingPlaceClearanceMeters"/> of (so a drone moving between places goes round behind the
        /// others), and for a waiting drone at least <see cref="RingWaitMinRadiusMeters"/>. With no earlier drone it is the chase standoff.
        /// </summary>
        internal static float RingWantedRadius(float degrees, float[] earlierDegrees, float[] earlierRadii, int earlierCount, bool waiting)
        {
            float wanted = waiting ? Math.Max(ChaseStandoffMeters, RingWaitMinRadiusMeters) : ChaseStandoffMeters;
            for (int i = 0; i < earlierCount; i++)
                wanted = Math.Max(wanted, RingClearRadius(degrees, earlierDegrees[i], earlierRadii[i]));
            return wanted;
        }

        /// <summary>
        /// #1878 C9: a place's radius, from the clear distance along its bearing from the head (already minus the cast skin): the
        /// <paramref name="wantedMeters"/> with room to spare, the gap when it is shorter, never under the C8 minimum. With the chase
        /// standoff wanted it equals <see cref="ChaseStandoffFor"/>.
        /// </summary>
        internal static float RingStandoffFor(float freeDistance, float wantedMeters)
        {
            if (float.IsNaN(freeDistance) || float.IsInfinity(freeDistance))
                return wantedMeters;
            return Math.Min(Math.Max(freeDistance, ChaseMinStandoffMeters), wantedMeters);
        }

        /// <summary>
        /// #1878 C9: whether a waiting drone whose place a wall cut to <paramref name="cutRadius"/> (at <paramref name="degrees"/> from
        /// the leader's bearing) holds where it is instead of closing in: when the cut place is nearer the head than
        /// <see cref="RingWaitMinRadiusMeters"/> (inside the shock reach) or nearer than <see cref="RingPlaceClearanceMeters"/> to the
        /// place of a drone ranked ahead (the leader's point, or a drone waiting ahead). The uncut waiting place from
        /// <see cref="RingWantedRadius"/> against the same earlier places never holds. A NaN radius holds.
        /// </summary>
        internal static bool RingWaitHolds(float degrees, float cutRadius, float[] earlierDegrees, float[] earlierRadii, int earlierCount)
        {
            if (!(cutRadius >= RingWaitMinRadiusMeters - 1e-4f))
                return true;
            for (int i = 0; i < earlierCount; i++)
            {
                if (RingPlaceDistance(degrees, cutRadius, earlierDegrees[i], earlierRadii[i]) < RingPlaceClearanceMeters - 1e-3f)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// #1878 C9: whether a drone waiting behind the leader (<paramref name="waiting"/>) is pinned: a wall cut its waiting place
        /// (<paramref name="standoff"/>, short of <paramref name="wanted"/>) and <see cref="RingWaitHolds"/> keeps it from closing in,
        /// so it holds where it is. A pinned waiter cannot give way to its own hunt (<see cref="CanGiveWay"/>).
        /// </summary>
        internal static bool RingWaitPinned(bool waiting, float standoff, float wanted, float degrees, float[] earlierDegrees, float[] earlierRadii,
            int earlierCount)
        {
            return waiting && standoff < wanted && RingWaitHolds(degrees, standoff, earlierDegrees, earlierRadii, earlierCount);
        }

        /// <summary>
        /// #1878 C9: whether a ring place fits: its bearing gives at least <see cref="RingMinPlaceStandoffMeters"/> of standoff
        /// (<paramref name="fitStandoff"/>, the C8 head sphere-cast along it) and, at that standoff, it is at least
        /// <see cref="RingPlaceClearanceMeters"/> from every earlier-ranked drone's place. A place the drone already holds
        /// (<paramref name="held"/>) passes up to <see cref="RingKeepMarginMeters"/> short of either test.
        /// </summary>
        internal static bool RingPlaceFits(float degrees, float fitStandoff, float[] earlierDegrees, float[] earlierRadii, int earlierCount, bool held)
        {
            float margin = held ? RingKeepMarginMeters : 0f;
            if (!(fitStandoff >= RingMinPlaceStandoffMeters - margin))
                return false;
            for (int i = 0; i < earlierCount; i++)
            {
                if (!(RingPlaceDistance(degrees, fitStandoff, earlierDegrees[i], earlierRadii[i]) >= RingPlaceClearanceMeters - margin))
                    return false;
            }
            return true;
        }

        /// <summary>
        /// #1878 C9: the ring place a drone ranked behind the leader takes: the place it holds (<paramref name="heldPlace"/>) while
        /// that still fits; else the fitting place nearest its place angle <paramref name="currentDegrees"/>, equal turns going to
        /// the earlier place in the order +50, -50, +100, -100; else <see cref="RingWaitPlace"/>. <paramref name="fitStandoffs"/>
        /// holds each place's fitted standoff; the earlier arrays hold the places (targets) of the drones ranked ahead.
        /// </summary>
        internal static int ChooseRingPlace(int heldPlace, float currentDegrees, float[] fitStandoffs, float[] earlierDegrees, float[] earlierRadii,
            int earlierCount)
        {
            if (heldPlace >= 0 && heldPlace < RingPlaceCount
                && RingPlaceFits(RingPlaceDegrees(heldPlace), fitStandoffs[heldPlace], earlierDegrees, earlierRadii, earlierCount, held: true))
            {
                return heldPlace;
            }

            int best = RingWaitPlace;
            float bestTurn = float.PositiveInfinity;
            for (int i = 0; i < RingPlaceCount; i++)
            {
                float degrees = RingPlaceDegrees(i);
                if (!RingPlaceFits(degrees, fitStandoffs[i], earlierDegrees, earlierRadii, earlierCount, held: false))
                    continue;
                float turn = float.IsNaN(currentDegrees) || float.IsInfinity(currentDegrees) ? 0f : Math.Abs(DeltaDegrees(currentDegrees, degrees));
                if (turn < bestTurn - 1e-3f)
                {
                    best = i;
                    bestTurn = turn;
                }
            }
            return best;
        }

        /// <summary>
        /// #1878 C9: a drone near another (<paramref name="dx"/>, <paramref name="dy"/>, <paramref name="dz"/> from the other to it):
        /// true while their centres are closer than <see cref="MinDroneSeparationMeters"/> plus <paramref name="reach"/> (this frame's
        /// step), with the flat unit direction away from the other and the gap (centre distance minus the minimum, negative inside it).
        /// Drones level with each other (under 1 mm apart flat) part along <paramref name="sideX"/>/<paramref name="sideZ"/>.
        /// </summary>
        internal static bool SeparationFrom(float dx, float dy, float dz, float sideX, float sideZ, float reach,
            out float awayX, out float awayZ, out float gap)
        {
            awayX = 0f;
            awayZ = 0f;
            gap = float.PositiveInfinity;
            float distance = (float)Math.Sqrt((double)dx * dx + (double)dy * dy + (double)dz * dz);
            if (!(distance < MinDroneSeparationMeters + (reach > 0f ? reach : 0f)))
                return false;
            float flat = (float)Math.Sqrt((double)dx * dx + (double)dz * dz);
            if (flat >= 1e-3f)
            {
                awayX = dx / flat;
                awayZ = dz / flat;
            }
            else
            {
                float side = (float)Math.Sqrt((double)sideX * sideX + (double)sideZ * sideZ);
                if (!(side > 1e-6f))
                    return false;
                awayX = sideX / side;
                awayZ = sideZ / side;
            }
            gap = distance - MinDroneSeparationMeters;
            return true;
        }

        /// <summary>
        /// #1878 C9: cuts the part of a flat step that closes on a drone being given way to, so the step ends no nearer to it than
        /// <see cref="MinDroneSeparationMeters"/> (<paramref name="gap"/> as from <see cref="SeparationFrom"/>; inside the minimum
        /// it closes in not at all). The rest of the step, sideways or away, is kept.
        /// </summary>
        internal static void LimitApproach(ref float moveX, ref float moveZ, float awayX, float awayZ, float gap)
        {
            float closing = -(moveX * awayX + moveZ * awayZ);
            float allowed = gap > 0f ? gap : 0f;
            if (!(closing > allowed))
                return;
            float cut = closing - allowed;
            moveX += cut * awayX;
            moveZ += cut * awayZ;
        }

        /// <summary>
        /// #1878 C9: adds the flat push away from one drone being given way to: nothing at or beyond the minimum, else the shortfall
        /// along the away direction.
        /// </summary>
        internal static void AddSeparationPush(float awayX, float awayZ, float gap, ref float pushX, ref float pushZ)
        {
            if (!(gap < 0f))
                return;
            pushX -= awayX * gap;
            pushZ -= awayZ * gap;
        }

        /// <summary>#1878 C9: this frame's share of a push <paramref name="length"/> long: at most <see cref="SeparationPushSpeed"/> × dt, never negative.</summary>
        internal static float SeparationStep(float length, float dt)
        {
            if (!(length > 0f) || !(dt > 0f))
                return 0f;
            return Math.Min(length, SeparationPushSpeed * dt);
        }

        private static float HoldSlackMeters()
        {
            double tangential = (ChaseStandoffMeters + ChaseHoldBandMeters) * Math.Sin(RingHoldBandDegrees * Math.PI / 180.0);
            return (float)Math.Sqrt((double)ChaseHoldBandMeters * ChaseHoldBandMeters + tangential * tangential);
        }

        /// <summary>#1878 C7: how far the stagger push has gone, 0 to 1, easing out over <see cref="StaggerPushSeconds"/>.</summary>
        internal static float StaggerPushProgress(float elapsed)
        {
            if (float.IsNaN(elapsed) || elapsed <= 0f)
                return 0f;
            if (elapsed >= StaggerPushSeconds)
                return 1f;
            float remaining = 1f - elapsed / StaggerPushSeconds;
            return 1f - remaining * remaining;
        }

        /// <summary>Whether a stagger or flinch <paramref name="seconds"/> long still runs <paramref name="elapsed"/> after it began.</summary>
        internal static bool StaggerActive(float elapsed, float seconds) => elapsed >= 0f && elapsed < seconds;

        /// <summary>
        /// The body tilt away from the attacker, in signed degrees, of a stagger or flinch <paramref name="seconds"/> long: a damped
        /// wobble that starts at the full tilt, decays and is exactly 0 from <paramref name="seconds"/> on (and for negative or NaN input).
        /// </summary>
        internal static float StaggerTiltAt(float elapsed, float seconds)
        {
            if (!StaggerActive(elapsed, seconds))
                return 0f;
            double envelope = Math.Exp(-StaggerTiltDecayPerSecond * elapsed) * (1.0 - elapsed / seconds);
            return (float)(StaggerTiltDegrees * envelope * Math.Cos(2.0 * Math.PI * StaggerWobbleHz * elapsed));
        }

        /// <summary>A hit staggers, and a flinch can start, in every state but launching and docking.</summary>
        internal static bool CanStagger(DroneState state) => state != DroneState.Launching && state != DroneState.Docking;

        /// <summary>Seconds until the drone may flinch again, <see cref="FlinchCooldownSeconds"/> after the last flinch ended; never negative.</summary>
        internal static float FlinchCooldownLeft(float now, float lastFlinchEnded)
        {
            float left = lastFlinchEnded + FlinchCooldownSeconds - now;
            return left > 0f ? left : 0f;
        }

        /// <summary>A drone may flinch when it could stagger, is neither staggered nor flinching, and its cooldown is over.</summary>
        internal static bool CanFlinch(DroneState state, bool staggered, bool flinching, float now, float lastFlinchEnded)
        {
            return CanStagger(state) && !staggered && !flinching && FlinchCooldownLeft(now, lastFlinchEnded) <= 0f;
        }

        /// <summary>
        /// A flashlight can flinch the drone only lit and within <see cref="FlashlightFlinchMeters"/> of the lens; the drone tests the
        /// aim and the line only then.
        /// </summary>
        internal static bool FlashlightInReach(bool lit, float distanceMeters) => lit && distanceMeters <= FlashlightFlinchMeters;

        /// <summary>
        /// A lit flashlight flinches the drone from within <see cref="FlashlightFlinchMeters"/> of the lens, its holder's view within
        /// <see cref="FlashlightFlinchDegrees"/> of the lens, with a clear line.
        /// </summary>
        internal static bool FlashlightFlinches(bool lit, float distanceMeters, float angleDegrees, bool lineClear)
        {
            return FlashlightInReach(lit, distanceMeters) && lineClear && angleDegrees <= FlashlightFlinchDegrees;
        }

        /// <summary>A shovel wind-up flinches the drone from within <see cref="ShovelFlinchMeters"/> of the lens, with a clear line.</summary>
        internal static bool ShovelFlinches(float distanceMeters, bool lineClear) => lineClear && distanceMeters <= ShovelFlinchMeters;

        /// <summary>
        /// The lens yaw, in degrees from rest, <paramref name="elapsed"/> seconds into looking around: a sine of
        /// <see cref="LookAroundSweepDegrees"/> and <see cref="LookAroundSweepPeriodSeconds"/>, 0 at the start (and for negative, NaN or
        /// infinite input), never past <see cref="GimbalMaxYawDegrees"/>.
        /// </summary>
        internal static float LookAroundYawDegrees(float elapsed)
        {
            if (!(elapsed > 0f) || float.IsInfinity(elapsed))
                return 0f;
            double yaw = LookAroundSweepDegrees * Math.Sin(2.0 * Math.PI * elapsed / LookAroundSweepPeriodSeconds);
            return (float)Math.Max(-GimbalMaxYawDegrees, Math.Min(GimbalMaxYawDegrees, yaw));
        }

        /// <summary>
        /// The mask a drone flies and looks through: the vanilla room mask (<paramref name="roomMask"/>) plus the interactable layer
        /// (<paramref name="interactableLayer"/>, ignored when negative), where closed doors are, so a door stops both.
        /// </summary>
        internal static int FlightMask(int roomMask, int interactableLayer) => roomMask | (interactableLayer >= 0 ? 1 << interactableLayer : 0);

        /// <summary>The lamp, lens and LEDs during the hit flicker: a fixed pattern in 0.05 s steps, on outside the window.</summary>
        internal static bool HitLampOn(float elapsed)
        {
            if (float.IsNaN(elapsed) || elapsed < 0f || elapsed >= HitFlickerSeconds)
                return true;
            int step = (int)(elapsed / HitFlickerStepSeconds);
            return step >= HitFlickerPattern.Length || HitFlickerPattern[step];
        }

        /// <summary>
        /// This frame's push step, cut to stop the cast skin short of a hit <paramref name="freeDistance"/> away; NaN
        /// means the cast hit nothing. Never negative.
        /// </summary>
        internal static float ClampPushStep(float wanted, float freeDistance)
        {
            if (!(wanted > 0f))
                return 0f;
            if (float.IsNaN(freeDistance))
                return wanted;
            return Math.Max(0f, Math.Min(wanted, freeDistance - CastSkinMeters));
        }

        internal static int AcquireSlot(IReadOnlyCollection<int> occupied, int maxAlive)
        {
            ICollection<int> collection = occupied as ICollection<int>;
            for (int i = 0; i < maxAlive; i++)
            {
                int slot = i + 1;
                bool taken = collection != null ? collection.Contains(slot) : ContainsSlot(occupied, slot);
                if (!taken)
                    return slot;
            }
            return 0;
        }

        private static bool ContainsSlot(IReadOnlyCollection<int> occupied, int slot)
        {
            foreach (int used in occupied)
            {
                if (used == slot)
                    return true;
            }
            return false;
        }

        internal static string FeedLabel(int slot) => "DRONE " + slot.ToString(CultureInfo.InvariantCulture);

        internal static int DamageForHit(int force, bool fromShotgun, int currentHp)
        {
            return fromShotgun ? Math.Max(currentHp, 1) : Math.Max(1, force);
        }
    }
}
