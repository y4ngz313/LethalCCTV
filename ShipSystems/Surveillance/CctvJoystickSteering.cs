using UnityEngine;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// When the operator's machine sends its steering direction to the other players: at once on a
    /// change (at most every <see cref="SendIntervalSeconds"/>), and otherwise every
    /// <see cref="HeartbeatSeconds"/> while the mouse steers a camera, so a held direction keeps
    /// arriving. A direction travels as one signed byte per axis.
    /// </summary>
    internal sealed class CctvJoystickSendGate
    {
        internal const float SendIntervalSeconds = 1f / 12f;
        internal const float HeartbeatSeconds = 1f;

        private float _nextSendAt;
        private float _nextHeartbeatAt;
        private sbyte _lastX = sbyte.MaxValue;
        private sbyte _lastY = sbyte.MaxValue;

        /// <summary>A new station session: its first direction sends as a change.</summary>
        internal void Reset()
        {
            _lastX = sbyte.MaxValue;
            _lastY = sbyte.MaxValue;
        }

        internal bool TryTake(float now, Vector2 direction, out sbyte x, out sbyte y)
        {
            x = EncodeAxis(direction.x);
            y = EncodeAxis(direction.y);
            if (now < _nextSendAt)
                return false;
            if (x == _lastX && y == _lastY && now < _nextHeartbeatAt)
                return false;

            _nextSendAt = now + SendIntervalSeconds;
            _nextHeartbeatAt = now + HeartbeatSeconds;
            _lastX = x;
            _lastY = y;
            return true;
        }

        internal static Vector2 Decode(sbyte x, sbyte y) => new Vector2(x / 127f, y / 127f);

        private static sbyte EncodeAxis(float value) =>
            (sbyte)Mathf.RoundToInt(Mathf.Clamp(value, -1f, 1f) * 127f);
    }

    /// <summary>
    /// The steering direction one operator session shows. Input sets the requested cardinal
    /// direction; camera control off, or no input for longer than the release time, returns it to
    /// centre; <see cref="CCTVJoystickPhaseDriver"/> eases the shown deflection. The operator's own
    /// session takes each frame of mouse movement as input. A remote copy takes the joystick
    /// messages, which repeat a held direction only every heartbeat, so it holds a received
    /// direction for <see cref="RemoteReleaseSeconds"/>.
    /// </summary>
    internal sealed class CctvJoystickSteering
    {
        /// <summary>
        /// A heartbeat and a half: a held direction survives late delivery, and a copy whose stop
        /// never arrives returns to centre on its own.
        /// </summary>
        internal const float RemoteReleaseSeconds = CctvJoystickSendGate.HeartbeatSeconds * 1.5f;

        private readonly CCTVJoystickPhaseDriver _phase = new CCTVJoystickPhaseDriver();
        private readonly float _releaseAfterSeconds;
        private float _lastInputAt;

        /// <param name="isLocal">The operator's own session; false for a remote copy.</param>
        /// <param name="localReleaseSeconds">The operator's own release after the mouse stops.</param>
        internal CctvJoystickSteering(bool isLocal, float localReleaseSeconds)
        {
            _releaseAfterSeconds = isLocal ? localReleaseSeconds : RemoteReleaseSeconds;
        }

        internal Vector2 Requested => _phase.Requested;

        internal void Reset() => _phase.Reset();

        internal void Input(Vector2 direction, float now)
        {
            _lastInputAt = now;
            _phase.SetRequested(direction);
        }

        internal void Release() => _phase.SetRequested(Vector2.zero);

        internal Vector2 Tick(bool cameraControlActive, float now, float dt)
        {
            if (!cameraControlActive || now - _lastInputAt > _releaseAfterSeconds)
                Release();
            return _phase.Tick(dt);
        }
    }
}
