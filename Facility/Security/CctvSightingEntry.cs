using System;
using Unity.Netcode;

namespace Y4NGZCompany.Facility.Security
{
    /// <summary>
    /// One camera's host sighting, an entry of the sighting list on
    /// <see cref="Y4NGZCompany.Facility.Mainframe.MainframeSupport"/>. <see cref="OnsetAt"/> and
    /// <see cref="LockUntil"/> are server time, 0 for none. <see cref="WindowSeconds"/> is the
    /// detection window stretched by the tracked player's multiplier at the onset, so a client ramps
    /// without the host's config or the companion multiplier. <see cref="DroneAlert"/> is true when
    /// the trip behind the running lock sent a drone, so every lens plays the drone alert at it.
    /// </summary>
    internal struct CctvSightingEntry : INetworkSerializable, IEquatable<CctvSightingEntry>
    {
        internal int CameraIndex;
        internal float OnsetAt;
        internal float WindowSeconds;
        internal float LockUntil;
        internal bool DroneAlert;
        // Player slots the host has already counted. Clients filter these out of a shared scan.
        internal ulong ExcludedSlots;

        internal CctvSightingEntry(int cameraIndex, float onsetAt, float windowSeconds, float lockUntil, bool droneAlert, ulong excludedSlots)
        {
            CameraIndex = cameraIndex;
            OnsetAt = onsetAt;
            WindowSeconds = windowSeconds;
            LockUntil = lockUntil;
            DroneAlert = droneAlert;
            ExcludedSlots = excludedSlots;
        }

        public void NetworkSerialize<T>(BufferSerializer<T> serializer) where T : IReaderWriter
        {
            serializer.SerializeValue(ref CameraIndex);
            serializer.SerializeValue(ref OnsetAt);
            serializer.SerializeValue(ref WindowSeconds);
            serializer.SerializeValue(ref LockUntil);
            serializer.SerializeValue(ref DroneAlert);
            serializer.SerializeValue(ref ExcludedSlots);
        }

        public bool Equals(CctvSightingEntry other)
            => CameraIndex == other.CameraIndex && OnsetAt == other.OnsetAt
               && WindowSeconds == other.WindowSeconds && LockUntil == other.LockUntil
               && DroneAlert == other.DroneAlert && ExcludedSlots == other.ExcludedSlots;
    }
}
