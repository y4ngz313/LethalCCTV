using System;

namespace Y4NGZCompany.Facility.Security.Drone
{
    /// <summary>Why a running charge ended without a zap. The first seven come from the host's per-frame hold check.</summary>
    internal enum DroneChargeCancel
    {
        None,
        LostTarget,
        LineBlocked,
        OutOfReach,
        Flinching,
        Staggered,
        RingWaiting,
        Retarget,
        ReturnHome,
        Dock,
        Hold,
        Death,
        Despawn
    }

    /// <summary>What one host frame did to the charge.</summary>
    internal enum DroneChargeStep
    {
        Idle,
        Charging,
        Fire,
        Cancelled
    }

    /// <summary>
    /// Host: one drone's charge and zap timing, free of Unity. A charge starts when the hunt allows a shock, holds while every shock
    /// condition that can change during it still holds, and zaps <see cref="ChargeSeconds"/> later. Any cancel re-arms after
    /// <see cref="RearmSeconds"/>; Shock Interval Seconds runs zap to zap.
    /// </summary>
    internal sealed class SecurityDroneZap
    {
        internal const float ChargeSeconds = 0.5f;
        internal const float RearmSeconds = 1f;
        internal const float BeamSeconds = 0.2f;
        // The bundle's Shock clip; the zap holds the LensFlash star at 0 this long.
        internal const float ShockClipSeconds = 0.4f;

        private bool _charging;
        private ulong _target;
        private float _fireAt;
        private float _rearmAt = float.NegativeInfinity;
        private float _nextZapAt = float.NegativeInfinity;
        private DroneChargeCancel _lastCancel;

        internal bool Charging => _charging;

        /// <summary>The allPlayerScripts index the running (or last) charge aims at.</summary>
        internal ulong Target => _target;

        /// <summary>Why the last charge was cancelled; None until the first cancel.</summary>
        internal DroneChargeCancel LastCancel => _lastCancel;

        /// <summary>
        /// No charge runs, the re-arm after the last cancel is over, and the charge would zap no earlier than Shock Interval Seconds
        /// after the last zap (it may start <see cref="ChargeSeconds"/> before the interval ends).
        /// </summary>
        internal bool MayStart(float now) => !_charging && now >= _rearmAt && now + ChargeSeconds >= _nextZapAt;

        internal void Start(ulong target, float now)
        {
            _charging = true;
            _target = target;
            _fireAt = now + ChargeSeconds;
        }

        /// <summary>
        /// The first reason a running charge no longer holds, checked every host frame; None while it holds. In order: no longer
        /// hunting the charge's target or the target invalid (LostTarget), no clear line from the lens to the head (LineBlocked),
        /// out of contact distance (OutOfReach), flinching, staggered, waiting behind the ring leader (RingWaiting).
        /// </summary>
        internal static DroneChargeCancel HoldCause(bool huntingTarget, bool targetValid, bool lineClear, bool contact,
            bool flinching, bool staggered, bool ringWaiting)
        {
            if (!huntingTarget || !targetValid)
                return DroneChargeCancel.LostTarget;
            if (!lineClear)
                return DroneChargeCancel.LineBlocked;
            if (!contact)
                return DroneChargeCancel.OutOfReach;
            if (flinching)
                return DroneChargeCancel.Flinching;
            if (staggered)
                return DroneChargeCancel.Staggered;
            if (ringWaiting)
                return DroneChargeCancel.RingWaiting;
            return DroneChargeCancel.None;
        }

        /// <summary>
        /// One host frame: Idle with no charge running; Cancelled (re-armed <see cref="RearmSeconds"/> from now) for a hold
        /// <paramref name="cause"/>; Charging before <see cref="ChargeSeconds"/>; else Fire, which counts the shock in
        /// <paramref name="hunt"/> and starts the next Shock Interval Seconds.
        /// </summary>
        internal DroneChargeStep Step(DroneChargeCancel cause, float now, float shockIntervalSeconds, SecurityDroneHunt hunt, int shocksPerDispatch)
        {
            if (!_charging)
                return DroneChargeStep.Idle;
            if (cause != DroneChargeCancel.None)
            {
                Cancel(cause, now);
                return DroneChargeStep.Cancelled;
            }
            if (now < _fireAt)
                return DroneChargeStep.Charging;
            _charging = false;
            _nextZapAt = now + shockIntervalSeconds;
            hunt.CountShock(shocksPerDispatch, now);
            return DroneChargeStep.Fire;
        }

        /// <summary>Ends a running charge without a zap (retarget, return home, dock, hold, death, despawn); false when none runs.</summary>
        internal bool Cancel(DroneChargeCancel cause, float now)
        {
            if (!_charging)
                return false;
            _charging = false;
            _rearmAt = now + RearmSeconds;
            _lastCancel = cause;
            return true;
        }
    }

    /// <summary>
    /// Every peer: what the charge and zap show this frame, from the cues this peer received. A new instance (spawn, late join)
    /// shows nothing.
    /// </summary>
    internal sealed class SecurityDroneZapView
    {
        private bool _charging;
        private float _chargeElapsed;
        private float _zapElapsed = float.PositiveInfinity;

        internal bool ChargeShowing => _charging;

        /// <summary>0 to 1 over <see cref="SecurityDroneZap.ChargeSeconds"/>, holding 1 until the zap or cancel; 0 with no charge.</summary>
        internal float ChargeProgress => _charging ? Math.Min(_chargeElapsed / SecurityDroneZap.ChargeSeconds, 1f) : 0f;

        /// <summary>The beam shows for <see cref="SecurityDroneZap.BeamSeconds"/> from the zap.</summary>
        internal bool BeamShowing => _zapElapsed < SecurityDroneZap.BeamSeconds;

        /// <summary>1 at the zap, falling linearly to 0 at <see cref="SecurityDroneZap.BeamSeconds"/>; 0 otherwise.</summary>
        internal float Pulse => BeamShowing ? 1f - _zapElapsed / SecurityDroneZap.BeamSeconds : 0f;

        /// <summary>The LensFlash star stays hidden for <see cref="SecurityDroneZap.ShockClipSeconds"/> from the zap.</summary>
        internal bool HidesLensStar => _zapElapsed < SecurityDroneZap.ShockClipSeconds;

        /// <summary>(Re)starts the charge.</summary>
        internal void Charge()
        {
            _charging = true;
            _chargeElapsed = 0f;
        }

        /// <summary>Ends the charge; true when one was showing.</summary>
        internal bool Cancel()
        {
            bool showing = _charging;
            _charging = false;
            _chargeElapsed = 0f;
            return showing;
        }

        /// <summary>Ends the charge and starts the beam, the pulse and the star hold.</summary>
        internal void Zap()
        {
            _charging = false;
            _chargeElapsed = 0f;
            _zapElapsed = 0f;
        }

        internal void Tick(float dt)
        {
            if (!(dt > 0f))
                return;
            if (_charging)
                _chargeElapsed += dt;
            if (_zapElapsed < SecurityDroneZap.ShockClipSeconds)
                _zapElapsed += dt;
        }

        /// <summary>Death, hidden remains and teardown: everything off.</summary>
        internal void Clear()
        {
            _charging = false;
            _chargeElapsed = 0f;
            _zapElapsed = float.PositiveInfinity;
        }
    }
}
