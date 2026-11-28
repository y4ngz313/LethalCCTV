using System;
using TMPro;
using UnityEngine;
using UnityEngine.UI;
using Y4NGZCompany.Facility.Security;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class CCTVVanillaMonitorDisplay
    {
        private const float HeatStripBottom = 36f;
        private const float HeatStripHeight = 48f;
        private static readonly Color[] HeatPipFilledColors =
        {
            new Color(0.96f, 0.65f, 0.18f, 1f),
            new Color(1f, 0.47f, 0.12f, 1f),
            new Color(1f, 0.30f, 0.08f, 1f),
            new Color(0.93f, 0.16f, 0.12f, 1f)
        };
        private static readonly Color HeatPipEmptyColor = new Color(0.035f, 0.06f, 0.065f, 1f);
        private static readonly Color HeatPipEmptyEdgeColor = new Color(0.38f, 0.50f, 0.52f, 0.85f);
        private static readonly Color HeatPipLockedColor = new Color(0.35f, 0.37f, 0.38f, 0.30f);
        private static readonly Color HeatStateInactiveColor = new Color(0.52f, 0.56f, 0.58f, 1f);
        private static readonly Color HeatStateShutdownColor = new Color(0.96f, 0.23f, 0.18f, 1f);
        private static readonly Color HeatStateOffColor = new Color(0.38f, 0.86f, 0.48f, 1f);

        private static void CreateRightHeatStrip(RectTransform canvas)
        {
            _rightHeatStrip = new GameObject("SecurityHeatStrip", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image)).GetComponent<Image>();
            _rightHeatStrip.transform.SetParent(canvas, worldPositionStays: false);
            SetLayerRecursive(_rightHeatStrip.gameObject, UiRenderLayer);
            RectTransform stripRect = _rightHeatStrip.rectTransform;
            stripRect.anchorMin = Vector2.zero;
            stripRect.anchorMax = Vector2.right;
            stripRect.pivot = new Vector2(0.5f, 0f);
            stripRect.anchoredPosition = new Vector2(0f, HeatStripBottom);
            stripRect.sizeDelta = new Vector2(-48f, HeatStripHeight);
            _rightHeatStrip.color = new Color(0.015f, 0.03f, 0.04f, 0.85f);
            _rightHeatStrip.raycastTarget = false;

            TextMeshProUGUI securityLabel = CreateMachineVisionLabel(stripRect, "SecurityLabel", new Vector2(0f, 0.5f),
                new Vector2(12f, 0f), new Vector2(126f, HeatStripHeight), 21f, TextAlignmentOptions.MidlineLeft);
            securityLabel.text = "SECURITY";

            _rightHeatPips = new Image[4];
            _rightHeatPipEdges = new Image[4];
            for (int i = 0; i < _rightHeatPips.Length; i++)
            {
                Image edge = new GameObject("HeatPip" + (i + 1), typeof(RectTransform), typeof(CanvasRenderer), typeof(Image)).GetComponent<Image>();
                edge.transform.SetParent(stripRect, worldPositionStays: false);
                SetLayerRecursive(edge.gameObject, UiRenderLayer);
                RectTransform edgeRect = edge.rectTransform;
                edgeRect.anchorMin = edgeRect.anchorMax = edgeRect.pivot = new Vector2(0f, 0.5f);
                edgeRect.anchoredPosition = new Vector2(148f + i * 72f, 0f);
                edgeRect.sizeDelta = new Vector2(62f, 20f);
                edge.raycastTarget = false;
                _rightHeatPipEdges[i] = edge;

                Image pip = new GameObject("Fill", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image)).GetComponent<Image>();
                pip.transform.SetParent(edgeRect, worldPositionStays: false);
                SetLayerRecursive(pip.gameObject, UiRenderLayer);
                RectTransform pipRect = pip.rectTransform;
                pipRect.anchorMin = Vector2.zero;
                pipRect.anchorMax = Vector2.one;
                pipRect.offsetMin = new Vector2(2f, 2f);
                pipRect.offsetMax = new Vector2(-2f, -2f);
                pip.raycastTarget = false;
                _rightHeatPips[i] = pip;
            }

            _rightHeatStateLabel = CreateMachineVisionLabel(stripRect, "SecurityState", new Vector2(1f, 0.5f),
                new Vector2(-12f, 0f), new Vector2(260f, HeatStripHeight), 22f, TextAlignmentOptions.MidlineRight);
            CctvSecurityState.Changed += OnRightHeatProfileChanged;
            _rightHeatStripSubscribed = true;
            OnRightHeatProfileChanged(CctvSecurityState.Current);
        }

        private static void OnRightHeatProfileChanged(SecurityProfile profile)
        {
            if (_rightHeatStrip == null || _rightHeatStateLabel == null || _rightHeatPips == null || _rightHeatPipEdges == null)
                return;
            for (int i = 0; i < _rightHeatPips.Length; i++)
            {
                if (_rightHeatPips[i] == null || _rightHeatPipEdges[i] == null)
                    return;
            }

            HeatStripView view = CctvHeatStripModel.Build(in profile);
            if (!string.Equals(_rightHeatStateLabel.text, view.StateText, StringComparison.Ordinal))
                _rightHeatStateLabel.text = view.StateText;
            Color stateColor = view.Mode switch
            {
                HeatStripMode.Inactive => HeatStateInactiveColor,
                HeatStripMode.Shutdown => HeatStateShutdownColor,
                HeatStripMode.SecurityOff => HeatStateOffColor,
                _ => Color.white
            };
            if (_rightHeatStateLabel.color != stateColor)
                _rightHeatStateLabel.color = stateColor;
            for (int i = 0; i < _rightHeatPips.Length; i++)
            {
                HeatPip state = view[i];
                Color color = state == HeatPip.Filled ? HeatPipFilledColors[i]
                    : state == HeatPip.Locked ? HeatPipLockedColor : HeatPipEmptyColor;
                Color edgeColor = state == HeatPip.Empty ? HeatPipEmptyEdgeColor : color;
                if (_rightHeatPips[i].color != color)
                    _rightHeatPips[i].color = color;
                if (_rightHeatPipEdges[i].color != edgeColor)
                    _rightHeatPipEdges[i].color = edgeColor;
            }
            _rightCompositorDirty = true;
        }

        private static void ClearRightHeatStripRefs()
        {
            if (_rightHeatStripSubscribed)
            {
                CctvSecurityState.Changed -= OnRightHeatProfileChanged;
                _rightHeatStripSubscribed = false;
            }
            _rightHeatStrip = null;
            _rightHeatStateLabel = null;
            _rightHeatPips = null;
            _rightHeatPipEdges = null;
        }
    }
}
