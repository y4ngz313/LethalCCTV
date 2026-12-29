using System;
using System.IO;
using System.Reflection;
using GameNetcodeStuff;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCore.Diagnostics;
using Y4NGZCore.Interop;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Reflection-only consumer of the Y4NGZInteractions live-body API, which
    /// runs every CCTV operator session. A pack that cannot register logs one
    /// Error, and the operator then has no seated animation.
    /// </summary>
    internal static class CCTVOperatorInteractionsBridge
    {
        internal const float EnterClipLengthSeconds = 33f / 30f;
        internal const float ExitClipLengthSeconds = 0.87f;

        private const string PackId = "y4ngz.cctv.operator";
        private const string WorldInteractionId = "y4ngz.cctv.operator";
        private const string WorldManifestFileName = "y4ngz-cctv-operator.manifest.json";
        private const string WorldBundleFileName = "y4ngz-cctv-playeranimations.animationbundle";
        private const string WorldBundleInternalName = "y4ngzcctvplayeranimations";
        private const string WorldControllerName = "Y4NGZ_CCTV_PlayerMetarig";
        private const string ViewmodelInteractionId = "y4ngz.cctv.operator.viewmodel";
        private const string ViewmodelManifestFileName = "y4ngz-cctv-operator-viewmodel.manifest.json";
        private const string ViewmodelBundleFileName = "y4ngz-cctv-viewmodel.animationbundle";
        private const string ViewmodelBundleInternalName = "y4ngzcctvviewmodel";
        private const string ViewmodelPrefabName = "Y4NGZ_CCTV_LocalViewmodel";
        private const string ViewmodelControllerName = "Y4NGZ_CCTV_LocalViewmodel";
        private const float RegistrationRetrySeconds = 5f;
        /// <summary>Ceiling for the transient-failure backoff: the delay
        /// doubles from RegistrationRetrySeconds (5, 10, 20, 40) and then holds here.</summary>
        private const float MaxRegistrationBackoffSeconds = 60f;
        private const string StartFailureLogKey = "LethalCCTV.ApiPort.startFailed";

        private static readonly BindingFlags ApiFlags = BindingFlags.Public | BindingFlags.Static;

        private static bool _typesResolved;
        private static bool _packRegistered;
        private static bool _resolutionFailureLogged;
        private static bool _packFailureLogged;
        private static bool _transientRegistrationLogged;
        private static float _nextRegistrationRetryAt;
        /// <summary>Set once a registration attempt fails for a reason that cannot
        /// change while the process runs (assets absent from disk, manifest contract mismatch,
        /// the Interactions API lacking a required member), so the 5s retry stops walking every loaded
        /// assembly and stat-ing four files.</summary>
        private static bool _registrationAbandoned;
        /// <summary>Current transient-failure delay; 0 until the first one.</summary>
        private static float _registrationBackoffSeconds;

        private static Type _apiType;
        private static Type _packDefinitionType;
        private static Type _interactionDefinitionType;
        private static Type _presentationKindType;
        private static Type _requestType;
        private static Type _handleType;
        private static Type _stopReasonType;
        private static MethodInfo _tryRegisterInteractionPack;
        private static MethodInfo _tryStartInteraction;
        private static MethodInfo _tryBeginInteractionExit;
        private static MethodInfo _tryStopInteraction;
        private static MethodInfo _isInteractionActive;
        private static MethodInfo _trySetInteractionBool;
        private static MethodInfo _trySetInteractionInt;
        private static MethodInfo _tryFireInteractionTrigger;

        internal static void Initialize()
        {
            TryRegisterPack(forceRetry: true, out _);
        }

        internal static void Tick()
        {
            if (!_packRegistered && !_registrationAbandoned)
                TryRegisterPack(forceRetry: false, out _);
        }

        internal static void Shutdown()
        {
            _typesResolved = false;
            _packRegistered = false;
            _resolutionFailureLogged = false;
            _packFailureLogged = false;
            _transientRegistrationLogged = false;
            _nextRegistrationRetryAt = 0f;
            _registrationAbandoned = false;
            _registrationBackoffSeconds = 0f;
            _apiType = null;
            _packDefinitionType = null;
            _interactionDefinitionType = null;
            _presentationKindType = null;
            _requestType = null;
            _handleType = null;
            _stopReasonType = null;
            _tryRegisterInteractionPack = null;
            _tryStartInteraction = null;
            _tryBeginInteractionExit = null;
            _tryStopInteraction = null;
            _isInteractionActive = null;
            _trySetInteractionBool = null;
            _trySetInteractionInt = null;
            _tryFireInteractionTrigger = null;
        }

        internal static bool TryStart(
            PlayerControllerB player,
            bool useDedicatedLocalViewmodel,
            out object handle,
            out string reason)
        {
            handle = null;
            reason = string.Empty;

            if (player == null)
            {
                reason = "player_missing";
                return false;
            }
            long startStepT = CctvChairEventTimer.Start();
            bool registered = TryRegisterPack(forceRetry: true, out reason);
            CctvChairEventTimer.Stop("Bridge.TryStart.register", startStepT);
            if (!registered)
                return false;

            try
            {
                startStepT = CctvChairEventTimer.Start();
                object request = Activator.CreateInstance(_requestType);
                SetProperty(request, "Player", player);
                SetProperty(request, "PackId", PackId);
                SetProperty(
                    request,
                    "InteractionId",
                    useDedicatedLocalViewmodel ? ViewmodelInteractionId : WorldInteractionId);
                Y4NGZCore.Interop.InteractionsBridge.ApplyPriorityConflictPolicy(
                    request, "StationOrMovement");

                object[] args = { request, null, null };
                CctvChairEventTimer.Stop("Bridge.TryStart.request-fill", startStepT);
                bool started;
                startStepT = CctvChairEventTimer.Start();
                try
                {
                    started = (bool)_tryStartInteraction.Invoke(null, args);
                }
                finally
                {
                    // The third-party Y4NGZInteractions TryStartInteraction: out of CCTV's hands.
                    CctvChairEventTimer.Stop("Bridge.TryStart.api-invoke", startStepT);
                }
                handle = args[1];
                reason = args[2] as string ?? string.Empty;
                if (!started || handle == null)
                {
                    handle = null;
                    if (string.IsNullOrWhiteSpace(reason))
                        reason = "interaction_start_rejected";
                    return false;
                }

                startStepT = CctvChairEventTimer.Start();
                bool seatedSet = TrySetBool(handle, Y4NGZPlayerAnimationBridge.SeatedBool, true);
                CctvChairEventTimer.Stop("Bridge.TryStart.set-seated", startStepT);
                if (!seatedSet)
                {
                    TryStop(handle, "Interrupted");
                    handle = null;
                    reason = "seated_parameter_rejected";
                    return false;
                }

                return true;
            }
            catch (Exception e)
            {
                reason = "interaction_start_exception:" + Unwrap(e);
                handle = null;
                return false;
            }
        }

        internal static bool TryBeginExit(object handle, out string reason)
        {
            reason = string.Empty;
            if (handle == null || !_typesResolved || _tryBeginInteractionExit == null)
            {
                reason = "interaction_exit_api_unavailable";
                return false;
            }

            try
            {
                object[] args = { handle, null };
                bool began = (bool)_tryBeginInteractionExit.Invoke(null, args);
                reason = args[1] as string ?? string.Empty;
                return began;
            }
            catch (Exception e)
            {
                reason = "interaction_exit_exception:" + Unwrap(e);
                return false;
            }
        }

        internal static bool TryStop(object handle, string stopReasonName)
        {
            if (handle == null || !_typesResolved || _tryStopInteraction == null)
                return false;

            try
            {
                object stopReason = Enum.Parse(
                    _stopReasonType,
                    string.IsNullOrWhiteSpace(stopReasonName) ? "Interrupted" : stopReasonName);
                return (bool)_tryStopInteraction.Invoke(null, new[] { handle, stopReason });
            }
            catch (Exception e)
            {
                LogApiFailureOnce(
                    "LethalCCTV.ApiPort.stopFailed",
                    $"[LethalCCTV][ApiPort] stop_failed handle={FormatHandle(handle)} reason='{Unwrap(e)}'.",
                    e);
                return false;
            }
        }

        internal static bool IsActive(object handle)
        {
            if (handle == null || !_typesResolved || _isInteractionActive == null)
                return false;

            try
            {
                return (bool)_isInteractionActive.Invoke(null, new[] { handle });
            }
            catch (Exception e)
            {
                LogApiFailureOnce(
                    "LethalCCTV.ApiPort.activeCheckFailed",
                    $"[LethalCCTV][ApiPort] active_check_failed handle={FormatHandle(handle)} reason='{Unwrap(e)}'.",
                    e);
                return false;
            }
        }

        internal static bool TrySetBool(object handle, string parameterName, bool value)
        {
            return InvokeParameterMethod(
                _trySetInteractionBool,
                handle,
                parameterName,
                value);
        }

        internal static bool TrySetInt(object handle, string parameterName, int value)
        {
            return InvokeParameterMethod(
                _trySetInteractionInt,
                handle,
                parameterName,
                value);
        }

        internal static bool TryFireTrigger(object handle, string parameterName)
        {
            if (handle == null || string.IsNullOrWhiteSpace(parameterName) ||
                !_typesResolved || _tryFireInteractionTrigger == null)
            {
                return false;
            }

            try
            {
                return (bool)_tryFireInteractionTrigger.Invoke(
                    null,
                    new object[] { handle, parameterName });
            }
            catch (Exception e)
            {
                LogApiFailureOnce(
                    "LethalCCTV.ApiPort.fireTriggerFailed",
                    $"[LethalCCTV][ApiPort] Interactions {_tryFireInteractionTrigger.Name} threw '{Unwrap(e)}'; the operator button-press and joystick triggers are skipped; check that Y4NGZInteractions matches this LethalCCTV version.",
                    e);
                return false;
            }
        }

        internal static string FormatHandle(object handle)
        {
            return handle != null ? handle.ToString() : "<null>";
        }

        private static bool TryRegisterPack(bool forceRetry, out string reason)
        {
            reason = string.Empty;
            if (_packRegistered)
                return true;
            if (!forceRetry && Time.realtimeSinceStartup < _nextRegistrationRetryAt)
            {
                reason = "registration_retry_throttled";
                return false;
            }
            if (!TryResolveApi(out reason))
            {
                // Only an Interactions assembly loading can change this, and the assembly-load
                // hook reports that.
                AbandonRegistration(rearmOnAssemblyLoad: true);
                return false;
            }

            string assetRootPath = GetPluginDirectory();
            string worldManifestPath = Path.Combine(assetRootPath, WorldManifestFileName);
            string worldBundlePath = Path.Combine(assetRootPath, WorldBundleFileName);
            string viewmodelManifestPath = Path.Combine(assetRootPath, ViewmodelManifestFileName);
            string viewmodelBundlePath = Path.Combine(assetRootPath, ViewmodelBundleFileName);
            string[] requiredFiles =
            {
                worldManifestPath,
                worldBundlePath,
                viewmodelManifestPath,
                viewmodelBundlePath,
            };
            for (int i = 0; i < requiredFiles.Length; i++)
            {
                if (!File.Exists(requiredFiles[i]))
                {
                    reason = "pack_asset_missing:" + requiredFiles[i];
                    LogPackFailureOnce(reason);
                    AbandonRegistration(rearmOnAssemblyLoad: false);
                    return false;
                }
            }

            try
            {
                string worldManifestJson = File.ReadAllText(worldManifestPath);
                string viewmodelManifestJson = File.ReadAllText(viewmodelManifestPath);
                if (!InteractionsBridge.TryReadManifest(worldManifestJson, out InteractionsBridge.ManifestFields worldManifest, out string manifestDetail))
                {
                    reason = $"manifest_parse_failed:{worldManifestPath} {manifestDetail}";
                    LogPackFailureOnce(reason);
                    AbandonRegistration(rearmOnAssemblyLoad: false);
                    return false;
                }
                if (!InteractionsBridge.TryReadManifest(viewmodelManifestJson, out InteractionsBridge.ManifestFields viewmodelManifest, out manifestDetail))
                {
                    reason = $"manifest_parse_failed:{viewmodelManifestPath} {manifestDetail}";
                    LogPackFailureOnce(reason);
                    AbandonRegistration(rearmOnAssemblyLoad: false);
                    return false;
                }
                if (!ValidateWorldManifest(worldManifest, out manifestDetail))
                {
                    reason = $"manifest_contract_mismatch:{worldManifestPath} {manifestDetail}";
                    LogPackFailureOnce(reason);
                    AbandonRegistration(rearmOnAssemblyLoad: false);
                    return false;
                }
                if (!ValidateViewmodelManifest(viewmodelManifest, out manifestDetail))
                {
                    reason = $"manifest_contract_mismatch:{viewmodelManifestPath} {manifestDetail}";
                    LogPackFailureOnce(reason);
                    AbandonRegistration(rearmOnAssemblyLoad: false);
                    return false;
                }

                object worldInteraction = CreateInteractionDefinition(
                    WorldInteractionId,
                    "BodyWorld",
                    worldManifestJson);
                object viewmodelInteraction = CreateInteractionDefinition(
                    ViewmodelInteractionId,
                    "DedicatedLocalViewmodel",
                    viewmodelManifestJson);

                Array interactions = Array.CreateInstance(_interactionDefinitionType, 2);
                interactions.SetValue(worldInteraction, 0);
                interactions.SetValue(viewmodelInteraction, 1);

                object pack = Activator.CreateInstance(_packDefinitionType);
                SetProperty(pack, "PackId", PackId);
                SetProperty(pack, "Version", SurveillancePluginInfo.PLUGIN_VERSION);
                SetProperty(pack, "AssetRootPath", assetRootPath);
                SetProperty(pack, "Interactions", interactions);

                object[] args = { pack, null };
                bool registered = (bool)_tryRegisterInteractionPack.Invoke(null, args);
                reason = args[1] as string ?? string.Empty;
                if (!registered && string.Equals(reason, "pack_already_registered", StringComparison.OrdinalIgnoreCase))
                    registered = true;

                if (!registered)
                {
                    if (reason.IndexOf("not_initialized", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        ScheduleRegistrationRetry();
                        if (!_transientRegistrationLogged)
                        {
                            _transientRegistrationLogged = true;
                            SurveillanceBootstrap.Log?.LogInfo(
                                "[LethalCCTV][ApiPort] pack_registration_deferred reason='" + reason +
                                "'; retrying after Interactions initializes.");
                        }
                        return false;
                    }

                    LogPackFailureOnce("registration_failed:" + reason);
                    // Might be transient, so back off rather than latch permanently.
                    ScheduleRegistrationBackoff();
                    return false;
                }

                _packRegistered = true;
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][ApiPort] pack_registered pack='{PackId}' " +
                    $"worldBundle='{worldBundlePath}' worldController='{WorldControllerName}' " +
                    $"viewmodelBundle='{viewmodelBundlePath}' viewmodelPrefab='{ViewmodelPrefabName}'.");
                return true;
            }
            catch (Exception e)
            {
                reason = "registration_exception:" + Unwrap(e);
                LogPackFailureOnce(reason);
                // A one-off throw must be able to self-heal.
                ScheduleRegistrationBackoff();
                return false;
            }
        }

        private static object CreateInteractionDefinition(
            string interactionId,
            string presentationKind,
            string manifestJson)
        {
            object interaction = Activator.CreateInstance(_interactionDefinitionType);
            SetProperty(interaction, "InteractionId", interactionId);
            SetProperty(
                interaction,
                "PresentationKind",
                Enum.Parse(_presentationKindType, presentationKind));
            SetProperty(interaction, "ManifestJson", manifestJson);
            return interaction;
        }

        private static bool TryResolveApi(out string reason)
        {
            reason = string.Empty;
            if (_typesResolved)
                return true;

            try
            {
                if (!InteractionsBridge.TryResolveApiTypes(
                        null,
                        null,
                        null,
                        out InteractionsBridge.ApiTypes types,
                        out _))
                {
                    // Interactions is a hard dependency, so missing types mean a version mismatch.
                    reason = "required_api_types_missing";
                    LogResolutionFailureOnce(reason);
                    return false;
                }

                _apiType = types.Api;
                _packDefinitionType = types.PackDefinition;
                _interactionDefinitionType = types.InteractionDefinition;
                _presentationKindType = types.PresentationKind;
                _requestType = types.Request;
                _handleType = types.Handle;
                _stopReasonType = types.StopReason;

                _tryRegisterInteractionPack = _apiType.GetMethod(
                    "TryRegisterInteractionPack", ApiFlags, null,
                    new[] { _packDefinitionType, typeof(string).MakeByRefType() }, null);
                _tryStartInteraction = _apiType.GetMethod(
                    "TryStartInteraction", ApiFlags, null,
                    new[] { _requestType, _handleType.MakeByRefType(), typeof(string).MakeByRefType() }, null);
                _tryBeginInteractionExit = _apiType.GetMethod(
                    "TryBeginInteractionExit", ApiFlags, null,
                    new[] { _handleType, typeof(string).MakeByRefType() }, null);
                _tryStopInteraction = _apiType.GetMethod(
                    "TryStopInteraction", ApiFlags, null,
                    new[] { _handleType, _stopReasonType }, null);
                _isInteractionActive = _apiType.GetMethod(
                    "IsInteractionActive", ApiFlags, null,
                    new[] { _handleType }, null);
                _trySetInteractionBool = _apiType.GetMethod(
                    "TrySetInteractionBool", ApiFlags, null,
                    new[] { _handleType, typeof(string), typeof(bool) }, null);
                _trySetInteractionInt = _apiType.GetMethod(
                    "TrySetInteractionInt", ApiFlags, null,
                    new[] { _handleType, typeof(string), typeof(int) }, null);
                _tryFireInteractionTrigger = _apiType.GetMethod(
                    "TryFireInteractionTrigger", ApiFlags, null,
                    new[] { _handleType, typeof(string) }, null);

                if (_tryRegisterInteractionPack == null || _tryStartInteraction == null ||
                    _tryBeginInteractionExit == null || _tryStopInteraction == null ||
                    _isInteractionActive == null || _trySetInteractionBool == null ||
                    _trySetInteractionInt == null || _tryFireInteractionTrigger == null)
                {
                    reason = "required_api_methods_missing";
                    LogResolutionFailureOnce(reason);
                    return false;
                }

                _typesResolved = true;
                return true;
            }
            catch (Exception e)
            {
                reason = "api_resolution_exception:" + Unwrap(e);
                LogResolutionFailureOnce(reason);
                return false;
            }
        }

        private static bool InvokeParameterMethod(
            MethodInfo method,
            object handle,
            string parameterName,
            object value)
        {
            if (handle == null || string.IsNullOrWhiteSpace(parameterName) ||
                !_typesResolved || method == null)
            {
                return false;
            }

            try
            {
                return (bool)method.Invoke(null, new[] { handle, parameterName, value });
            }
            catch (Exception e)
            {
                LogApiFailureOnce(
                    "LethalCCTV.ApiPort.setParameterFailed." + method.Name,
                    $"[LethalCCTV][ApiPort] Interactions {method.Name} threw '{Unwrap(e)}'; the operator animation parameter '{parameterName}' is not updated; check that Y4NGZInteractions matches this LethalCCTV version.",
                    e);
                return false;
            }
        }

        private static void ScheduleRegistrationRetry()
        {
            _nextRegistrationRetryAt = Time.realtimeSinceStartup + RegistrationRetrySeconds;
        }

        /// <summary>Backoff for failures that MIGHT be transient - the
        /// registration call itself returning false, or throwing. A permanent latch would stop
        /// a one-off throw from ever self-healing. The delay doubles from 5s to a 60s ceiling,
        /// so a transient fault recovers within seconds while a permanent one costs one
        /// attempt a minute.</summary>
        private static void ScheduleRegistrationBackoff()
        {
            _registrationBackoffSeconds = _registrationBackoffSeconds <= 0f
                ? RegistrationRetrySeconds
                : Mathf.Min(_registrationBackoffSeconds * 2f, MaxRegistrationBackoffSeconds);
            _nextRegistrationRetryAt = Time.realtimeSinceStartup + _registrationBackoffSeconds;
        }

        /// <summary>Stops the 5s retry for a failure that cannot resolve itself.
        /// <paramref name="rearmOnAssemblyLoad"/> is only true for "the Interactions assembly is
        /// not loaded yet": that one genuinely can change later, so Core's assembly-load hook
        /// lifts the latch instead of polling. Asset and manifest failures never re-arm - the
        /// files are read from the plugin directory at a fixed path and do not appear mid-session.</summary>
        private static void AbandonRegistration(bool rearmOnAssemblyLoad)
        {
            _registrationAbandoned = true;
            if (rearmOnAssemblyLoad)
                InteractionsBridge.RunWhenInteractionsLoads(RearmAfterInteractionsLoad);
        }

        private static void RearmAfterInteractionsLoad()
        {
            if (!_registrationAbandoned || _packRegistered)
                return;

            _registrationAbandoned = false;
            _resolutionFailureLogged = false;
            _nextRegistrationRetryAt = 0f;
        }

        private static void SetProperty(object target, string propertyName, object value)
        {
            PropertyInfo property = target?.GetType().GetProperty(
                propertyName,
                BindingFlags.Instance | BindingFlags.Public);
            if (property == null || !property.CanWrite)
                throw new MissingMemberException(target?.GetType().FullName, propertyName);
            property.SetValue(target, value, null);
        }

        private static string GetPluginDirectory()
        {
            string directory = Path.GetDirectoryName(
                typeof(CCTVOperatorInteractionsBridge).Assembly.Location);
            return string.IsNullOrWhiteSpace(directory)
                ? AppDomain.CurrentDomain.BaseDirectory
                : directory;
        }

        private static string Unwrap(Exception e)
        {
            Exception inner = e is TargetInvocationException && e.InnerException != null
                ? e.InnerException
                : e;
            return inner.GetType().Name + ": " + inner.Message;
        }

        private static void LogResolutionFailureOnce(string reason)
        {
            if (_resolutionFailureLogged)
                return;
            _resolutionFailureLogged = true;
            SurveillanceBootstrap.Log?.LogError(
                $"[LethalCCTV][ApiPort] api_unavailable reason='{reason}'; the CCTV operator chair animation is off this session.");
        }

        private static void LogPackFailureOnce(string reason)
        {
            if (_packFailureLogged)
                return;
            _packFailureLogged = true;
            SurveillanceBootstrap.Log?.LogError(
                $"[LethalCCTV][ApiPort] pack_unavailable reason='{reason}'; the CCTV operator chair animation is off this session.");
        }

        /// <summary>
        /// Reports an operator session the API would not start. The first in a
        /// session is a Warning; later ones are Debug, and so is one whose
        /// cause the api_unavailable or pack_unavailable Error already reported.
        /// </summary>
        internal static void LogStartFailure(string scope, string player, string reason)
        {
            string line =
                $"[LethalCCTV][ApiPort] session_start_failed scope={scope} player={player} reason='{reason}'; " +
                "the operator has no seated animation for this entry.";
            bool alreadyReported = !_packRegistered && (_resolutionFailureLogged || _packFailureLogged);
            if (!alreadyReported && LogGate.Once(StartFailureLogKey, LogScope.Session))
                SurveillanceBootstrap.Log?.LogWarning(line);
            else
                SurveillanceBootstrap.Log?.LogDebug(line);
        }

        private static void LogApiFailureOnce(string gateKey, string warning, Exception e)
        {
            SurveillanceBootstrap.Log?.LogDebug($"[LethalCCTV][ApiPort] detail for {gateKey}: {e}");
            if (!LogGate.Once(gateKey))
                return;
            SurveillanceBootstrap.Log?.LogWarning(warning);
        }

        /// <summary>
        /// Reports the first failing comparison with its expected and actual values.
        /// </summary>
        private static bool ValidateWorldManifest(
            InteractionsBridge.ManifestFields manifest,
            out string detail)
        {
            if (!RequireSection(manifest, "manifest", out detail))
                return false;
            if (!RequireField(manifest.InteractionId, WorldInteractionId, "interactionId", ignoreCase: true, detail: out detail))
                return false;
            if (!RequireField(manifest.BundleInternalName, WorldBundleInternalName, "bundleInternalName", ignoreCase: true, detail: out detail))
                return false;
            if (!RequireSection(manifest.Body, "body", out detail))
                return false;
            if (!manifest.Body.Enabled)
            {
                detail = "field=body.enabled expected='True' actual='False'";
                return false;
            }
            if (!RequireField(manifest.Body.BundleFileName, WorldBundleFileName, "body.bundleFileName", ignoreCase: true, detail: out detail))
                return false;
            return RequireField(
                manifest.Body.ControllerAssetName,
                WorldControllerName,
                "body.controllerAssetName",
                ignoreCase: false,
                detail: out detail);
        }

        private static bool ValidateViewmodelManifest(
            InteractionsBridge.ManifestFields manifest,
            out string detail)
        {
            if (!RequireSection(manifest, "manifest", out detail))
                return false;
            if (!RequireField(manifest.InteractionId, ViewmodelInteractionId, "interactionId", ignoreCase: true, detail: out detail))
                return false;
            if (!RequireField(manifest.BundleInternalName, ViewmodelBundleInternalName, "bundleInternalName", ignoreCase: true, detail: out detail))
                return false;
            if (!RequireSection(manifest.LocalViewmodel, "localViewmodel", out detail))
                return false;
            if (!RequireField(manifest.LocalViewmodel.BundleFileName, ViewmodelBundleFileName, "localViewmodel.bundleFileName", ignoreCase: true, detail: out detail))
                return false;
            if (!RequireField(manifest.LocalViewmodel.PrefabAssetName, ViewmodelPrefabName, "localViewmodel.prefabAssetName", ignoreCase: false, detail: out detail))
                return false;
            return RequireField(
                manifest.LocalViewmodel.ControllerAssetName,
                ViewmodelControllerName,
                "localViewmodel.controllerAssetName",
                ignoreCase: false,
                detail: out detail);
        }

        private static bool RequireSection(object section, string field, out string detail)
        {
            if (section != null)
            {
                detail = string.Empty;
                return true;
            }

            detail = $"field={field} expected='object' actual='<null>'";
            return false;
        }

        private static bool RequireField(
            string actual,
            string expected,
            string field,
            bool ignoreCase,
            out string detail)
        {
            StringComparison comparison = ignoreCase
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (string.Equals(actual, expected, comparison))
            {
                detail = string.Empty;
                return true;
            }

            detail =
                $"field={field} expected='{expected}' actual='{(actual ?? "<null>")}' " +
                $"comparison={(ignoreCase ? "OrdinalIgnoreCase" : "Ordinal")}";
            return false;
        }
    }
}
