using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;
using TMPro;
using GameNetcodeStuff;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class CCTVVanillaMonitorDisplay
    {
        // Right-monitor header layout, in canvas units from the header's left or right edge.
        private const float RightHeaderEdgeInset = 24f;
        private const float RightHeaderGlyphSize = 18f;
        private const float RightHeaderNameLeft = 48f;
        private const float RightHeaderNameMaxWidth = 320f;
        private const float RightHeaderPipSize = 14f;
        private const float RightHeaderPipInnerSize = 10f;
        private const float RightHeaderPipGap = 4f;
        private const int RightHeaderPipCount = 2;
        private const float RightHeaderPipRowWidth = RightHeaderPipCount * RightHeaderPipSize + (RightHeaderPipCount - 1) * RightHeaderPipGap;
        private const float RightHeaderPipWordGap = 10f;
        private const float RightHeaderZoomWordWidth = 140f;
        private const float NorthTriangleWidth = 20f;
        private const float NorthTriangleHeight = 18f;
        private const string RightHeaderStandby = "STANDBY";
        private static readonly Color RightHeaderBackingColor = new Color(0.015f, 0.03f, 0.04f, 0.67f);
        private static readonly Color RightRuleColor = new Color(0.55f, 0.79f, 0.85f, 0.65f);
        private static readonly RadarPoint[] NorthTrianglePoints =
            { new RadarPoint(0f, 1f), new RadarPoint(-0.9f, -0.8f), new RadarPoint(0.9f, -0.8f) };

        private static void CreateRightRigUi(RectTransform canvas)
        {
            GameObject radarGo = new GameObject("RadarView", typeof(RectTransform), typeof(CanvasRenderer), typeof(RawImage));
            radarGo.transform.SetParent(canvas, worldPositionStays: false);
            SetLayerRecursive(radarGo, UiRenderLayer);
            RectTransform radarRt = radarGo.GetComponent<RectTransform>();
            radarRt.anchorMin = new Vector2(0.5f, 1f);
            radarRt.anchorMax = new Vector2(0.5f, 1f);
            radarRt.pivot = new Vector2(0.5f, 1f);
            radarRt.anchoredPosition = new Vector2(0f, -RadarViewRules.MapDisplayTop);
            radarRt.sizeDelta = new Vector2(RadarDisplayWidth, RadarDisplayHeight);
            _rightRadarImage = radarGo.GetComponent<RawImage>();
            _rightRadarImage.texture = Texture2D.blackTexture;
            _rightRadarImage.color = Color.white;
            _rightRadarImage.raycastTarget = false;

            CreateMachineVisionStrip(canvas, "HeaderBacking", 1f, 0f, RadarViewRules.HeaderHeight, RightHeaderBackingColor);
            CreateMachineVisionStrip(canvas, "FooterBacking", 0f, 0f, 36f, new Color(0.015f, 0.03f, 0.04f, 0.72f));
            CreateMachineVisionStrip(canvas, "HeaderRule", 1f, -RadarViewRules.HeaderHeight, 1f, RightRuleColor, RightHeaderEdgeInset);
            CreateMachineVisionStrip(canvas, "FooterRule", 0f, 36f, 1f, RightRuleColor, 24f);
            CreateRightHeader(canvas);
            CreateNorthMark(canvas);
            CreateRightHeatStrip(canvas);
        }

        private static void CreateRightHeader(RectTransform canvas)
        {
            float headerMiddle = -RadarViewRules.HeaderHeight * 0.5f;
            _rightHeaderGlyph = CreateRadarPolygon(canvas, "RadarHeaderGlyph", Vector2.up,
                new Vector2(RightHeaderEdgeInset + RightHeaderGlyphSize * 0.5f, headerMiddle), RightHeaderGlyphSize);
            float coreSize = RightHeaderGlyphSize * RadarMarkerStyle.PlayerCoreRatio;
            _rightHeaderGlyphCore = CreateRadarPolygon(_rightHeaderGlyph.rectTransform, "Core", new Vector2(0.5f, 0.5f),
                Vector2.zero, coreSize);

            _rightHeaderName = CreateMachineVisionLabel(canvas, "RadarHeaderName", Vector2.up,
                new Vector2(RightHeaderNameLeft, 0f), new Vector2(RightHeaderNameMaxWidth, RadarViewRules.HeaderHeight),
                30f, TextAlignmentOptions.MidlineLeft);
            _rightHeaderName.color = ToUiColor(RadarMarkerStyle.GetColor(RadarMarkerKind.CameraActive));

            _rightCameraCue = CreateMachineVisionLabel(canvas, "RadarCameraCue", Vector2.zero,
                new Vector2(RightHeaderEdgeInset, 0f), new Vector2(MonitorWidth - 2f * RightHeaderEdgeInset, 36f),
                26f, TextAlignmentOptions.MidlineLeft);

            _rightHeaderZoomWord = CreateMachineVisionLabel(canvas, "RadarHeaderZoom", Vector2.one,
                new Vector2(-RightHeaderEdgeInset, 0f), new Vector2(RightHeaderZoomWordWidth, RadarViewRules.HeaderHeight),
                23f, TextAlignmentOptions.MidlineRight);

            _rightHeaderPipRow = new GameObject("RadarHeaderPips", typeof(RectTransform)).GetComponent<RectTransform>();
            _rightHeaderPipRow.SetParent(canvas, worldPositionStays: false);
            _rightHeaderPipRow.anchorMin = _rightHeaderPipRow.anchorMax = Vector2.one;
            _rightHeaderPipRow.pivot = new Vector2(1f, 0.5f);
            _rightHeaderPipRow.sizeDelta = new Vector2(RightHeaderPipRowWidth, RightHeaderPipSize);
            _rightHeaderPipInners = new Image[(int)RightHeaderPipCount];
            Color pipInnerColor = RightHeaderBackingColor;
            pipInnerColor.a = 1f;
            for (int i = 0; i < _rightHeaderPipInners.Length; i++)
            {
                Image frame = new GameObject("Pip" + (i + 1), typeof(RectTransform), typeof(CanvasRenderer), typeof(Image)).GetComponent<Image>();
                frame.transform.SetParent(_rightHeaderPipRow, worldPositionStays: false);
                RectTransform frameRect = frame.rectTransform;
                frameRect.anchorMin = frameRect.anchorMax = frameRect.pivot = new Vector2(0f, 0.5f);
                frameRect.anchoredPosition = new Vector2(i * (RightHeaderPipSize + RightHeaderPipGap), 0f);
                frameRect.sizeDelta = new Vector2(RightHeaderPipSize, RightHeaderPipSize);
                frame.color = MachineVisionInk;
                frame.raycastTarget = false;

                Image inner = new GameObject("Inner", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image)).GetComponent<Image>();
                inner.transform.SetParent(frameRect, worldPositionStays: false);
                RectTransform innerRect = inner.rectTransform;
                innerRect.anchorMin = innerRect.anchorMax = innerRect.pivot = new Vector2(0.5f, 0.5f);
                innerRect.sizeDelta = new Vector2(RightHeaderPipInnerSize, RightHeaderPipInnerSize);
                inner.color = pipInnerColor;
                inner.raycastTarget = false;
                _rightHeaderPipInners[i] = inner;
            }
            SetLayerRecursive(_rightHeaderPipRow.gameObject, UiRenderLayer);

            _rightHeaderGlyph.gameObject.SetActive(false);
            _rightHeaderPipRow.gameObject.SetActive(false);
            _rightHeaderZoomWord.gameObject.SetActive(false);
            _lastRightHeaderGlyph = RightHeaderGlyphUnset;
            _lastRightHeaderName = null;
            _lastRightCameraCue = null;
            _lastRightHeaderZoomWord = null;
            _lastRightHeaderPip = RightHeaderPipUnset;
            _lastRightHeaderZoomShown = false;
            _rightHeaderZoomWordWidth = 0f;
        }

        // The north mark in the margin right of the map: an arrow, turned toward world +Z on the shown picture, over an N.
        private static void CreateNorthMark(RectTransform canvas)
        {
            RectTransform mark = new GameObject("RadarNorthMark", typeof(RectTransform)).GetComponent<RectTransform>();
            mark.SetParent(canvas, worldPositionStays: false);
            mark.anchorMin = mark.anchorMax = mark.pivot = Vector2.up;
            mark.anchoredPosition = new Vector2(RadarViewRules.NorthMarkLeft, -RadarViewRules.NorthMarkTop);
            mark.sizeDelta = new Vector2(RadarViewRules.NorthMarkWidth, RadarViewRules.NorthMarkHeight);
            SetLayerRecursive(mark.gameObject, UiRenderLayer);

            RadarPolygonGraphic triangle = CreateRadarPolygon(mark, "Triangle", new Vector2(0.5f, 1f),
                new Vector2(0f, -NorthTriangleHeight * 0.5f), NorthTriangleWidth);
            triangle.rectTransform.sizeDelta = new Vector2(NorthTriangleWidth, NorthTriangleHeight);
            triangle.SetShape(NorthTrianglePoints, RadarMarkerStyle.GetColor(RadarMarkerKind.CameraActive));
            _rightNorthArrow = triangle.rectTransform;
            _lastRightNorthAngle = RightNorthAngleUnset;

            TextMeshProUGUI north = CreateMachineVisionLabel(mark, "N", new Vector2(0.5f, 0f), Vector2.zero,
                new Vector2(RadarViewRules.NorthMarkWidth, RadarViewRules.NorthMarkHeight - NorthTriangleHeight),
                30f, TextAlignmentOptions.Center);
            north.text = "N";
        }

        private static RadarPolygonGraphic CreateRadarPolygon(RectTransform parent, string name, Vector2 anchor, Vector2 position, float size)
        {
            var graphic = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(RadarPolygonGraphic))
                .GetComponent<RadarPolygonGraphic>();
            graphic.transform.SetParent(parent, worldPositionStays: false);
            SetLayerRecursive(graphic.gameObject, UiRenderLayer);
            RectTransform rect = graphic.rectTransform;
            rect.anchorMin = rect.anchorMax = anchor;
            rect.pivot = new Vector2(0.5f, 0.5f);
            rect.anchoredPosition = position;
            rect.sizeDelta = new Vector2(size, size);
            graphic.raycastTarget = false;
            return graphic;
        }

        private static Color ToUiColor(RadarColor color) => new Color32(color.R, color.G, color.B, color.A);

        private static RawImage CreateSlotImage(RectTransform parent, int slot)
        {
            GameObject backGo = new GameObject($"CCTVSlot{slot}Back", typeof(RectTransform), typeof(CanvasRenderer), typeof(Image));
            backGo.transform.SetParent(parent, worldPositionStays: false);
            SetLayerRecursive(backGo, UiRenderLayer);
            RectTransform backRt = backGo.GetComponent<RectTransform>();
            ApplySingleCameraRect(backRt, 0f);
            Image back = backGo.GetComponent<Image>();
            back.color = Color.black;
            back.raycastTarget = false;

            GameObject go = new GameObject($"CCTVSlot{slot}", typeof(RectTransform), typeof(CanvasRenderer), typeof(RawImage));
            go.transform.SetParent(backRt, worldPositionStays: false);
            SetLayerRecursive(go, UiRenderLayer);
            RectTransform rt = go.GetComponent<RectTransform>();
            Stretch(rt);

            RawImage image = go.GetComponent<RawImage>();
            image.texture = QuadMonitor.GetCurrentDisplayTexture(slot) ?? Texture2D.blackTexture;
            image.color = Color.white;
            image.raycastTarget = false;
            return image;
        }

        private static void ApplySingleCameraRect(RectTransform rt, float margin)
        {
            if (rt == null)
                return;

            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.pivot = new Vector2(0.5f, 0.5f);
            rt.offsetMin = new Vector2(margin, margin);
            rt.offsetMax = new Vector2(-margin, -margin);
            rt.localRotation = Quaternion.identity;
            rt.localScale = Vector3.one;
        }

        private static Texture ResolveLeftFeedTexture()
        {
            if (MonitorFocus.IsBodycamFeedActive)
            {
                return OpenBodyCamsCompat.TryGetFocusTexture(out Texture bodycamTexture)
                    ? bodycamTexture
                    : Texture2D.blackTexture;
            }

            return QuadMonitor.GetCurrentDisplayTexture(0) ?? Texture2D.blackTexture;
        }

        private static bool SyncSlotTextures()
        {
            if (_slotImages == null)
                return false;

            bool changed = false;
            for (int i = 0; i < _slotImages.Length; i++)
            {
                if (_slotImages[i] == null)
                    continue;

                Texture texture = i == 0
                    ? ResolveLeftFeedTexture()
                    : QuadMonitor.GetCurrentDisplayTexture(i) ?? Texture2D.blackTexture;
                if (_slotImages[i].texture != texture)
                {
                    _slotImages[i].texture = texture;
                    changed = true;
                }
            }

            return changed;
        }

        private static void SyncRightMonitor(bool allowRadarWork)
        {
            if (_rightRadarImage != null)
            {
                Texture texture = allowRadarWork
                    ? VanillaRadarFeed.ResolveTexture()
                    : VanillaRadarFeed.PeekTexture();
                bool schematic = texture == null;
                if (schematic) texture = RadarOverlay.ResolveMapTexture(liveRadarMissing: allowRadarWork);
                Rect view = schematic ? RadarOverlay.TrackedView() : new Rect(0f, 0f, 1f, 1f);
                if (_rightRadarImage.uvRect != view)
                {
                    _rightRadarImage.uvRect = view;
                    _rightCompositorDirty = true;
                }
                texture = texture ?? Texture2D.blackTexture;
                if (_rightRadarImage.texture != texture)
                {
                    _rightRadarImage.texture = texture;
                    _rightCompositorDirty = true;
                }
            }

            if (_rightHeaderName != null)
            {
                long headerStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                RefreshRightHeader();
                SurveillanceBootstrap.RecordLateUpdateNestedStep(
                    "Radar.Header", System.Diagnostics.Stopwatch.GetTimestamp() - headerStartedAt);
            }
        }

        private const int RightHeaderGlyphUnset = -1;
        private const int RightHeaderGlyphNone = 0;
        private const int RightHeaderGlyphPlayer = 2;
        private const int RightHeaderPipUnset = -2;
        private static int _lastRightHeaderGlyph;
        private static RadarColor _lastRightHeaderCore;
        private static string _lastRightHeaderName;
        private static string _lastRightCameraCue;
        private static string _lastRightHeaderZoomWord;
        private const int RightNorthAngleUnset = -1;
        private static int _lastRightNorthAngle;
        private static int _lastRightHeaderPip;
        private static bool _lastRightHeaderZoomShown;
        private static float _rightHeaderZoomWordWidth;

        // Writes each header element only when its value changed; every word comes from a caching
        // formatter, so an unchanged one is the same string reference.
        private static void RefreshRightHeader()
        {
            bool changed = false;
            bool relayout = false;

            PlayerControllerB player = VanillaRadarFeed.FollowedPlayer;
            int glyph = player != null ? RightHeaderGlyphPlayer : RightHeaderGlyphNone;
            bool glyphChanged = glyph != _lastRightHeaderGlyph;
            if (glyphChanged)
            {
                _lastRightHeaderGlyph = glyph;
                _rightHeaderGlyph.gameObject.SetActive(glyph != RightHeaderGlyphNone);
                if (glyph != RightHeaderGlyphNone)
                {
                    RadarMarkerKind kind = glyph == RightHeaderGlyphPlayer ? RadarMarkerKind.Player : RadarMarkerKind.CameraActive;
                    _rightHeaderGlyph.SetShape(RadarMarkerStyle.GetContours(kind)[0].Points, RadarMarkerStyle.GetColor(kind));
                    _rightHeaderGlyphCore.enabled = glyph == RightHeaderGlyphPlayer;
                }
                changed = true;
            }
            if (glyph == RightHeaderGlyphPlayer)
            {
                RadarColor core = RadarMarkerStyle.ResolvePlayerCoreColor(player.health, false);
                if (glyphChanged || core.R != _lastRightHeaderCore.R || core.G != _lastRightHeaderCore.G ||
                    core.B != _lastRightHeaderCore.B || core.A != _lastRightHeaderCore.A)
                {
                    _lastRightHeaderCore = core;
                    _rightHeaderGlyphCore.SetShape(RadarMarkerStyle.GetContours(RadarMarkerKind.Player)[0].Points, core);
                    changed = true;
                }
            }

            string name = player != null ? RadarViewRules.FormatPlayerName(player.playerUsername) : RightHeaderStandby;
            if (!ReferenceEquals(name, _lastRightHeaderName))
            {
                _lastRightHeaderName = name;
                _rightHeaderName.text = name;
                relayout = true;
                changed = true;
            }

            changed |= RadarCameraSuggestion.StageCue(player);
            string cue = RadarCameraSuggestion.Label;
            if (!ReferenceEquals(cue, _lastRightCameraCue))
            {
                _lastRightCameraCue = cue;
                _rightCameraCue.text = cue;
                changed = true;
            }

            bool zoomShown = player != null;
            if (zoomShown != _lastRightHeaderZoomShown)
            {
                _lastRightHeaderZoomShown = zoomShown;
                _rightHeaderPipRow.gameObject.SetActive(zoomShown);
                _rightHeaderZoomWord.gameObject.SetActive(zoomShown);
                relayout = true;
                changed = true;
            }
            if (zoomShown)
            {
                RadarZoomState zoom = VanillaRadarFeed.Zoom;
                string word = RadarViewRules.FormatZoomWord(zoom);
                if (!ReferenceEquals(word, _lastRightHeaderZoomWord))
                {
                    _lastRightHeaderZoomWord = word;
                    _rightHeaderZoomWord.text = word;
                    _rightHeaderZoomWordWidth = Mathf.Min(_rightHeaderZoomWord.preferredWidth, RightHeaderZoomWordWidth);
                    relayout = true;
                    changed = true;
                }
                int pip = RadarViewRules.ActivePip(zoom.Preset);
                if (pip != _lastRightHeaderPip)
                {
                    _lastRightHeaderPip = pip;
                    for (int i = 0; i < _rightHeaderPipInners.Length; i++)
                        _rightHeaderPipInners[i].enabled = i != pip;
                    changed = true;
                }
            }

            // The live picture keeps the vanilla map camera's orientation; the schematic draws world +Z at its bottom.
            int north = Mathf.RoundToInt(VanillaRadarFeed.HasLiveTexture
                ? VanillaRadarFeed.NorthMarkAngleDegrees : RadarViewRules.SchematicNorthMarkAngleDegrees) % 360;
            if (north != _lastRightNorthAngle)
            {
                _lastRightNorthAngle = north;
                _rightNorthArrow.localEulerAngles = new Vector3(0f, 0f, -north);
                changed = true;
            }

            if (relayout)
                LayoutRightHeaderRow();
            if (changed)
                _rightCompositorDirty = true;
        }

        private static void LayoutRightHeaderRow()
        {
            if (_lastRightHeaderZoomShown)
            {
                float pipsRightInset = RightHeaderEdgeInset + _rightHeaderZoomWordWidth + RightHeaderPipWordGap;
                _rightHeaderPipRow.anchoredPosition = new Vector2(-pipsRightInset, -RadarViewRules.HeaderHeight * 0.5f);
            }
        }

        private static void ClearRightHeaderRefs()
        {
            _rightHeaderGlyph = null;
            _rightHeaderGlyphCore = null;
            _rightHeaderName = null;
            _rightCameraCue = null;
            _rightHeaderPipRow = null;
            _rightHeaderPipInners = null;
            _rightHeaderZoomWord = null;
            _rightNorthArrow = null;
        }

        private static float ResolveRightCompositorInterval()
        {
            if (MonitorFocus.IsFocused)
                return MonitorFocus.IsStationRadarLookActive
                    ? RightFocusedCompositorIntervalSeconds
                    : RightFocusedIdleCompositorIntervalSeconds;
            return VisibleAmbientCompositorIntervalSeconds;
        }

        /// <summary>
        /// CctvRenderScheduler callback for <see cref="CctvRenderClient.LeftCompositor"/>.
        /// Runs the compositor pass work at render cadence, then renders the lower-left compositor.
        /// </summary>
        internal static bool RenderScheduledLeftCompositor()
        {
            if (_leftCamera == null || !_cctvModeActive)
                return false;

            float now = Time.unscaledTime;
            long stepStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            SyncRightMonitor(_scheduledAllowRadarWork);
            RecordPumpStep("Pump.Left.SyncRightMonitor", ref stepStartedAt);
            RefreshLeftCameraLabel(now, _scheduledMonitorVisible);
            RecordPumpStep("Pump.Left.Labels", ref stepStartedAt);
            PlaceTargetOutlines();
            RecordPumpStep("Pump.Left.TargetOutlines", ref stepStartedAt);
            try
            {
                PaintLeftScreen();
                _observerRefresh.Repainted();
            }
            catch (Exception ex)
            {
                if (LogGate.Once("LethalCCTV.Monitor.leftCompositorRender", LogScope.Round))
                {
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Lower-left CCTV monitor render failed; the monitor can show a stale picture this round; check the Debug log for the exception.");
                    SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Lower-left CCTV monitor render exception: {ex}");
                }
            }
            RecordPumpStep("Pump.Left.Render", ref stepStartedAt);
            _compositorDirty = false;
            _lastCompositorRenderAt = now;
            return true;
        }

        /// <summary>
        /// Draws the left canvas without a camera. The rig camera renders it instead when the canvas holds
        /// a graphic the painter does not know, or after the painter threw once this session.
        /// </summary>
        private static void PaintLeftScreen()
        {
            if (!_leftPainterFailed)
            {
                try
                {
                    if (_leftPainter.TryPaint(_leftCanvas, new Vector2(MonitorWidth, MonitorHeight), Color.black, _leftRenderTexture))
                        return;
                    if (LogGate.Once("LethalCCTV.Monitor.leftPainterRefused", LogScope.Round))
                        SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Left CCTV monitor drawn by its camera: the painter does not know '{_leftPainter.Unsupported ?? "no canvas"}'.");
                }
                catch (Exception ex)
                {
                    _leftPainterFailed = true;
                    SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Left CCTV monitor painter failed; its camera draws the screen from now on: {ex}");
                }
            }
            _leftCamera.Render();
        }

        /// <summary>CctvRenderScheduler callback for <see cref="CctvRenderClient.RightCompositor"/>.</summary>
        internal static bool RenderScheduledRightCompositor()
        {
            if (_rightCamera == null || !_cctvModeActive)
                return false;

            long renderStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                _rightCamera.Render();
                RadarCameraSuggestion.Presented();
                _rightCompositorDirty = false;
            }
            catch (Exception ex)
            {
                if (LogGate.Once("LethalCCTV.Monitor.rightCompositorRender", LogScope.Round))
                {
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Right CCTV monitor render failed; the monitor can show a stale picture this round; check the Debug log for the exception.");
                    SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Right CCTV monitor render exception: {ex}");
                }
            }
            RecordPumpStep("Pump.Right.Render", ref renderStartedAt);
            return true;
        }

        /// <summary>Records one compositor callback step on the LateUpdate Slow/EXTREME
        /// line and restarts the step clock for the next one.</summary>
        private static void RecordPumpStep(string stepName, ref long stepStartedAt)
        {
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            SurveillanceBootstrap.RecordLateUpdateNestedStep(stepName, now - stepStartedAt);
            stepStartedAt = now;
        }

    }
}
