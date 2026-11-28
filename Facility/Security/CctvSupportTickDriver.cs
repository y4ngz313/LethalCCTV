using UnityEngine;

using Y4NGZCompany.Facility.Cameras;
namespace Y4NGZCompany.Facility.Security
{
    internal sealed class CctvSupportTickDriver : MonoBehaviour
    {
        private void Update()
        {
            CctvSupportState.EnsureInitialized();
            // #1741: publish the round profile before the detection sweep reads it, and run the
            // mark and shutdown responses after the sweep so a trip this frame lands this frame.
            Y4NGZCompany.Facility.Security.SecurityTripDirector.Tick();
            Y4NGZCompany.Facility.Security.CctvSecurityDirector.Tick();
            Y4NGZCompany.Facility.Security.SecurityMarkService.Tick();
            Y4NGZCompany.Facility.Security.SecurityShutdownService.Tick();
            Y4NGZCompany.Facility.Security.CctvCameraShutdownSync.Tick();
            Y4NGZCompany.Facility.Security.MainframeProtocolDirector.Tick();
            // #1741 Y1: every peer, after the sweep (and a client's sighting copy) and the pulse tick,
            // so a lock and a siren blackout that land in the same frame skip the tile flicker.
            Y4NGZCompany.Facility.Security.CctvTripTileReaction.Tick();
            // Local presentation, built once the HUD canvas exists; it draws itself in
            // LateUpdate so it reads the detection sweep above in the same frame.
            CctvSpottingAlertHud.Ensure();
        }
    }
}
