using System;
using System.Collections;
using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Interior;

namespace Y4NGZCompany.Facility.Security.Drone
{
    public sealed class SecurityDroneBay : NetworkBehaviour
    {
        private static readonly List<SecurityDroneBay> LiveBays = new List<SecurityDroneBay>();
        private static readonly int OpenParameter = Animator.StringToHash(SecurityDroneNodes.BayParamOpen);
        private static readonly int OpenStateHash = Animator.StringToHash(SecurityDroneNodes.BayStateOpen);
        // Launch point sits this far out of the wall so a drone clears the opening plate.
        private const float LaunchClearanceMeters = 1f;
        private static AudioClip _openClip;
        private static AudioClip _closeClip;

        private NetworkVariable<bool> _isOpen = new NetworkVariable<bool>(false,
            NetworkVariableReadPermission.Everyone, NetworkVariableWritePermission.Server);

        private Transform _launchAnchor;
        private Transform _radarAnchor;
        private Animator _animator;
        private AudioSource _audioSource;

        internal static IReadOnlyList<SecurityDroneBay> Live => LiveBays;
        internal Transform LaunchAnchor => _launchAnchor != null ? _launchAnchor : transform;
        internal Transform RadarAnchor => _radarAnchor != null ? _radarAnchor : transform;
        internal bool IsOpen => _isOpen.Value;
        internal bool ServerBusy { get; private set; }

        internal Vector3 LaunchPoint
        {
            get
            {
                Transform anchor = LaunchAnchor;
                return anchor.position + anchor.forward * LaunchClearanceMeters;
            }
        }

        private void Awake()
        {
            _launchAnchor = transform.Find(SecurityDroneNodes.BayLaunchAnchor);
            _radarAnchor = transform.Find(SecurityDroneNodes.BayRadarAnchor);
            _animator = GetComponent<Animator>();
            if (_animator == null)
                _animator = GetComponentInChildren<Animator>(true);

            _audioSource = GetComponent<AudioSource>();
            if (_audioSource == null)
                _audioSource = gameObject.AddComponent<AudioSource>();
            _audioSource.playOnAwake = false;
            _audioSource.loop = false;
            _audioSource.spatialBlend = 1f;
            _audioSource.rolloffMode = AudioRolloffMode.Linear;
            _audioSource.minDistance = SecurityDroneMath.BaySoundMinDistanceMeters;
            _audioSource.maxDistance = SecurityDroneMath.BaySoundMaxDistanceMeters;
            _audioSource.volume = SecurityDroneMath.BaySoundVolume;
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();
            SecurityDroneAssets.RouteToWorldMixer(_audioSource);
            if (!LiveBays.Contains(this))
                LiveBays.Add(this);
            _isOpen.OnValueChanged += OnOpenChanged;
            ApplyOpen(_isOpen.Value, false);
        }

        public override void OnNetworkDespawn()
        {
            TearDownLocal();
            base.OnNetworkDespawn();
        }

        public override void OnDestroy()
        {
            TearDownLocal();
            base.OnDestroy();
        }

        private void TearDownLocal()
        {
            LiveBays.Remove(this);
            _isOpen.OnValueChanged -= OnOpenChanged;
            StopAllCoroutines();
            ServerBusy = false;
            if (_audioSource != null)
                _audioSource.Stop();
        }

        internal bool ServerRunSequence(float actionDelaySeconds, Action action, float closeDelaySeconds)
        {
            // StartCoroutine refuses inactive objects without throwing, which would leave the bay busy.
            if (!IsServer || !IsSpawned || ServerBusy || !gameObject.activeInHierarchy)
                return false;

            ServerBusy = true;
            StartCoroutine(RunSequence(actionDelaySeconds, action, closeDelaySeconds));
            return true;
        }

        private IEnumerator RunSequence(float actionDelaySeconds, Action action, float closeDelaySeconds)
        {
            try
            {
                ServerSetOpen(true);
                if (actionDelaySeconds > 0f)
                    yield return new WaitForSeconds(actionDelaySeconds);
                if (!IsServer || !IsSpawned)
                    yield break;

                try
                {
                    action?.Invoke();
                }
                catch (Exception e)
                {
                    CctvModuleConfig.Log?.LogWarning($"[SecurityDrone] Bay sequence action failed: {e}");
                }

                if (!IsServer || !IsSpawned)
                    yield break;
                if (closeDelaySeconds > 0f)
                    yield return new WaitForSeconds(closeDelaySeconds);
            }
            finally
            {
                ServerBusy = false;
                // A queued dispatch may start the next sequence on this very bay; it keeps the bay open, so no close+open pair.
                if (IsServer && IsSpawned)
                    SecurityDroneFleet.OnBayFreed();
                if (!ServerBusy)
                    ServerSetOpen(false);
            }
        }

        internal void ServerSetOpen(bool open)
        {
            if (!IsServer || !IsSpawned)
                return;
            _isOpen.Value = open;
        }

        private void OnOpenChanged(bool previous, bool current)
        {
            ApplyOpen(current, true);
        }

        private void ApplyOpen(bool open, bool playSound)
        {
            if (_animator != null)
            {
                _animator.SetBool(OpenParameter, open);
                // A spawn payload that is already open (late join) shows the finished pose, not the 0.6 s opening.
                if (open && !playSound)
                    _animator.Play(OpenStateHash, 0, 1f);
            }
            if (!playSound || _audioSource == null)
                return;

            // Retried on a miss so a clip resolved later is still picked up.
            if (_openClip == null)
                _openClip = CctvFixtureAssets.GetBundledAudioClip(SecurityDroneNodes.ClipBayOpen);
            if (_closeClip == null)
                _closeClip = CctvFixtureAssets.GetBundledAudioClip(SecurityDroneNodes.ClipBayClose);
            AudioClip clip = open ? _openClip : _closeClip;
            if (clip != null)
                _audioSource.PlayOneShot(clip, 1f);
        }
    }
}
