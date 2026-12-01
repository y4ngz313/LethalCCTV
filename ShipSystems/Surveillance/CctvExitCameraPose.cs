using UnityEngine;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// The gameplay camera's local rotation once the station hands the view
    /// back. Vanilla look writes the camera's local pitch from
    /// <c>PlayerControllerB.cameraUp</c> every frame, so the handback writes the
    /// same pitch now instead of whatever pitch an animator or rig evaluation
    /// left on the camera; the frame renders the pitch every following frame
    /// renders. Local yaw moves onto the player root and local roll is dropped.
    /// Only Vector3 and Mathf, so the regression suite calls it directly.
    /// </summary>
    internal static class CctvExitCameraPose
    {
        /// <summary>
        /// The local Euler to write: pitch <paramref name="cameraUp"/>, yaw and
        /// roll zero. <paramref name="residualYaw"/> is the signed local yaw of
        /// <paramref name="localEuler"/>, which the caller folds into the root.
        /// </summary>
        internal static Vector3 HandbackLocalEuler(Vector3 localEuler, float cameraUp, out float residualYaw)
        {
            residualYaw = Mathf.DeltaAngle(0f, localEuler.y);
            return new Vector3(cameraUp, 0f, 0f);
        }
    }
}
