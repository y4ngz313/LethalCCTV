using System.Collections.Generic;
using UnityEngine;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// The siren of a camera whose room, and every room next door, has no doorway that holds a light bar.
    /// The camera's own lens is the light there; this child carries the sound, so an alarm is never silent.
    /// Local on every peer, like the bars.
    /// </summary>
    internal sealed class CameraSirenVoice : MonoBehaviour
    {
        private const string ObjectName = "SecuritySirenVoice";

        internal static readonly List<CameraSirenVoice> Registered = new List<CameraSirenVoice>();

        private Component _camera;
        internal AudioSource Siren { get; private set; }

        /// <summary>Gives <paramref name="camera"/> its voice; a second call finds the first one.</summary>
        internal static void Ensure(Component camera)
        {
            if (camera == null || camera.transform.Find(ObjectName) != null)
                return;

            var host = new GameObject(ObjectName);
            host.transform.SetParent(camera.transform, worldPositionStays: false);
            AudioSource siren = InteriorAlarmFixture.AddSiren(host);
            CameraSirenVoice voice = host.AddComponent<CameraSirenVoice>();
            voice._camera = camera;
            voice.Siren = siren;
        }

        private void OnEnable()
        {
            if (!Registered.Contains(this))
                Registered.Add(this);
        }

        private void OnDisable()
        {
            InteriorAlarmAudio.Release(Siren);
            Registered.Remove(this);
            InteriorAlarmFixture.ResetSirenWhenUnused();
        }

        private void Update()
        {
            bool alarm = CctvSecurityDirector.IsTimedAlarmActive || MainframeProtocolDirector.IsProtocolAlarmVisualActive;
            // A broken camera stays broken for the round, and its siren with it.
            if (alarm && CctvSecurityCameraRegistry.Find(_camera)?.IsBroken == true)
            {
                enabled = false;
                return;
            }

            InteriorAlarmFixture.TickSiren(alarm);
        }
    }
}
