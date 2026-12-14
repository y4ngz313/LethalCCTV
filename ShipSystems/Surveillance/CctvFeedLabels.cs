using UnityEngine;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    // Local coordinates on the left monitor. Each track can reserve one body and one tag.
    internal sealed class CctvFeedLabels
    {
        internal const float Height = 24f;
        private const float Gap = 4f;
        private readonly Rect[] _occupied;
        private int _count;
        private Rect _safe;

        internal CctvFeedLabels(int capacity) => _occupied = new Rect[2 * capacity];

        internal void Begin(Vector2 size)
        {
            _count = 0;
            _safe = new Rect(4f, 40f, size.x - 8f, size.y - 40f - 74f);
        }

        internal void Reserve(Rect player) => _occupied[_count++] = player;

        internal bool TryPlace(Rect subject, float width, bool area, out Rect tag)
        {
            tag = default;
            if (width > _safe.width || Height > _safe.height) return false;
            Vector2 center = subject.center;
            if (area && Try(center.x + 9f, center.y + 3f, out tag)) return true;
            for (int row = 0; row < 3; row++)
            {
                float offset = Gap + row * (Height + Gap);
                if (Try(subject.xMin, subject.yMax + offset, out tag) ||
                    Try(subject.xMin, subject.yMin - Height - offset, out tag) ||
                    Try(subject.xMax + Gap, subject.yMax - Height - offset, out tag) ||
                    Try(subject.xMin - width - Gap, subject.yMax - Height - offset, out tag)) return true;
            }
            return false;

            bool Try(float x, float y, out Rect candidate)
            {
                candidate = new Rect(Mathf.Clamp(x, _safe.xMin, _safe.xMax - width),
                    Mathf.Clamp(y, _safe.yMin, _safe.yMax - Height), width, Height);
                for (int i = 0; i < _count; i++)
                {
                    Rect other = _occupied[i];
                    if (candidate.xMin < other.xMax + Gap && candidate.xMax > other.xMin - Gap &&
                        candidate.yMin < other.yMax + Gap && candidate.yMax > other.yMin - Gap) return false;
                }
                _occupied[_count++] = candidate;
                return true;
            }
        }
    }
}
