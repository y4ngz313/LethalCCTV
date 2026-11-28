using UnityEngine;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    // The world-space wall monitor's pane outlines. Read by
    // MonitorFocus.EnterFocus + ExitFocus + SelectNormalFeed.
    //
    // The visible border lives on dedicated outline
    // GameObjects (a MeshRenderer per wall pane). The shared RenderTextures in
    // QuadMonitor.QuadRTs are never touched by this class.
    internal static class PaneHighlight
    {
        // Muted terminal-green active tint. Hardcoded for now; promote to config if
        // testing surfaces a need.
        private static readonly Color ACTIVE_TINT = new Color(0.06f, 0.62f, 0.20f, 0.90f);
        private const string HDRP_UNLIT_COLOR_PROPERTY = "_UnlitColor";

        internal static void SetActive(int activeSlot)
        {
            // Leave the world monitor outlines dark so they cannot peek around
            // the edge of the terminal model during focus view.
            ApplyToWall(-1);
            MonitorFocus.UpdateActiveSlotLabel(activeSlot);
        }

        internal static void ClearAll()
        {
            // -1 = no slot active → all outlines transparent.
            ApplyToWall(-1);
            MonitorFocus.UpdateActiveSlotLabel(-1);
        }

        private static void ApplyToWall(int activeSlot)
        {
            var materials = QuadMonitor.QuadOutlineMaterials;
            if (materials == null) return;
            for (int i = 0; i < materials.Length; i++)
            {
                if (materials[i] == null) continue;
                materials[i].SetColor(
                    HDRP_UNLIT_COLOR_PROPERTY,
                    (i == activeSlot) ? ACTIVE_TINT : Color.clear);
            }
        }
    }
}
