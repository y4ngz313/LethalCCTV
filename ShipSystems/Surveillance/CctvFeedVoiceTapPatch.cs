using System;
using System.Reflection;
using System.Threading;
using HarmonyLib;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Cameras;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// The feed sound's voice tap on Dissonance's per-player playback filter (the method the
    /// intercom tap resolves). After it runs, Dissonance's private <c>_temp</c> holds this block's
    /// decoded mono voice; a published <see cref="CctvFeedVoiceTap"/> copies it into its ring
    /// without moving any listener. Skipped when the method or the field is missing, which leaves
    /// the feed sound without voices.
    /// </summary>
    [HarmonyPatch]
    internal static class CctvFeedVoiceTapPatch
    {
        private const string TempFieldName = "_temp";

        private static AccessTools.FieldRef<object, float[]> _temp;
        private static int _capturedFrames;

        /// <summary>The one reference the audio thread reads: a fresh array whenever the set of
        /// bound or releasing taps changes, null when there is none. A published tap is never
        /// reset. Kept here, whose statics are set up at plugin load on the main thread.</summary>
        internal static volatile CctvFeedVoiceTap[] Published;

        internal static bool IsInstalled() => _temp != null && CctvIntercomPaTapPatch.HasPostfix(typeof(CctvFeedVoiceTapPatch));

        /// <summary>Main thread: voice frames captured since the last call.</summary>
        internal static int TakeCapturedFrames() => Interlocked.Exchange(ref _capturedFrames, 0);

        [HarmonyPrepare]
        private static bool Prepare()
        {
            MethodBase target = CctvIntercomPaTapPatch.ResolveTarget();
            Type playback = target != null ? target.DeclaringType : null;
            if (playback != null && AccessTools.Field(playback, TempFieldName) != null)
                _temp = AccessTools.FieldRefAccess<float[]>(playback, TempFieldName);
            if (_temp == null)
                SurveillanceBootstrap.Log?.LogWarning(
                    $"[LethalCCTV] Feed sound voice tap skipped: Dissonance playback {(playback == null ? "filter" : TempFieldName)} not found; the feed plays no voices.");
            return _temp != null;
        }

        [HarmonyTargetMethod]
        private static MethodBase TargetMethod()
        {
            return CctvIntercomPaTapPatch.ResolveTarget();
        }

        // Audio thread: one volatile read of the published taps, a reference compare per tap, then
        // only that tap's objects. No allocation and no Unity API.
        [HarmonyPostfix]
        private static void Postfix(object __instance, float[] data, int channels)
        {
            CctvFeedVoiceTap[] taps = Published;
            if (taps == null || data == null || channels <= 0)
                return;
            for (int i = 0; i < taps.Length; i++)
            {
                CctvFeedVoiceTap tap = taps[i];
                if (!ReferenceEquals(tap.Target, __instance))
                    continue;
                int frames = tap.Capture(_temp(__instance), data.Length / channels);
                if (frames > 0)
                    Interlocked.Add(ref _capturedFrames, frames);
                if (tap.TakeMuteBlock())
                    Array.Clear(data, 0, data.Length);
                return;
            }
        }
    }
}
