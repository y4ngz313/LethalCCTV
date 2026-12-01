using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using BepInEx;
using BepInEx.Bootstrap;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Opt-in per-frame CSV tracer for local camera, camera container, arms metarig and
    /// First Person View body state. Never ticked when [Diagnostics] Camera Trace is false.
    /// Appends across rounds within a session (never wiping a moon round on ship leave),
    /// enforces both per-round and total per-file row caps, and flushes in batches.
    /// </summary>
    internal static class CctvCameraTrace
    {
        private const int FlushBatchRows = 256;
        private const float FlushIntervalSeconds = 2f;
        private const float DeltaThresholdMetersSq = 0.005f * 0.005f;
        private const float SlowFrameThresholdMs = 25f;
        private const float NeckCapRetrySeconds = 2f;
        private const int PostTransitionTailFrames = 15;

        internal const string CsvHeader =
            "frame,time,dt_ms,isCrouching,inSpecialAnim,fpvBodyShown," +
            "camLocalX,camLocalY,camLocalZ,containerLocalY,containerLocalZ," +
            "armsMetarigLocalY,armsMetarigLocalZ,bodyMeshName,neckCapEnabled," +
            "cameraUp,camLocalEulerX";

        private const string FpvControllerTypeName = "FirstPersonView.LocalBodyViewController";
        private const string FpvBodyShownMemberName = "LocalBodyShown";
        private const string NeckCapObjectName = "FPVNeckCap";

        private static readonly StringBuilder RowBuilder = new StringBuilder(256);
        private static CctvCameraTraceWriter _writer;
        private static bool _capLoggedThisRound;
        private static bool _ioErrorLogged;
        private static float _lastFlushTime;

        private static PlayerControllerB _cachedPlayer;
        private static Transform _cachedArmsMetarig;
        private static Renderer _cachedNeckCapRenderer;
        private static float _nextNeckCapProbeAt;
        private static Component _cachedFpvControllerComponent;

        private static bool _hasPreviousSample;
        private static Vector3 _prevPlayerPos;
        private static Vector3 _prevCamLocalPos;
        private static bool _prevCrouching;
        private static bool _prevInSpecialAnim;
        private static bool _prevSeatActive;
        private static int _prevFpvBodyShown = -1;
        private static int _prevNeckCapEnabled = -1;
        private static int _tailFramesRemaining;

        private static bool _fpvProbeAttempted;
        private static Type _fpvControllerType;
        private static PropertyInfo _fpvBodyShownProp;
        private static FieldInfo _fpvBodyShownField;
        private static bool _fpvBodyShownIsStatic;
        private static PropertyInfo _fpvInstanceProp;
        private static FieldInfo _fpvInstanceField;

        internal static void Tick()
        {
            CctvCameraTraceWriter writer = EnsureWriter();
            if (writer.RoundCapReached)
            {
                FlushSafe(writer);
                if (!_capLoggedThisRound)
                {
                    _capLoggedThisRound = true;
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV][CameraTrace] Round row cap ({CctvCameraTraceWriter.DefaultMaxRowsPerRound}) reached; pausing trace until next round.");
                }
                return;
            }

            PlayerControllerB player = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            if (player == null || player.gameplayCamera == null)
                return;

            EnsurePlayerCache(player);

            Transform camTransform = player.gameplayCamera.transform;
            Transform containerTransform = player.cameraContainerTransform != null
                ? player.cameraContainerTransform
                : camTransform.parent;

            Vector3 playerPos = player.transform.position;
            Vector3 camLocal = camTransform.localPosition;
            bool isCrouching = player.isCrouching;
            bool inSpecialAnim = player.inSpecialInteractAnimation || player.enteringSpecialAnimation;
            bool seatActive = MonitorFocus.IsFocused
                || MonitorFocus.IsEntryPoseSettleActive
                || MainframeInteractionSession.IsAnyLocalSessionActive
                || MainframeInteractionSession.WasActiveThisFrame;

            int fpvBodyShown = ReadFpvBodyShown(player);
            int neckCapEnabled = ReadNeckCapEnabled(player);
            float dtMs = Time.unscaledDeltaTime * 1000f;

            bool stateChanged = !_hasPreviousSample
                || isCrouching != _prevCrouching
                || inSpecialAnim != _prevInSpecialAnim
                || seatActive != _prevSeatActive
                || fpvBodyShown != _prevFpvBodyShown
                || neckCapEnabled != _prevNeckCapEnabled;

            if (stateChanged)
                _tailFramesRemaining = PostTransitionTailFrames;

            bool moving = _hasPreviousSample && (playerPos - _prevPlayerPos).sqrMagnitude > DeltaThresholdMetersSq;
            if (!moving && player.moveInputVector.sqrMagnitude > 0.0001f)
                moving = true;

            bool camShifted = _hasPreviousSample && (camLocal - _prevCamLocalPos).sqrMagnitude > DeltaThresholdMetersSq;
            bool shouldRecord = stateChanged
                || moving
                || isCrouching
                || inSpecialAnim
                || seatActive
                || camShifted
                || dtMs > SlowFrameThresholdMs
                || _tailFramesRemaining > 0;

            if (_tailFramesRemaining > 0)
                _tailFramesRemaining--;

            _hasPreviousSample = true;
            _prevPlayerPos = playerPos;
            _prevCamLocalPos = camLocal;
            _prevCrouching = isCrouching;
            _prevInSpecialAnim = inSpecialAnim;
            _prevSeatActive = seatActive;
            _prevFpvBodyShown = fpvBodyShown;
            _prevNeckCapEnabled = neckCapEnabled;

            if (!shouldRecord)
            {
                if (writer.BufferedRows > 0 && Time.unscaledTime - _lastFlushTime >= FlushIntervalSeconds)
                    FlushSafe(writer);
                return;
            }

            float containerLocalY = containerTransform != null ? containerTransform.localPosition.y : 0f;
            float containerLocalZ = containerTransform != null ? containerTransform.localPosition.z : 0f;
            float armsMetarigLocalY = _cachedArmsMetarig != null ? _cachedArmsMetarig.localPosition.y : 0f;
            float armsMetarigLocalZ = _cachedArmsMetarig != null ? _cachedArmsMetarig.localPosition.z : 0f;
            string bodyMeshName = ResolveBodyMeshName(player);
            float cameraUp = player.cameraUp;
            float camLocalEulerX = camTransform.localEulerAngles.x;

            string row = FormatRow(
                Time.frameCount,
                Time.unscaledTime,
                dtMs,
                isCrouching,
                inSpecialAnim,
                fpvBodyShown,
                camLocal,
                containerLocalY,
                containerLocalZ,
                armsMetarigLocalY,
                armsMetarigLocalZ,
                bodyMeshName,
                neckCapEnabled,
                cameraUp,
                camLocalEulerX);

            if (writer.TryBufferRow(row)
                && (writer.BufferedRows >= FlushBatchRows
                    || writer.RoundCapReached
                    || Time.unscaledTime - _lastFlushTime >= FlushIntervalSeconds))
            {
                FlushSafe(writer);
            }
        }

        internal static void FlushAndResetRound()
        {
            if (_writer != null)
            {
                try
                {
                    _writer.EndRound();
                }
                catch (Exception ex)
                {
                    LogIoErrorOnce(ex);
                }
                _lastFlushTime = Time.unscaledTime;
            }

            _capLoggedThisRound = false;
            _tailFramesRemaining = 0;
        }

        internal static void FlushAndEndSession()
        {
            if (_writer != null)
            {
                try
                {
                    _writer.EndSession();
                }
                catch (Exception ex)
                {
                    LogIoErrorOnce(ex);
                }
                _lastFlushTime = Time.unscaledTime;
            }

            _capLoggedThisRound = false;
            _hasPreviousSample = false;
            _tailFramesRemaining = 0;
            ClearPlayerCache();
        }

        internal static void Shutdown()
        {
            FlushAndEndSession();
            _writer = null;
            _fpvProbeAttempted = false;
            _fpvControllerType = null;
            _fpvBodyShownProp = null;
            _fpvBodyShownField = null;
            _fpvBodyShownIsStatic = false;
            _fpvInstanceProp = null;
            _fpvInstanceField = null;
            _ioErrorLogged = false;
        }

        private static CctvCameraTraceWriter EnsureWriter()
        {
            if (_writer == null)
            {
                string path = Path.Combine(Paths.ConfigPath, "Y4NGZCompany", "cctv-camera-trace.csv");
                _writer = new CctvCameraTraceWriter(path, CsvHeader);
            }

            return _writer;
        }

        private static void FlushSafe(CctvCameraTraceWriter writer)
        {
            if (writer == null || writer.BufferedRows <= 0)
                return;

            try
            {
                if (writer.Flush(out bool startedNewFile) && startedNewFile)
                {
                    SurveillanceBootstrap.Log?.LogInfo(
                        $"[LethalCCTV][CameraTrace] Writing bounded per-frame camera trace to '{writer.FilePath}'.");
                }
            }
            catch (Exception ex)
            {
                LogIoErrorOnce(ex);
            }
            finally
            {
                _lastFlushTime = Time.unscaledTime;
            }
        }

        private static void LogIoErrorOnce(Exception ex)
        {
            if (_ioErrorLogged)
                return;
            _ioErrorLogged = true;
            SurveillanceBootstrap.Log?.LogWarning(
                $"[LethalCCTV][CameraTrace] Failed to write camera trace CSV: {ex.Message}");
        }

        private static void EnsurePlayerCache(PlayerControllerB player)
        {
            if (ReferenceEquals(_cachedPlayer, player))
                return;

            ClearPlayerCache();
            _cachedPlayer = player;
            _hasPreviousSample = false;

            if (player.localArmsTransform != null)
            {
                for (int i = 0; i < player.localArmsTransform.childCount; i++)
                {
                    Transform child = player.localArmsTransform.GetChild(i);
                    if (child != null && string.Equals(child.name, "metarig", StringComparison.Ordinal))
                    {
                        _cachedArmsMetarig = child;
                        break;
                    }
                }
            }

            ProbeNeckCap(player);
            EnsureFpvReflection();
            if (_fpvControllerType != null && !_fpvBodyShownIsStatic && typeof(Component).IsAssignableFrom(_fpvControllerType))
                _cachedFpvControllerComponent = player.GetComponent(_fpvControllerType);
        }

        private static void ClearPlayerCache()
        {
            _cachedPlayer = null;
            _cachedArmsMetarig = null;
            _cachedNeckCapRenderer = null;
            _nextNeckCapProbeAt = 0f;
            _cachedFpvControllerComponent = null;
        }

        private static int ReadNeckCapEnabled(PlayerControllerB player)
        {
            if (_cachedNeckCapRenderer == null && Time.unscaledTime >= _nextNeckCapProbeAt)
                ProbeNeckCap(player);

            if (_cachedNeckCapRenderer == null)
                return -1;

            return _cachedNeckCapRenderer.enabled && _cachedNeckCapRenderer.gameObject.activeInHierarchy ? 1 : 0;
        }

        private static void ProbeNeckCap(PlayerControllerB player)
        {
            _nextNeckCapProbeAt = Time.unscaledTime + NeckCapRetrySeconds;
            if (player == null)
                return;

            Renderer[] renderers = player.transform.GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer r = renderers[i];
                if (r != null && string.Equals(r.gameObject.name, NeckCapObjectName, StringComparison.Ordinal))
                {
                    _cachedNeckCapRenderer = r;
                    return;
                }
            }
        }

        private static void EnsureFpvReflection()
        {
            if (_fpvProbeAttempted)
                return;
            _fpvProbeAttempted = true;

            if (!Chainloader.PluginInfos.TryGetValue(FirstPersonViewCompat.PLUGIN_GUID, out PluginInfo info)
                || info == null
                || info.Instance == null)
            {
                return;
            }

            try
            {
                Assembly assembly = info.Instance.GetType().Assembly;
                _fpvControllerType = assembly.GetType(FpvControllerTypeName, throwOnError: false);
                if (_fpvControllerType == null)
                    return;

                const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
                _fpvBodyShownProp = _fpvControllerType.GetProperty(FpvBodyShownMemberName, flags);
                if (_fpvBodyShownProp != null && _fpvBodyShownProp.PropertyType == typeof(bool))
                {
                    MethodInfo getter = _fpvBodyShownProp.GetGetMethod(nonPublic: true);
                    _fpvBodyShownIsStatic = getter != null && getter.IsStatic;
                }
                else
                {
                    _fpvBodyShownProp = null;
                    _fpvBodyShownField = _fpvControllerType.GetField(FpvBodyShownMemberName, flags);
                    if (_fpvBodyShownField != null && _fpvBodyShownField.FieldType == typeof(bool))
                        _fpvBodyShownIsStatic = _fpvBodyShownField.IsStatic;
                    else
                        _fpvBodyShownField = null;
                }

                if (!_fpvBodyShownIsStatic)
                {
                    const BindingFlags staticFlags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
                    _fpvInstanceProp = _fpvControllerType.GetProperty("Instance", staticFlags);
                    _fpvInstanceField = _fpvControllerType.GetField("Instance", staticFlags)
                        ?? _fpvControllerType.GetField("_instance", staticFlags);
                }
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][CameraTrace] FPV reflection probe failed: {ex.Message}");
            }
        }

        private static int ReadFpvBodyShown(PlayerControllerB player)
        {
            if (_fpvBodyShownProp == null && _fpvBodyShownField == null)
                return -1;

            try
            {
                object target = null;
                if (!_fpvBodyShownIsStatic)
                {
                    if (_cachedFpvControllerComponent != null)
                        target = _cachedFpvControllerComponent;
                    else if (_fpvInstanceProp != null)
                        target = _fpvInstanceProp.GetValue(null, null);
                    else if (_fpvInstanceField != null)
                        target = _fpvInstanceField.GetValue(null);
                    else if (_fpvControllerType != null && typeof(Component).IsAssignableFrom(_fpvControllerType) && player != null)
                    {
                        _cachedFpvControllerComponent = player.GetComponent(_fpvControllerType);
                        target = _cachedFpvControllerComponent;
                    }

                    if (target == null)
                        return -1;
                }

                object value = _fpvBodyShownProp != null
                    ? _fpvBodyShownProp.GetValue(target, null)
                    : _fpvBodyShownField.GetValue(target);
                return value is bool shown ? (shown ? 1 : 0) : -1;
            }
            catch
            {
                return -1;
            }
        }

        private static string ResolveBodyMeshName(PlayerControllerB player)
        {
            if (player.thisPlayerModel == null || player.thisPlayerModel.sharedMesh == null)
                return string.Empty;

            string raw = player.thisPlayerModel.sharedMesh.name;
            if (string.IsNullOrEmpty(raw))
                return string.Empty;

            if (raw.IndexOf(',') < 0 && raw.IndexOf('\n') < 0 && raw.IndexOf('\r') < 0)
                return raw;

            return raw.Replace(',', '_').Replace('\r', ' ').Replace('\n', ' ');
        }

        private static string FormatRow(
            int frame,
            float time,
            float dtMs,
            bool isCrouching,
            bool inSpecialAnim,
            int fpvBodyShown,
            Vector3 camLocal,
            float containerLocalY,
            float containerLocalZ,
            float armsMetarigLocalY,
            float armsMetarigLocalZ,
            string bodyMeshName,
            int neckCapEnabled,
            float cameraUp,
            float camLocalEulerX)
        {
            CultureInfo inv = CultureInfo.InvariantCulture;
            RowBuilder.Clear();
            RowBuilder.Append(frame.ToString(inv)).Append(',');
            RowBuilder.Append(time.ToString("F4", inv)).Append(',');
            RowBuilder.Append(dtMs.ToString("F3", inv)).Append(',');
            RowBuilder.Append(isCrouching ? '1' : '0').Append(',');
            RowBuilder.Append(inSpecialAnim ? '1' : '0').Append(',');
            RowBuilder.Append(fpvBodyShown.ToString(inv)).Append(',');
            RowBuilder.Append(camLocal.x.ToString("F5", inv)).Append(',');
            RowBuilder.Append(camLocal.y.ToString("F5", inv)).Append(',');
            RowBuilder.Append(camLocal.z.ToString("F5", inv)).Append(',');
            RowBuilder.Append(containerLocalY.ToString("F5", inv)).Append(',');
            RowBuilder.Append(containerLocalZ.ToString("F5", inv)).Append(',');
            RowBuilder.Append(armsMetarigLocalY.ToString("F5", inv)).Append(',');
            RowBuilder.Append(armsMetarigLocalZ.ToString("F5", inv)).Append(',');
            RowBuilder.Append(bodyMeshName).Append(',');
            RowBuilder.Append(neckCapEnabled.ToString(inv)).Append(',');
            RowBuilder.Append(cameraUp.ToString("F3", inv)).Append(',');
            RowBuilder.Append(camLocalEulerX.ToString("F3", inv));
            return RowBuilder.ToString();
        }
    }
}
