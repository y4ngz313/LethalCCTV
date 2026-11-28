using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.Video;
using TMPro;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Core.Compat;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class CCTVVanillaMonitorDisplay
    {
        private static void CreateRightRigUi(RectTransform canvas)
        {

            GameObject radarGo = new GameObject("RadarView", typeof(RectTransform), typeof(CanvasRenderer), typeof(RawImage));
            radarGo.transform.SetParent(canvas, worldPositionStays: false);
            SetLayerRecursive(radarGo, UiRenderLayer);
            RectTransform radarRt = radarGo.GetComponent<RectTransform>();
            radarRt.anchorMin = new Vector2(0.5f, 1f);
            radarRt.anchorMax = new Vector2(0.5f, 1f);
            radarRt.pivot = new Vector2(0.5f, 1f);
            radarRt.anchoredPosition = new Vector2(0f, -18f);
            radarRt.sizeDelta = new Vector2(RadarDisplayWidth, RadarDisplayHeight);
            radarRt.localEulerAngles = new Vector3(0f, 0f, RadarImageRotationDegrees);
            _rightRadarImage = radarGo.GetComponent<RawImage>();
            _rightRadarImage.texture = Texture2D.blackTexture;
            _rightRadarImage.color = Color.white;
            _rightRadarImage.raycastTarget = false;

            CreateMachineVisionFurniture(canvas);
            _rightRadarLabel = CreateMachineVisionLabel(canvas, "RadarFloorLabel", Vector2.up,
                new Vector2(24f, -14f), new Vector2(650f, 30f), 23f, TextAlignmentOptions.TopLeft);
            _rightRadarLabel.text = "RADAR / STANDBY";
            // The floor tabs mark the selected floor with a colour tag.
            _rightRadarLabel.richText = true;
            CreateRightHeatStrip(canvas);
        }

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

        private static bool EnsureWorldUiOverlays()
        {
            if (_lowerLeftRoot != null)
                return false;

            if (Time.unscaledTime < _nextProbeAt)
                return false;
            _nextProbeAt = Time.unscaledTime + ProbeIntervalSeconds;

            RectTransform target = ResolveLowerLeftMonitorTarget();
            if (target == null)
            {
                if (!_loggedWaitingForTarget)
                {
                    _loggedWaitingForTarget = true;
                    SurveillanceBootstrap.Log?.LogWarning("[LethalCCTV] Vanilla monitor display waiting for screenLevelDescription RectTransform.");
                }
                return false;
            }

            CreateWorldOverlay(target, LowerLeftRootName, _leftRenderTexture, out _lowerLeftRoot, out _lowerLeftImage, Vector3.zero);

            _loggedWaitingForTarget = false;
            if (!_loggedCreated)
            {
                _loggedCreated = true;
                SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] Vanilla monitor CCTV overlay bound from lower-left monitor target '{GetPath(target)}'.");
            }
            return true;
        }

        private static void CreateWorldOverlay(RectTransform target, string name, Texture texture, out GameObject root, out RawImage image, Vector3 localOffset)
        {
            Transform parent = target.parent != null ? target.parent : target;
            root = new GameObject(name, typeof(RectTransform), typeof(CanvasRenderer), typeof(RawImage));
            root.transform.SetParent(parent, worldPositionStays: false);
            RectTransform rt = root.GetComponent<RectTransform>();
            if (target.parent != null)
            {
                CopyRectTransform(target, rt);
                rt.localPosition += localOffset;
            }
            else
            {
                Stretch(rt);
            }

            image = root.GetComponent<RawImage>();
            image.texture = texture != null ? texture : Texture2D.blackTexture;
            image.color = Color.white;
            image.raycastTarget = false;
            root.transform.SetAsLastSibling();
        }

        private static RectTransform ResolveLowerLeftMonitorTarget()
        {
            StartOfRound sor = StartOfRound.Instance;
            RectTransform levelText = sor != null && sor.screenLevelDescription != null
                ? sor.screenLevelDescription.rectTransform
                : null;
            if (levelText == null)
                return null;

            RectTransform parent = levelText.parent as RectTransform;
            return parent != null ? parent : levelText;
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

            if (_lowerLeftImage != null && _lowerLeftImage.texture != _leftRenderTexture)
            {
                _lowerLeftImage.texture = _leftRenderTexture;
                changed = true;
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
                if (texture == null)
                    texture = RadarOverlay.ResolveMapTexture();
                texture = texture ?? Texture2D.blackTexture;
                if (_rightRadarImage.texture != texture)
                {
                    _rightRadarImage.texture = texture;
                    _rightCompositorDirty = true;
                }
            }

            bool radarFeedLive = allowRadarWork && VanillaRadarFeed.HasLiveTexture;

            if (_rightRadarLabel != null)
            {
                string label;
                if (radarFeedLive)
                {
                    long statusStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    string status = VanillaRadarFeed.GetStatusLabel();
                    SurveillanceBootstrap.RecordLateUpdateNestedStep(
                        "Radar.StatusLabel", System.Diagnostics.Stopwatch.GetTimestamp() - statusStartedAt);
                    // The status strings are cached, so an unchanged one reuses its shortened form.
                    if (!ReferenceEquals(status, _lastRadarStatus))
                    {
                        _lastRadarStatus = status;
                        _lastRadarStatusLabel = status.Replace("RADAR MAP  ", "RADAR / ");
                    }
                    label = _lastRadarStatusLabel;
                }
                else
                {
                    label = RadarOverlay.GetActiveInteriorFloorLabel();
                }
                if (!string.Equals(_rightRadarLabel.text, label, System.StringComparison.Ordinal))
                {
                    _rightRadarLabel.text = label;
                    _rightCompositorDirty = true;
                }
            }
        }

        private static string _lastRadarStatus;
        private static string _lastRadarStatusLabel;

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
            try
            {
                _leftCamera.Render();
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
            PinLowerLeftVideoTexture();
            RecordPumpStep("Pump.Left.Blit", ref stepStartedAt);
            _compositorDirty = false;
            _lastCompositorRenderAt = now;
            return true;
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
