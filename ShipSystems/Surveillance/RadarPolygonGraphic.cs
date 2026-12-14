using UnityEngine;
using UnityEngine.UI;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Fills one radar glyph polygon over its rect: points in the glyph's radius units (+Y up, -1..1 spans the
    /// rect), drawn as a triangle fan from point 0, so the polygon must be visible whole from its first point.
    /// </summary>
    internal sealed class RadarPolygonGraphic : MaskableGraphic
    {
        private RadarPoint[] _points;

        internal void SetShape(RadarPoint[] points, RadarColor fill)
        {
            color = new Color32(fill.R, fill.G, fill.B, fill.A);
            if (ReferenceEquals(points, _points)) return;
            _points = points;
            SetVerticesDirty();
        }

        public override void OnPopulateMesh(VertexHelper vh)
        {
            vh.Clear();
            RadarPoint[] points = _points;
            if (points == null || points.Length < 3) return;

            Rect rect = GetPixelAdjustedRect();
            Vector2 centre = rect.center;
            float halfWidth = rect.width * 0.5f;
            float halfHeight = rect.height * 0.5f;
            Color32 fill = color;
            for (int i = 0; i < points.Length; i++)
                vh.AddVert(new Vector3(centre.x + points[i].X * halfWidth, centre.y + points[i].Y * halfHeight), fill, Vector2.zero);
            for (int i = 1; i < points.Length - 1; i++)
                vh.AddTriangle(0, i, i + 1);
        }
    }
}
