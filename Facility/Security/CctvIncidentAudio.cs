using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Mainframe;
using Y4NGZCompany.Facility.Shared;

namespace Y4NGZCompany.Facility.Security
{
    internal static class CctvIncidentAudio
    {
        internal static void Play(MainframeSupport carrier, Vector3 position, bool alert)
        {
            string file = alert ? "ui_submit_mx_7.ogg" : "retro_computer_beep_mx_1.ogg";
            FacilityAudioClipLoader.Request(SurveillanceBootstrap.Instance, file, clip =>
            {
                if (clip == null || carrier == null || !carrier.IsSpawned || carrier != MainframeSupport.Active)
                    return;

                var sound = new GameObject("CCTV incident");
                sound.transform.position = position;
                AudioSource source = sound.AddComponent<AudioSource>();
                source.spatialBlend = 1f;
                source.rolloffMode = AudioRolloffMode.Linear;
                source.minDistance = 3f;
                source.maxDistance = 16f;
                source.pitch = alert ? 1f : 0.75f;
                source.PlayOneShot(clip, 0.8f);
                Object.Destroy(sound, clip.length / source.pitch + 0.1f);
            });
        }
    }
}
