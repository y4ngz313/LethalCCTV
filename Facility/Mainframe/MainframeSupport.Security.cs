using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Security;
namespace Y4NGZCompany.Facility.Mainframe
{
    /// <summary>
    /// Replicated carrier for the round's security state (#1741): the security profile, the
    /// host's active camera set, the camera sightings, the shutdown door lock and the marked
    /// player. The host writes through the <c>*Server</c> methods; every peer, late joiners
    /// included, reads the network variables. Every deadline here is server time
    /// (<see cref="ServerTimeNow"/>).
    /// </summary>
    public sealed partial class MainframeSupport
    {
        internal const int ActiveCameraCapacity = 256;

        private const int ActiveCameraWordBits = 64;
        private const int UnknownProfileTierCode = 5;
        private const float MaxProfileHeat = 100f;

        // Index = replicated tier code: 0 D, 1 C, 2 B, 3 A, 4 S, 5 ?.
        private static readonly string[] ProfileTierLetters = { "D", "C", "B", "A", "S", "?" };

        // Once per session: the range is a fixed wire limit, so one warning names the problem.
        private static bool _activeCameraRangeWarned;

        private NetworkVariable<bool> _profileKnown = new NetworkVariable<bool>(false,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<bool> _profileActive = new NetworkVariable<bool>(false,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<int> _profileTierCode = new NetworkVariable<int>(UnknownProfileTierCode,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<int> _profileCapTier = new NetworkVariable<int>(4,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<int> _profileTrips = new NetworkVariable<int>(0,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<float> _profileHeat = new NetworkVariable<float>(0f,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<float> _profileGraceEndsAt = new NetworkVariable<float>(0f,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<bool> _profileShutdown = new NetworkVariable<bool>(false,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<bool> _profileSecurityOff = new NetworkVariable<bool>(false,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<bool> _shutdownDoorsLocked = new NetworkVariable<bool>(false,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        // Active camera set: bit (index % 64) of word (index / 64), ActiveCameraCapacity bits in all.
        private NetworkVariable<bool> _activeCamerasPublished = new NetworkVariable<bool>(false,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<ulong> _activeCameras0 = new NetworkVariable<ulong>(0UL,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<ulong> _activeCameras1 = new NetworkVariable<ulong>(0UL,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<ulong> _activeCameras2 = new NetworkVariable<ulong>(0UL,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<ulong> _activeCameras3 = new NetworkVariable<ulong>(0UL,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        private NetworkVariable<int> _markedPlayer = new NetworkVariable<int>(-1,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<float> _markEndsAt = new NetworkVariable<float>(0f,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        // Server time the tablet's lockdown drill began, 0 while none runs. MainframeProtocolDirector writes and follows it.
        private NetworkVariable<float> _lockdownDrillBeganAt = new NetworkVariable<float>(0f,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        // #1741 Y1: one entry per camera with a sighting onset or a running lock. Field-initialised
        // like the variables above rather than in Awake: the alarm-owner prefab is an inactive
        // template, NGO does not activate a client's clone of it, and that clone's spawn still
        // initialises every network variable, which throws on a null list.
        private NetworkList<CctvSightingEntry> _sightings = new NetworkList<CctvSightingEntry>(null,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        internal bool ActiveCamerasPublished => _activeCamerasPublished.Value;
        internal bool ShutdownDoorsLocked => _shutdownDoorsLocked.Value;
        internal int MarkedPlayerIndex => _markedPlayer.Value;
        internal float MarkEndsAt => _markEndsAt.Value;
        internal float GraceEndsAt => _profileGraceEndsAt.Value;
        internal float LockdownDrillBeganAt => _lockdownDrillBeganAt.Value;

        // Indexed reads only: a foreach over a NetworkList boxes its enumerator.
        internal int SightingCount => _sightings.Count;
        internal CctvSightingEntry SightingAt(int index) => _sightings[index];

        internal bool TryGetSighting(int cameraIndex, out CctvSightingEntry entry)
        {
            int index = FindSighting(cameraIndex);
            entry = index >= 0 ? _sightings[index] : default;
            return index >= 0;
        }

        internal static float ServerTimeNow() => SecurityTimeSeconds();

        internal void WriteProfileServer(in SecurityProfile p)
        {
            if (!IsServer) return;

            int tierCode = EncodeProfileTier(p.TierLetter);
            float heat = float.IsNaN(p.Heat) ? 0f : Mathf.Clamp(Mathf.Floor(p.Heat), 0f, MaxProfileHeat);

            if (_profileKnown.Value != p.Known) _profileKnown.Value = p.Known;
            if (_profileActive.Value != p.Active) _profileActive.Value = p.Active;
            if (_profileTierCode.Value != tierCode) _profileTierCode.Value = tierCode;
            if (_profileCapTier.Value != p.CapTier) _profileCapTier.Value = p.CapTier;
            if (_profileTrips.Value != p.Trips) _profileTrips.Value = p.Trips;
            if (_profileHeat.Value != heat) _profileHeat.Value = heat;
            if (_profileShutdown.Value != p.Shutdown) _profileShutdown.Value = p.Shutdown;
            if (_profileSecurityOff.Value != p.SecurityOff) _profileSecurityOff.Value = p.SecurityOff;
        }

        internal void WriteGraceEndsAtServer(float graceEndsAt)
        {
            if (!IsServer) return;
            float clamped = Mathf.Max(0f, graceEndsAt);
            if (_profileGraceEndsAt.Value != clamped)
                _profileGraceEndsAt.Value = clamped;
        }

        internal SecurityProfile ReadProfile()
        {
            if (!_profileKnown.Value)
                return SecurityProfile.Unknown;

            return new SecurityProfile(
                true,
                _profileActive.Value,
                DecodeProfileTier(_profileTierCode.Value),
                _profileCapTier.Value,
                _profileTrips.Value,
                _profileHeat.Value,
                _profileShutdown.Value,
                _profileSecurityOff.Value);
        }

        internal void WriteActiveCamerasServer(IReadOnlyList<int> cameraIndices)
        {
            if (!IsServer) return;

            ulong word0 = 0UL, word1 = 0UL, word2 = 0UL, word3 = 0UL;
            int count = cameraIndices != null ? cameraIndices.Count : 0;
            for (int i = 0; i < count; i++)
            {
                int index = cameraIndices[i];
                if (index < 0 || index >= ActiveCameraCapacity)
                {
                    if (!_activeCameraRangeWarned)
                    {
                        _activeCameraRangeWarned = true;
                        CctvModuleConfig.Log?.LogWarning(
                            $"[MoonContracts.CctvSecurity] Active camera index {index} is outside the replicated range 0-{ActiveCameraCapacity - 1}; that camera is left out of the active set.");
                    }
                    continue;
                }

                ulong bit = 1UL << (index % ActiveCameraWordBits);
                switch (index / ActiveCameraWordBits)
                {
                    case 0: word0 |= bit; break;
                    case 1: word1 |= bit; break;
                    case 2: word2 |= bit; break;
                    default: word3 |= bit; break;
                }
            }

            PublishActiveCameraWords(word0, word1, word2, word3);
        }

        internal void ClearActiveCamerasServer()
        {
            if (!IsServer) return;
            PublishActiveCameraWords(0UL, 0UL, 0UL, 0UL);
        }

        internal bool IsCameraActiveReplicated(int cameraIndex)
        {
            if (cameraIndex < 0 || cameraIndex >= ActiveCameraCapacity)
                return false;

            ulong word;
            switch (cameraIndex / ActiveCameraWordBits)
            {
                case 0: word = _activeCameras0.Value; break;
                case 1: word = _activeCameras1.Value; break;
                case 2: word = _activeCameras2.Value; break;
                default: word = _activeCameras3.Value; break;
            }

            return (word & (1UL << (cameraIndex % ActiveCameraWordBits))) != 0UL;
        }

        internal void SetShutdownDoorsLockedServer(bool locked)
        {
            if (!IsServer) return;
            if (_shutdownDoorsLocked.Value != locked) _shutdownDoorsLocked.Value = locked;
        }

        internal void SetLockdownDrillServer(float beganAtServerTime)
        {
            if (!IsServer) return;
            if (_lockdownDrillBeganAt.Value != beganAtServerTime) _lockdownDrillBeganAt.Value = beganAtServerTime;
        }

        internal void SetMarkServer(int playerIndex, float endsAtServerTime)
        {
            if (!IsServer) return;

            int marked = playerIndex < 0 ? -1 : playerIndex;
            float endsAt = playerIndex < 0 ? 0f : endsAtServerTime;
            if (_markedPlayer.Value != marked) _markedPlayer.Value = marked;
            if (_markEndsAt.Value != endsAt) _markEndsAt.Value = endsAt;
        }

        /// <summary>#1741 Y1: one camera's sighting, at most one list write and none when nothing
        /// changed. No onset and no lock removes the camera's entry.</summary>
        internal void WriteSightingServer(int cameraIndex, float onsetAt, float windowSeconds, float lockUntil, bool droneAlert,
            ulong excludedSlots = 0)
        {
            // A NetworkList write before spawn has no owning behaviour to check permission against.
            if (!IsSpawned || !IsServer) return;

            int index = FindSighting(cameraIndex);
            if (onsetAt <= 0f && lockUntil <= 0f)
            {
                if (index >= 0) _sightings.RemoveAt(index);
                return;
            }

            var entry = new CctvSightingEntry(cameraIndex, onsetAt, windowSeconds, lockUntil, droneAlert, excludedSlots);
            if (index < 0)
                _sightings.Add(entry);
            else if (!_sightings[index].Equals(entry))
                _sightings[index] = entry;
        }

        internal void ClearSightingsServer()
        {
            // Clear on an empty list still sends a change, so an empty list is left alone.
            if (!IsSpawned || !IsServer || _sightings.Count == 0) return;
            _sightings.Clear();
        }

        private int FindSighting(int cameraIndex)
        {
            for (int i = 0; i < _sightings.Count; i++)
                if (_sightings[i].CameraIndex == cameraIndex)
                    return i;
            return -1;
        }

        private void PublishActiveCameraWords(ulong word0, ulong word1, ulong word2, ulong word3)
        {
            if (_activeCameras0.Value != word0) _activeCameras0.Value = word0;
            if (_activeCameras1.Value != word1) _activeCameras1.Value = word1;
            if (_activeCameras2.Value != word2) _activeCameras2.Value = word2;
            if (_activeCameras3.Value != word3) _activeCameras3.Value = word3;
            if (!_activeCamerasPublished.Value) _activeCamerasPublished.Value = true;
        }

        private static int EncodeProfileTier(string tierLetter)
        {
            if (tierLetter == null || tierLetter.Length != 1)
                return UnknownProfileTierCode;

            switch (tierLetter[0])
            {
                case 'D': return 0;
                case 'C': return 1;
                case 'B': return 2;
                case 'A': return 3;
                case 'S': return 4;
                default: return UnknownProfileTierCode;
            }
        }

        private static string DecodeProfileTier(int code)
        {
            if (code < 0 || code >= ProfileTierLetters.Length)
                return ProfileTierLetters[UnknownProfileTierCode];

            return ProfileTierLetters[code];
        }
    }
}
