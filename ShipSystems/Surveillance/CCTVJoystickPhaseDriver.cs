using UnityEngine;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal sealed class CCTVJoystickPhaseDriver
    {
        internal const float DefaultTransitionSeconds = 0.16f;

        private readonly float _transitionSeconds;
        private Vector2 _value;
        private Vector2 _requested;
        private Vector2 _from;
        private Vector2 _to;
        private Vector2 _queued;
        private float _elapsed;
        private bool _transitioning;

        internal CCTVJoystickPhaseDriver(float transitionSeconds = DefaultTransitionSeconds)
        {
            _transitionSeconds = Mathf.Max(0.01f, transitionSeconds);
        }

        internal Vector2 Requested => _requested;

        internal void Reset()
        {
            _value = Vector2.zero;
            _requested = Vector2.zero;
            _from = Vector2.zero;
            _to = Vector2.zero;
            _queued = Vector2.zero;
            _elapsed = 0f;
            _transitioning = false;
        }

        internal void SetRequested(Vector2 direction)
        {
            direction = QuantizeCardinal(direction);
            if (SameDirection(_requested, direction))
                return;

            _requested = direction;
            ReplanForRequest();
        }

        internal void SetImmediate(Vector2 direction)
        {
            direction = QuantizeCardinal(direction);
            _value = direction;
            _requested = direction;
            _from = direction;
            _to = direction;
            _queued = Vector2.zero;
            _elapsed = 0f;
            _transitioning = false;
        }

        internal Vector2 Tick(float dt)
        {
            if (!_transitioning)
            {
                if (!SameDirection(_value, _requested))
                    StartTransitionForRequest();
                return _value;
            }

            _elapsed += Mathf.Max(0f, dt);
            float t = Mathf.Clamp01(_elapsed / _transitionSeconds);
            float eased = t * t * (3f - 2f * t);
            _value = Vector2.Lerp(_from, _to, eased);

            if (t >= 1f)
            {
                _value = _to;
                _transitioning = false;
                if (!SameDirection(_queued, Vector2.zero) && SameDirection(_queued, _requested))
                {
                    Vector2 queued = _queued;
                    _queued = Vector2.zero;
                    StartTransition(queued);
                }
                else
                {
                    _queued = Vector2.zero;
                    if (!SameDirection(_value, _requested))
                        StartTransitionForRequest();
                }
            }

            return _value;
        }

        private void ReplanForRequest()
        {
            if (!_transitioning)
            {
                StartTransitionForRequest();
                return;
            }

            if (SameDirection(_requested, Vector2.zero))
            {
                _queued = Vector2.zero;
                if (!SameDirection(_to, Vector2.zero))
                    StartTransition(Vector2.zero);
                return;
            }

            if (SameDirection(_requested, _to))
            {
                _queued = Vector2.zero;
                return;
            }

            if (SameDirection(_to, Vector2.zero))
            {
                _queued = _requested;
                return;
            }

            _queued = _requested;
            StartTransition(Vector2.zero);
        }

        private void StartTransitionForRequest()
        {
            if (SameDirection(_value, _requested))
                return;

            if (!SameDirection(_value, Vector2.zero) && !SameDirection(_requested, Vector2.zero))
            {
                _queued = _requested;
                StartTransition(Vector2.zero);
            }
            else
            {
                _queued = Vector2.zero;
                StartTransition(_requested);
            }
        }

        private void StartTransition(Vector2 target)
        {
            target = QuantizeCardinal(target);
            if (SameDirection(_value, target))
            {
                _value = target;
                _from = target;
                _to = target;
                _elapsed = 0f;
                _transitioning = false;
                return;
            }

            _from = _value;
            _to = target;
            _elapsed = 0f;
            _transitioning = true;
        }

        internal static Vector2 QuantizeCardinal(Vector2 input)
        {
            if (input.sqrMagnitude < 1e-8f)
                return Vector2.zero;

            if (Mathf.Abs(input.x) >= Mathf.Abs(input.y))
                return new Vector2(Mathf.Sign(input.x), 0f);

            return new Vector2(0f, Mathf.Sign(input.y));
        }

        private static bool SameDirection(Vector2 a, Vector2 b)
        {
            return Mathf.Abs(a.x - b.x) < 0.001f && Mathf.Abs(a.y - b.y) < 0.001f;
        }
    }
}
