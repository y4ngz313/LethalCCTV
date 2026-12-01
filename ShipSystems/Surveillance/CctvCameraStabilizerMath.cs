using UnityEngine;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Container-level camera position hold math used by CCTVLocalCameraPositionStabilizer and
    /// MonitorFocus exit handback. Positioning the camera container instead of the child gameplay
    /// camera keeps gameplayCamera.localPosition untouched, preventing crouched entry or FPV
    /// camera shifts from baking an offset into localPosition.
    /// </summary>
    internal static class CctvCameraStabilizerMath
    {
        internal static Vector3 ComputeContainerWorldDelta(
            Vector3 currentContainerWorldPosition,
            Vector3 targetContainerWorldPosition)
        {
            return targetContainerWorldPosition - currentContainerWorldPosition;
        }

        internal static Vector3 ApplyContainerHold(
            Vector3 currentContainerWorldPosition,
            Vector3 targetContainerWorldPosition,
            Vector3 childLocalPosition,
            out Vector3 resultingChildLocalPosition)
        {
            Vector3 delta = ComputeContainerWorldDelta(
                currentContainerWorldPosition,
                targetContainerWorldPosition);
            resultingChildLocalPosition = childLocalPosition;
            return currentContainerWorldPosition + delta;
        }
    }
}
