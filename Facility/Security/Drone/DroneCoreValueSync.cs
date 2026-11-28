using Unity.Netcode;
using UnityEngine;

namespace Y4NGZCompany.Facility.Security.Drone
{
    /// <summary>
    /// #1741: carries a dropped Drone Core's scrap value from the host to every peer, late joiners
    /// included (the spawn payload carries the current value). Vanilla's scrap value sync
    /// (<c>RoundManager.SyncScrapValuesClientRpc</c>) is not used because it also overwrites the
    /// level's total scrap value. A core restored by the ship-item load keeps value 0 here, so the
    /// value vanilla's save load applied is never overwritten.
    /// </summary>
    public sealed class DroneCoreValueSync : NetworkBehaviour
    {
        private readonly NetworkVariable<int> _value = new NetworkVariable<int>(
            0,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server);

        internal int Value => _value.Value;

        /// <summary>Host only, after the core is spawned.</summary>
        internal void ServerSetValue(int value)
        {
            if (!IsServer || !IsSpawned || value <= 0)
                return;
            _value.Value = value;
            Apply(value);
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();
            _value.OnValueChanged += OnValueChanged;
            SecurityDroneAssets.EnsureDroneCorePresentation();
            SecurityDroneAssets.RouteToWorldMixer(GetComponent<AudioSource>());
            Apply(_value.Value);
        }

        public override void OnNetworkDespawn()
        {
            _value.OnValueChanged -= OnValueChanged;
            base.OnNetworkDespawn();
        }

        private void OnValueChanged(int previous, int current)
        {
            Apply(current);
        }

        private void Apply(int value)
        {
            if (value <= 0)
                return;
            GrabbableObject grabbable = GetComponent<GrabbableObject>();
            if (grabbable != null && grabbable.scrapValue != value)
                grabbable.SetScrapValue(value);
        }
    }
}
