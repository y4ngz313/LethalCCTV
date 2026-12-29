using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Bootstrap;
namespace Y4NGZCompany.Facility.Mainframe
{
    public sealed partial class MainframeSupport : NetworkBehaviour
    {
        public static MainframeSupport Active { get; private set; }

        // The host selects the physical or owner-only registered prefab. Clients inherit
        // this serialized identity from that prefab, never from their local config.
        [SerializeField] private bool _isPhysicalMainframe = true;
        public bool IsPhysicalMainframe => _isPhysicalMainframe;

        internal void ConfigureAsAlarmOwner()
        {
            _isPhysicalMainframe = false;
        }

        private NetworkVariable<bool> _isHacked = new NetworkVariable<bool>(false,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<float> _lockoutEndTime = new NetworkVariable<float>(0f,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        // The mainframe is the single alarm fixture (no separate alarm box asset).
        // CctvSecurityDirector and CctvSupportApi.IsAlarmActive read
        // MainframeSupport.Active.IsAlarmOn.
        private NetworkVariable<bool> _alarmOn = new NetworkVariable<bool>(false,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<float> _securityAlarmEndTime = new NetworkVariable<float>(0f,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);
        private NetworkVariable<int> _securityAlarmReasonCode = new NetworkVariable<int>(NoSecurityAlarmReason,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        private const int NoSecurityAlarmReason = 0;
        private const int GenericSecurityAlarmReason = 3;
        private static readonly string[] SecurityAlarmReasonTable =
        {
            string.Empty,
            "SECURITY CAMERA",
            "CAMERA SABOTAGE",
            "SECURITY EVENT",
            Security.CctvSecurityDirector.BurstReason,
        };

        internal const string ScanHeaderText = "Facility Mainframe";
        internal const string ScanSubTextLockedOut = "locked out";
        internal const string ScanSubTextAccessGranted = "access granted";
        internal const string ScanSubTextSecured = "secured";

        public bool IsHacked => _isHacked.Value;
        public bool IsLockedOut => SecurityTimeSeconds() < _lockoutEndTime.Value;
        public float LockoutRemaining => Mathf.Max(0f, _lockoutEndTime.Value - SecurityTimeSeconds());
        public bool IsAlarmOn => _alarmOn.Value;
        public bool IsSecurityAlarmActive => _securityAlarmEndTime.Value > 0f && SecurityTimeSeconds() < _securityAlarmEndTime.Value;
        public float SecurityAlarmRemaining => Mathf.Max(0f, _securityAlarmEndTime.Value - SecurityTimeSeconds());
        public string SecurityAlarmReason => DecodeSecurityAlarmReason(_securityAlarmReasonCode.Value);

        internal string ResolveScanSubText() => ResolveScanSubText(IsLockedOut, IsHacked);

        internal static string ResolveScanSubText(bool isLockedOut, bool isHacked)
        {
            if (isLockedOut)
                return ScanSubTextLockedOut;
            return isHacked ? ScanSubTextAccessGranted : ScanSubTextSecured;
        }

        private void OnEnable()
        {
            if (Active == null) Active = this;
        }

        private void OnDisable()
        {
            if (Active == this) Active = null;
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();
            if (Active == null) Active = this;
            OnActionsNetworkSpawn();
            OnScanNodeNetworkSpawn();
        }

        public override void OnNetworkDespawn()
        {
            OnScanNodeNetworkDespawn();
            OnActionsNetworkDespawn();
            base.OnNetworkDespawn();
            if (Active == this) Active = null;
        }

        partial void OnActionsNetworkSpawn();
        partial void OnActionsNetworkDespawn();
        partial void OnScanNodeNetworkSpawn();
        partial void OnScanNodeNetworkDespawn();
        partial void TickScanNode();

        // The splice overlay's entry point. The host accepts it only from a player at this
        // physical mainframe and runs the Login action's success path
        // (MainframeSupport.Actions.cs).
        [ServerRpc(RequireOwnership = false)]
        public void MarkHackedServerRpc(ServerRpcParams rpcParams = default)
        {
            if (!IsServer || !IsPhysicalMainframe) return;
            HandleLegacyHackResultServer(rpcParams);
        }

        partial void HandleLegacyHackResultServer(ServerRpcParams rpcParams);

        [ServerRpc(RequireOwnership = false)]
        public void SetAlarmServerRpc(bool on, ServerRpcParams rpcParams = default)
        {
            if (!IsServer || !IsPhysicalMainframe) return;
            if (!_isHacked.Value) return;

            if (on)
            {
                Y4NGZCompany.Facility.Security.CctvSecurityDirector.ReleaseMainframeAlarmOwnership();
            }
            else
            {
                Y4NGZCompany.Facility.Security.CctvSecurityDirector.SilenceSecurityAlarm();
            }

            if (_alarmOn.Value == on) return;
            _alarmOn.Value = on;
            CctvModuleConfig.Log?.LogInfo($"[MoonContracts] MAINFRAME_ALARM toggled on={on} via mainframe RPC.");
        }

        [ServerRpc(RequireOwnership = false)]
        public void SilenceSecurityAlarmServerRpc(ServerRpcParams rpcParams = default)
        {
            if (!IsServer || !IsPhysicalMainframe) return;
            Y4NGZCompany.Facility.Security.CctvSecurityDirector.SilenceSecurityAlarm();
        }

        // A local chirp is a transient event. Joining peers inherit heat and timers only.
        [ClientRpc]
        internal void IncidentCueClientRpc(Vector3 position, bool alert)
        {
            if (IsSpawned && Active == this)
                Security.CctvIncidentAudio.Play(this, position, alert);
        }

        internal void SetAlarmServerSide(bool on)
        {
            if (!IsServer) return;
            _alarmOn.Value = on;
        }

        internal void SetSecurityAlarmServerSide(float alarmEndsAt, string reason)
        {
            if (!IsServer) return;
            _securityAlarmEndTime.Value = Mathf.Max(0f, alarmEndsAt);
            _securityAlarmReasonCode.Value = EncodeSecurityAlarmReason(reason);
        }

        internal void ClearSecurityAlarmServerSide()
        {
            if (!IsServer) return;
            _securityAlarmEndTime.Value = 0f;
            _securityAlarmReasonCode.Value = NoSecurityAlarmReason;
        }

        private static int EncodeSecurityAlarmReason(string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
                return NoSecurityAlarmReason;

            string value = reason.Trim();
            for (int i = 1; i < SecurityAlarmReasonTable.Length; i++)
            {
                if (string.Equals(value, SecurityAlarmReasonTable[i], System.StringComparison.OrdinalIgnoreCase))
                    return i;
            }

            return GenericSecurityAlarmReason;
        }

        private static string DecodeSecurityAlarmReason(int code)
        {
            if (code <= NoSecurityAlarmReason || code >= SecurityAlarmReasonTable.Length)
                return string.Empty;

            return SecurityAlarmReasonTable[code];
        }

        private static float SecurityTimeSeconds()
        {
            NetworkManager manager = NetworkManager.Singleton;
            if (manager != null && manager.IsListening)
                return (float)manager.ServerTime.Time;
            return Time.unscaledTime;
        }
    }
}
