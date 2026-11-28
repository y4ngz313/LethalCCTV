using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Diagnostics;
using Y4NGZCompany.Core.Compat;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static class ContractObjectiveProvider
    {
        private const string API_TYPE_NAME = "Y4NGZCompany.Contracts._Shared.MoonContractObjectiveMarkerApi";
        private const float REFRESH_INTERVAL = 0.25f;

        private static Type _apiType;
        private static MethodInfo _getMarkersMethod;
        private static bool _resolveAttempted;
        private static float _nextRefreshTime;
        private static List<MarkerSnapshot> _cachedMarkers = new List<MarkerSnapshot>(8);
        private static List<MarkerSnapshot> _markerBuffer = new List<MarkerSnapshot>(8);
        private static readonly List<object> PendingMarkers = new List<object>(8);
        private static bool _hasSnapshot;
        private static bool _refreshPending;
        private static bool _prewarmRequested;
        private static int _markerCursor;

        internal readonly struct MarkerSnapshot
        {
            internal readonly string Label;
            internal readonly Vector3 Position;
            internal readonly float Radius;
            internal readonly int ColorKind;
            internal readonly bool IsComplete;

            internal MarkerSnapshot(string label, Vector3 position, float radius, int colorKind, bool isComplete)
            {
                Label = string.IsNullOrWhiteSpace(label) ? "OBJECTIVE" : label;
                Position = position;
                Radius = Mathf.Clamp(radius, 0.35f, 4f);
                ColorKind = colorKind;
                IsComplete = isComplete;
            }
        }

        internal static IReadOnlyList<MarkerSnapshot> CachedMarkers => _cachedMarkers;

        internal static IReadOnlyList<MarkerSnapshot> GetMarkers()
        {
            if (!_prewarmRequested && !_refreshPending)
                StepRefreshMarkers(long.MaxValue);
            return _cachedMarkers;
        }

        internal static void PreparePrewarm()
        {
            _prewarmRequested = true;
        }

        internal static void Clear()
        {
            _cachedMarkers.Clear();
            _markerBuffer.Clear();
            PendingMarkers.Clear();
            _markerCursor = 0;
            _hasSnapshot = false;
            _refreshPending = false;
            _prewarmRequested = false;
            _nextRefreshTime = 0f;
        }

        /// <summary>The API lends its mutable list to several consumers. Capture the references
        /// in the invocation's frame; only reflection over our private snapshot may span frames.
        /// The opaque invocation/capture is timed separately from the budgeted conversion.</summary>
        internal static bool StepRefreshMarkers(long deadline)
        {
            if (!_refreshPending && _hasSnapshot && Time.unscaledTime < _nextRefreshTime)
            {
                _prewarmRequested = false;
                return true;
            }
            if (System.Diagnostics.Stopwatch.GetTimestamp() >= deadline) return false;

            // The one-time API resolve (assembly search, reflection lookup, the
            // "connected" log line) takes a slice of its own; the invoke runs on the next one.
            if (deadline != long.MaxValue && !_refreshPending && _getMarkersMethod == null && !_resolveAttempted)
            {
                long resolveStartedAt = CctvChildTiming.Start();
                TryResolveApi();
                CctvChildTiming.Record("Radar.Prewarm.ContractMarkers.ResolveApi", resolveStartedAt);
                return false;
            }

            if (!_refreshPending)
            {
                _markerBuffer.Clear();
                PendingMarkers.Clear();
                _markerCursor = 0;
                long startedAt = CctvChildTiming.Start();
                try
                {
                    object result = TryResolveApi() ? _getMarkersMethod.Invoke(null, null) : null;
                    if (result is IList list)
                    {
                        for (int i = 0; i < list.Count; i++)
                            PendingMarkers.Add(list[i]);
                    }
                    else if (result is IEnumerable enumerable)
                    {
                        foreach (object item in enumerable)
                            PendingMarkers.Add(item);
                    }
                }
                catch (Exception ex)
                {
                    PendingMarkers.Clear();
                    SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV] Contract objective marker read failed: {ex.Message}");
                }
                CctvChildTiming.Record("Radar.Prewarm.ContractMarkers.InvokeAndCapture", startedAt, PendingMarkers.Count);
                _refreshPending = true;
            }

            long conversionStartedAt = CctvChildTiming.Start();
            int first = _markerCursor;
            while (_markerCursor < PendingMarkers.Count)
            {
                if (System.Diagnostics.Stopwatch.GetTimestamp() >= deadline)
                {
                    CctvChildTiming.Record("Radar.Prewarm.ContractMarkers.Convert", conversionStartedAt, _markerCursor - first);
                    return false;
                }
                AddMarker(PendingMarkers[_markerCursor++]);
            }
            CctvChildTiming.Record("Radar.Prewarm.ContractMarkers.Convert", conversionStartedAt, _markerCursor - first);

            List<MarkerSnapshot> previous = _cachedMarkers;
            _cachedMarkers = _markerBuffer;
            _markerBuffer = previous;
            _markerBuffer.Clear();
            PendingMarkers.Clear();
            _hasSnapshot = true;
            _refreshPending = false;
            _prewarmRequested = false;
            _nextRefreshTime = Time.unscaledTime + REFRESH_INTERVAL;
            return true;
        }

        private static void AddMarker(object item)
        {
            if (item == null)
                return;

            Vector3 position = ReadMember(item, "Position", Vector3.zero);
            if (float.IsNaN(position.x) || float.IsNaN(position.y) || float.IsNaN(position.z))
                return;

            _markerBuffer.Add(new MarkerSnapshot(
                ReadMember(item, "Label", "OBJECTIVE"),
                position,
                ReadMember(item, "Radius", 1f),
                ReadMember(item, "ColorKind", 0),
                ReadMember(item, "IsComplete", false)));
        }

        private static bool TryResolveApi()
        {
            if (_getMarkersMethod != null)
                return true;

            // One attempt, memoized: Contracted is a soft BepInEx dependency of this
            // plugin, so its absence is already final here. Re-probing on a timer would cost a
            // Mono assembly-load probe every retry on a standalone install.
            if (_resolveAttempted)
                return false;
            _resolveAttempted = true;

            _apiType = CompanyAssemblyBridge.ResolveContractedType(API_TYPE_NAME);
            _getMarkersMethod = _apiType?.GetMethod("GetActiveMarkers", BindingFlags.Public | BindingFlags.Static);

            if (_getMarkersMethod != null)
            {
                SurveillanceBootstrap.Log?.LogInfo("[LethalCCTV] Contract objective marker API connected.");
                return true;
            }

            return false;
        }

        private static T ReadMember<T>(object target, string name, T fallback)
        {
            if (target == null)
                return fallback;

            try
            {
                Type type = target.GetType();
                PropertyInfo property = type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
                object value = property != null
                    ? property.GetValue(target)
                    : type.GetField(name, BindingFlags.Public | BindingFlags.Instance)?.GetValue(target);

                if (value == null)
                    return fallback;
                if (value is T typed)
                    return typed;

                return (T)Convert.ChangeType(value, typeof(T));
            }
            catch (Exception ex)
            {
                if (LogGate.Once("LethalCCTV.ContractMarkers.member"))
                    SurveillanceBootstrap.Log?.LogWarning($"[LethalCCTV] Contract objective marker member '{name}' could not be read; the marker uses its default for it this round; check the Contracted version: {ex.Message}");
                return fallback;
            }
        }
    }
}
