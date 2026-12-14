using HarmonyLib;
using UnityEngine;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Mirrors a one-shot a tracked enemy source plays onto the station speaker. Unarmed (the feed
    /// sound off) it costs one static bool read; the mirror sources are never tracked, so their own
    /// PlayOneShot returns at the lookup.
    /// </summary>
    [HarmonyPatch]
    internal static class CctvFeedOneShotPatch
    {
        [HarmonyPatch(typeof(AudioSource), nameof(AudioSource.PlayOneShot), new[] { typeof(AudioClip), typeof(float) })]
        [HarmonyPostfix]
        private static void PlayOneShotPostfix(AudioSource __instance, AudioClip __0, float __1)
        {
            if (!CctvFeedSound.OneShotArmed)
                return;
            CctvFeedSound.OnPlayOneShot(__instance, __0, __1);
        }
    }

    /// <summary>Vanilla resets every remote voice to 3D every 2 s: the feed sound forces its far
    /// voices back to 2D straight after.</summary>
    [HarmonyPatch]
    internal static class CctvFeedSoundVoicePatch
    {
        [HarmonyPatch(typeof(StartOfRound), nameof(StartOfRound.UpdatePlayerVoiceEffects))]
        [HarmonyPostfix]
        private static void UpdatePlayerVoiceEffectsPostfix()
        {
            CctvFeedSound.OnVoiceEffectsUpdated();
        }
    }
}
