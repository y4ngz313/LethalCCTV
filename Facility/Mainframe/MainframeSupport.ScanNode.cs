using System;
using UnityEngine;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Experience.Scan;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.Facility.Mainframe
{
    public sealed partial class MainframeSupport
    {
        private const string MainframeScanNodeName = "MainframeScanNode";
        private const float MainframeScanNodeRadius = 0.55f;
        private static readonly Vector3 MainframeScanNodeLocalPosition = new Vector3(0f, 1.55f, -0.20f);

        private ScanNodeProperties _mainframeScanNode;
        private bool _lastScanLockedOut;

        internal ScanNodeProperties EnsureMainframeScanNode()
        {
            if (!IsPhysicalMainframe)
                return null;

            Transform existing = transform.Find(MainframeScanNodeName);
            GameObject scanObject = existing != null ? existing.gameObject : new GameObject(MainframeScanNodeName);
            scanObject.transform.SetParent(transform, worldPositionStays: false);
            scanObject.transform.localPosition = MainframeScanNodeLocalPosition;
            scanObject.transform.localRotation = Quaternion.identity;
            scanObject.transform.localScale = Vector3.one;

            try
            {
                scanObject.tag = "DoNotSet";
            }
            catch (UnityException ex)
            {
                if (LogGate.Once("LethalCCTV.MainframeScanNode.tag"))
                    SurveillanceBootstrap.Log?.LogWarning(
                        $"[LethalCCTV] Tag 'DoNotSet' is not defined; mainframe '{name}' keeps its scan node's default tag: {ex.Message}");
            }

            SphereCollider collider = scanObject.GetComponent<SphereCollider>();
            if (collider == null)
                collider = scanObject.AddComponent<SphereCollider>();
            collider.enabled = true;
            collider.isTrigger = true;
            collider.center = Vector3.zero;
            collider.radius = MainframeScanNodeRadius;

            _mainframeScanNode = scanObject.GetComponent<ScanNodeProperties>();
            if (_mainframeScanNode == null)
                _mainframeScanNode = scanObject.AddComponent<ScanNodeProperties>();
            _mainframeScanNode.scrapValue = 0;
            ScanNodePolicy.Apply(
                _mainframeScanNode,
                ScanNodeRole.Fixture,
                ScanNodePolicy.PointOfInterest,
                ScanHeaderText,
                ResolveScanSubText());
            _lastScanLockedOut = IsLockedOut;
            return _mainframeScanNode;
        }

        internal void UpdateMainframeScanNodeStatus()
        {
            _lastScanLockedOut = IsLockedOut;
            if (_mainframeScanNode == null)
                return;

            string subText = ResolveScanSubText();
            if (!string.Equals(_mainframeScanNode.subText, subText, StringComparison.Ordinal))
                _mainframeScanNode.subText = subText;
        }

        partial void OnScanNodeNetworkSpawn()
        {
            if (!IsPhysicalMainframe)
                return;

            EnsureMainframeScanNode();
            _isHacked.OnValueChanged -= OnScanNodeHackedChanged;
            _isHacked.OnValueChanged += OnScanNodeHackedChanged;
            _lockoutEndTime.OnValueChanged -= OnScanNodeLockoutChanged;
            _lockoutEndTime.OnValueChanged += OnScanNodeLockoutChanged;
        }

        partial void OnScanNodeNetworkDespawn()
        {
            _isHacked.OnValueChanged -= OnScanNodeHackedChanged;
            _lockoutEndTime.OnValueChanged -= OnScanNodeLockoutChanged;
        }

        partial void TickScanNode()
        {
            if (_mainframeScanNode == null)
                return;

            if (IsLockedOut != _lastScanLockedOut)
                UpdateMainframeScanNodeStatus();
        }

        private void OnScanNodeHackedChanged(bool previousValue, bool newValue)
        {
            UpdateMainframeScanNodeStatus();
        }

        private void OnScanNodeLockoutChanged(float previousValue, float newValue)
        {
            UpdateMainframeScanNodeStatus();
        }
    }
}
