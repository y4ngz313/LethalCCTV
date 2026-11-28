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
    // Soft-dependency bridge for seechela "First Person View" (#2012).
    //
    // Why this exists: First Person View (FPV) shows the player's real body in
    // first person and hides the vanilla arms mesh. In any special interaction
    // animation other than its two known seats it decides "show body, no vanilla
    // arms", and it writes thisPlayerModelArms.enabled twice a frame: from its
    // PlayerControllerB.LateUpdate postfix and again before every camera render.
    // The CCTV operator session holds inSpecialInteractAnimation, hides the body
    // (the obstructor mask) and presents the vanilla arms mesh. With FPV installed
    // the operator therefore saw neither: the mask keeps the body off and FPV keeps
    // the arms off. FPV's render-time write lands after every LateUpdate, so the
    // mask's per-frame re-assert cannot win, and FPV also keeps shifting the
    // gameplay camera the focus view drives.
    //
    // FPV already has the state the session needs: its couch seat, where it hides
    // the body, shows the vanilla arms, and restores the head, visor and camera
    // shift. Two patches put the operator session into that state:
    //
    //   LocalBodyViewController.IsCouch  -> true while the mask owns the local body
    //   FirstPersonBody.SetFpArmsEnabled -> the arms follow the mask: hidden through
    //                                       the begin window, shown in the session
    //
    // A third keeps the camera where the exit animation hands it back:
    //
    //   ShiftState.Reset                 -> skipped while the mask owns the local body
    //
    // FPV's forward camera shift has memory: it grows as you look down and only
    // shrinks again on look, turn or move input. Its couch path resets that memory
    // every frame, so after the session FPV worked out a smaller shift and the
    // camera popped 0.10 m back one frame after the exit ended. With the reset
    // skipped FPV resumes with the shift it had at entry, which is the pose the
    // exit animation returns to.
    //
    // FPV's public API (FirstPersonViewApi.ExternalSuppression) only scales the
    // camera shift and cannot switch the arms, hence the patches. None of the
    // targets is public API, so each is resolved by name. If either of the first
    // two is missing, nothing is patched, one warning is logged and FPV behaves as
    // before. If only the third is missing the hands still work and one warning
    // says the camera shifts on exit.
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
        private static bool _standDownActive;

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
                Assembly assembly = info.Instance != null ? info.Instance.GetType().Assembly : null;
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

        internal static void Shutdown()
        {
            try { _harmony?.UnpatchSelf(); } catch { }
            _harmony = null;
            _installAttempted = false;
            _standDownActive = false;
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

                MethodInfo prefix = typeof(FirstPersonViewCompat).GetMethod(
                    nameof(ShiftResetPrefix), BindingFlags.NonPublic | BindingFlags.Static);
                _harmony.Patch(reset, prefix: new HarmonyMethod(prefix));
            }
            catch (Exception ex)
            {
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
                ". The CCTV operator hands stay hidden while First Person View is installed (#2012).");
        }

        private static void LogCameraHoldUnavailable(string reason)
        {
            SurveillanceBootstrap.Log?.LogWarning(
                "[LethalCCTV] First Person View camera hold unavailable: " + reason +
                ". The camera shifts slightly when you leave the CCTV operator station (#2012).");
        }

        // Parameters are bound by position so a renamed FPV parameter cannot break the patch.
        private static void CouchPostfix(PlayerControllerB __0, ref bool __result)
        {
            bool owned = MonitorFocus.TryGetLocalObstructorMaskArms(__0, out _);
            if (owned != _standDownActive)
            {
                _standDownActive = owned;
                SurveillanceBootstrap.Log?.LogInfo(
                    $"[LethalCCTV][FirstPersonView] stand-down {(owned ? "begin" : "end")} frame={Time.frameCount}.");
            }

            if (owned)
                __result = true;
        }

        private static void ArmsPrefix(PlayerControllerB __0, ref bool __1)
        {
            if (MonitorFocus.TryGetLocalObstructorMaskArms(__0, out bool armsVisible))
                __1 = armsVisible;
        }

        // False skips FPV's reset, so its camera shift survives the session.
        private static bool ShiftResetPrefix()
        {
            PlayerControllerB local = GameNetworkManager.Instance != null
                ? GameNetworkManager.Instance.localPlayerController
                : null;
            return !MonitorFocus.TryGetLocalObstructorMaskArms(local, out _);
        }
    }
}
