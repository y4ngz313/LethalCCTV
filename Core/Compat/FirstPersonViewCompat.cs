using System;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using GameNetcodeStuff;
using HarmonyLib;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.ShipSystems.Surveillance;

namespace Y4NGZCompany.Core.Compat
{
    // Soft-dependency bridge for seechela "First Person View" (FPV).
    //
    // Why this exists: FPV shows the player's real body in first person and hides
    // the vanilla arms mesh. In any special interaction animation other than its
    // two known seats it decides "show body, no vanilla arms", and it writes
    // thisPlayerModelArms.enabled twice a frame: from its PlayerControllerB.LateUpdate
    // postfix and again before every camera render. Two seats here hold
    // inSpecialInteractAnimation and present the vanilla arms mesh themselves:
    //
    //   CCTV operator station -> the obstructor mask hides the body. Under FPV the
    //                            operator would see neither: the mask keeps the body
    //                            off and FPV keeps the arms off. FPV's render-time
    //                            write lands after every LateUpdate, so the mask's
    //                            per-frame re-assert cannot win.
    //   Facility mainframe    -> the typing arms show and the camera moves off the
    //                            head to the screen. Under FPV the shown body would
    //                            fill the view in front of the screen.
    //
    // FPV also keeps shifting the gameplay camera both seats drive.
    //
    // FPV already has the state both seats need: its couch seat, where it hides
    // the body, shows the vanilla arms, and restores the head, visor and camera
    // shift. Two patches put a seated local player into that state:
    //
    //   LocalBodyViewController.IsCouch  -> true while a seat owns the local body
    //   FirstPersonBody.SetFpArmsEnabled -> the arms follow the seat: the mask's arms
    //                                       (hidden through the begin window, shown
    //                                       in the session) or the mainframe's
    //                                       typing arms
    //
    // A third keeps the camera where the seat hands it back:
    //
    //   ShiftState.Reset                 -> skipped while a seat owns the local body
    //
    // FPV's forward camera shift has memory: it grows as you look down and only
    // shrinks again on look, turn or move input. Its couch path resets that memory
    // every frame, so without the skip FPV works out a smaller shift after the seat
    // and the camera pops 0.10 m back one frame after the exit ends. With the reset
    // skipped FPV resumes with the shift it had at entry, which is the pose the
    // seat hands back.
    //
    // FPV's public API (FirstPersonViewApi.ExternalSuppression) only scales the
    // camera shift and cannot switch the arms, hence the patches. None of the
    // targets is public API, so each is resolved by name. If either of the first
    // two is missing, nothing is patched, one warning is logged and FPV behaves as
    // it does without this bridge. If only the third is missing the hands still
    // work and one warning says the camera shifts on exit.
    //
    // The patches go in at plugin load, not at the first session: IsCouch is small
    // enough for Mono to inline into FPV's per-frame tick, and a patch only reaches
    // callers compiled after it. The soft BepInDependency on LethalCCTVPlugin makes
    // FPV chainload first so its types exist by then.
    //
    // Only the LOCAL player is ever affected (FPV ticks the local player only), and
    // everything no-ops when the plugin is absent.
    internal static class FirstPersonViewCompat
    {
        public const string PLUGIN_GUID = "com.seeya.firstpersonview";

        private const string ControllerTypeName = "FirstPersonView.LocalBodyViewController";
        private const string CouchMethodName = "IsCouch";
        private const string BodyTypeName = "FirstPersonView.FirstPersonBody";
        private const string ArmsMethodName = "SetFpArmsEnabled";
        private const string ShiftTypeName = "FirstPersonView.ShiftState";
        private const string ShiftResetMethodName = "Reset";

        private static bool _installAttempted;
        private static Harmony _harmony;
        private static MethodInfo _shiftResetMethod;
        private static object _lastShiftState;
        private static readonly FirstPersonViewStandDownPolicy _standDownPolicy = new FirstPersonViewStandDownPolicy();

        /// <summary>Patches FPV once. Does nothing when FPV is not installed.</summary>
        internal static void Install()
        {
            if (_installAttempted)
                return;
            _installAttempted = true;

            if (!Chainloader.PluginInfos.TryGetValue(PLUGIN_GUID, out PluginInfo info))
                return;

            try
            {
                Assembly assembly = !(info.Instance is null) ? info.Instance.GetType().Assembly : null;
                if (assembly == null)
                {
                    LogUnavailable("the plugin instance is not loaded yet");
                    return;
                }

                MethodInfo couch = ResolveStatic(
                    assembly, ControllerTypeName, CouchMethodName, typeof(bool), typeof(PlayerControllerB));
                MethodInfo arms = ResolveStatic(
                    assembly, BodyTypeName, ArmsMethodName, typeof(void), typeof(PlayerControllerB), typeof(bool));
                if (couch == null || arms == null)
                {
                    LogUnavailable(
                        couch == null
                            ? ControllerTypeName + "." + CouchMethodName + "(PlayerControllerB) was not found"
                            : BodyTypeName + "." + ArmsMethodName + "(PlayerControllerB, bool) was not found");
                    return;
                }

                const BindingFlags patchFlags = BindingFlags.NonPublic | BindingFlags.Static;
                MethodInfo couchPostfix = typeof(FirstPersonViewCompat).GetMethod(nameof(CouchPostfix), patchFlags);
                MethodInfo armsPrefix = typeof(FirstPersonViewCompat).GetMethod(nameof(ArmsPrefix), patchFlags);

                _harmony = new Harmony(SurveillancePluginInfo.PLUGIN_GUID + ".FirstPersonView");
                _harmony.Patch(couch, postfix: new HarmonyMethod(couchPostfix));
                _harmony.Patch(arms, prefix: new HarmonyMethod(armsPrefix));
                PatchCameraHold(assembly);
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV] First Person View {info.Metadata.Version} operator stand-down patched (#2012).");
            }
            catch (Exception ex)
            {
                // A half-applied pair would show the arms while FPV still shifts the camera.
                try { _harmony?.UnpatchSelf(); } catch { }
                _harmony = null;
                LogUnavailable($"patch failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        internal static void ResetRound()
        {
            _standDownPolicy.Reset();
            _lastShiftState = null;
        }

        internal static void Shutdown()
        {
            try { _harmony?.UnpatchSelf(); } catch { }
            _harmony = null;
            _shiftResetMethod = null;
            _lastShiftState = null;
            _installAttempted = false;
            _standDownPolicy.Reset();
        }

        // Optional: without it the hands still work and only the exit camera shifts.
        private static void PatchCameraHold(Assembly assembly)
        {
            try
            {
                MethodInfo reset = assembly.GetType(ShiftTypeName, throwOnError: false)?.GetMethod(
                    ShiftResetMethodName,
                    BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance,
                    binder: null,
                    types: Type.EmptyTypes,
                    modifiers: null);
                if (reset == null)
                {
                    LogCameraHoldUnavailable(ShiftTypeName + "." + ShiftResetMethodName + "() was not found");
                    return;
                }

                _shiftResetMethod = reset;
                MethodInfo prefix = typeof(FirstPersonViewCompat).GetMethod(
                    nameof(ShiftResetPrefix), BindingFlags.NonPublic | BindingFlags.Static);
                _harmony.Patch(reset, prefix: new HarmonyMethod(prefix));
            }
            catch (Exception ex)
            {
                _shiftResetMethod = null;
                LogCameraHoldUnavailable($"patch failed: {ex.GetType().Name}: {ex.Message}");
            }
        }

        private static MethodInfo ResolveStatic(
            Assembly assembly,
            string typeName,
            string methodName,
            Type returnType,
            params Type[] parameterTypes)
        {
            Type type = assembly.GetType(typeName, throwOnError: false);
            MethodInfo method = type?.GetMethod(
                methodName,
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static,
                binder: null,
                types: parameterTypes,
                modifiers: null);
            return method != null && method.ReturnType == returnType ? method : null;
        }

        private static void LogUnavailable(string reason)
        {
            SurveillanceBootstrap.Log?.LogWarning(
                "[LethalCCTV] First Person View operator stand-down unavailable: " + reason +
                ". The CCTV operator hands stay hidden and the mainframe shows your body while First Person View is installed (#2012).");
        }

        private static void LogCameraHoldUnavailable(string reason)
        {
            SurveillanceBootstrap.Log?.LogWarning(
                "[LethalCCTV] First Person View camera hold unavailable: " + reason +
                ". The camera shifts slightly when you leave the CCTV operator station or the mainframe (#2012).");
        }

        // A seat owns the local body: the operator station's obstructor mask, else the mainframe.
        private static bool TryGetSeatArms(PlayerControllerB player, out bool armsVisible, out bool enteredCrouching)
        {
            if (MonitorFocus.TryGetLocalObstructorMaskArms(player, out armsVisible, out enteredCrouching))
                return true;

            return MainframeInteractionSession.TryGetLocalSeatArms(player, out armsVisible, out enteredCrouching);
        }

        // Parameters are bound by position so a renamed FPV parameter cannot break the patch.
        private static void CouchPostfix(PlayerControllerB __0, ref bool __result)
        {
            bool owned = TryGetSeatArms(__0, out _, out bool enteredCrouching);
            bool currentCrouching = __0 != null && __0.isCrouching;
            bool? reportedEntryCrouching = owned ? enteredCrouching : (bool?)null;

            _standDownPolicy.Observe(
                owned,
                currentCrouching,
                reportedEntryCrouching,
                out bool transitioned,
                out bool needsExitShiftReset);

            if (transitioned)
            {
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][FirstPersonView] stand-down {(owned ? "begin" : "end")} " +
                    $"frame={Time.frameCount} entryCrouch={_standDownPolicy.EntryCrouching} " +
                    $"curCrouch={currentCrouching} exitReset={needsExitShiftReset}.");
            }

            if (needsExitShiftReset)
                TryRunExitShiftReset();

            if (owned)
                __result = true;
        }

        private static void ArmsPrefix(PlayerControllerB __0, ref bool __1)
        {
            if (TryGetSeatArms(__0, out bool armsVisible, out _))
                __1 = armsVisible;
        }

        // False skips FPV's reset while seated with unchanged posture so pre-seat camera shift
        // survives the session; true lets FPV reset when crouch posture changed across the seat.
        private static bool ShiftResetPrefix(object __instance)
        {
            if (__instance != null)
                _lastShiftState = __instance;

            PlayerControllerB local = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            bool owned = TryGetSeatArms(local, out _, out bool enteredCrouching);
            bool currentCrouching = local != null && local.isCrouching;
            return _standDownPolicy.ShouldAllowShiftReset(
                owned,
                currentCrouching,
                owned ? enteredCrouching : (bool?)null);
        }

        private static void TryRunExitShiftReset()
        {
            if (_shiftResetMethod == null || _lastShiftState == null)
                return;

            try
            {
                _shiftResetMethod.Invoke(_lastShiftState, null);
            }
            catch (Exception ex)
            {
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV][FirstPersonView] Exit ShiftState.Reset failed: {ex.Message}");
            }
        }
    }
}
