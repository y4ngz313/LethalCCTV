using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using DunGen;
using GameNetcodeStuff;
using Y4NGZCompany.Facility.Cameras;
using Y4NGZCompany.Core.Compat;
using LethalCompanyInputUtils.Api;
using LethalCompanyInputUtils.BindingPathEnums;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Networking;
using UnityEngine.Rendering;
using UnityEngine.UI;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class MonitorFocus
    {
        private static bool TryTriggerCameraContextAction()
        {
            if (!IsFocused || CctvDeviceCommandLine.ConsumesInput) return true;

            CCTVCamera active = GetActiveCamera();
            if (active == null || active.Cam == null)
            {
                return false;
            }

            if (!TryResolveContextTarget(active.Cam, out ContextTarget target))
            {
                return false;
            }

            // Left-click first handles a supported action, otherwise squad-pings.
            if (!target.Commandable)
            {
                return false;
            }

            if (SurveillanceBootstrap.Config?.AllowTargetScanning.Value == false)
            {
                return true;
            }

            _contextTarget = target;
            CCTVMarkerManager.PublishContextMarker(target.Position, target.Radius, target.DisplayName, 0, active.CameraIndex);

            HandleContextTargetAction(target);
            return true;
        }

        internal static void TriggerCameraPing()
        {
            if (!IsFocused || CctvDeviceCommandLine.ConsumesInput) return;
            if (SurveillanceBootstrap.Config != null && !SurveillanceBootstrap.Config.AllowCameraPings.Value)
            {
                return;
            }

            CCTVCamera active = GetActiveCamera();
            if (active == null || active.Cam == null)
            {
                return;
            }

            if (!CctvSquadPing.Request(active)) return;

            PlayPingSfx();

            SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] Squad outline requested from CAM_{active.CameraIndex:D2}.");
        }

        private static bool TryResolveContextTarget(Camera cam, out ContextTarget target)
        {
            target = null;
            if (cam == null) return false;

            if (CctvSquadPing.TryRayHit(cam.transform.position, cam.transform.forward, out RaycastHit hit) &&
                TryResolveAllowedContextTarget(hit.transform, hit.point, out target))
            {
                return true;
            }

            // A direct action requires a ray hit on its target.
            return false;
        }

        private static bool TryResolveAllowedContextTarget(Transform hitTransform, Vector3 hitPoint, out ContextTarget target)
        {
            target = null;
            if (hitTransform == null) return false;

            if (TryResolveCommandTarget(hitTransform, hitPoint, out target))
            {
                return true;
            }

            GrabbableObject item = hitTransform.GetComponentInParent<GrabbableObject>();
            if (item != null && !item.isHeld && !item.isHeldByEnemy)
            {
                target = CreateItemTarget(item);
                return true;
            }

            EnemyAI enemy = hitTransform.GetComponentInParent<EnemyAI>();
            if (enemy != null && !enemy.isEnemyDead)
            {
                target = CreateEnemyTarget(enemy);
                return true;
            }

            ScanNodeProperties node = hitTransform.GetComponent<ScanNodeProperties>() ?? hitTransform.GetComponentInParent<ScanNodeProperties>();
            if (IsAllowedInfoNode(node))
            {
                target = CreateInfoNodeTarget(node);
                return true;
            }

            return false;
        }

        private static bool TryResolveCommandTarget(Transform hitTransform, Vector3 hitPoint, out ContextTarget target)
        {
            target = null;
            if (hitTransform == null) return false;



            Landmine mine = hitTransform.GetComponentInParent<Landmine>();
            if (mine != null)
            {
                target = CreateContextTarget(mine, "MINE", mine.transform.position);
                return true;
            }

            return false;
        }

        private static ContextTarget CreateItemTarget(GrabbableObject item)
        {
            string name = item != null && item.itemProperties != null && !string.IsNullOrEmpty(item.itemProperties.itemName)
                ? item.itemProperties.itemName.ToUpperInvariant()
                : CleanTargetName(item != null ? item.name : "ITEM");
            return new ContextTarget
            {
                Component = item,
                DisplayName = name,
                Position = item != null ? item.transform.position : Vector3.zero,
                Radius = EstimateContextRadius(item != null ? item.gameObject : null, item != null ? item.transform.position : Vector3.zero),
                Commandable = false,
                ExpiresAt = Time.unscaledTime + OVERLAY_CONTEXT_DURATION,
            };
        }

        private static ContextTarget CreateEnemyTarget(EnemyAI enemy)
        {
            string name = enemy != null && enemy.enemyType != null && !string.IsNullOrEmpty(enemy.enemyType.enemyName)
                ? enemy.enemyType.enemyName.ToUpperInvariant()
                : CleanTargetName(enemy != null ? enemy.name : "HOSTILE");
            return new ContextTarget
            {
                Component = enemy,
                DisplayName = name,
                Position = enemy != null ? enemy.transform.position : Vector3.zero,
                Radius = EstimateContextRadius(enemy != null ? enemy.gameObject : null, enemy != null ? enemy.transform.position : Vector3.zero),
                Commandable = false,
                ExpiresAt = Time.unscaledTime + OVERLAY_CONTEXT_DURATION,
            };
        }

        private static ContextTarget CreateInfoNodeTarget(ScanNodeProperties node)
        {
            return new ContextTarget
            {
                Component = node,
                DisplayName = string.IsNullOrEmpty(node.headerText) ? "CCTV TARGET" : node.headerText.ToUpperInvariant(),
                Position = node.transform.position,
                Radius = EstimateContextRadius(node.gameObject, node.transform.position),
                Commandable = false,
                ExpiresAt = Time.unscaledTime + OVERLAY_CONTEXT_DURATION,
            };
        }

        private static bool IsAllowedInfoNode(ScanNodeProperties node)
        {
            if (node == null || !node.gameObject.activeInHierarchy) return false;
            if (node.GetComponentInParent<GrabbableObject>() != null) return true;
            if (node.GetComponentInParent<EnemyAI>() != null) return true;
            if (node.GetComponentInParent<Turret>() != null) return true;
            if (node.GetComponentInParent<Landmine>() != null) return true;
            if (node.GetComponentInParent<DoorLock>() != null) return true;
            if (node.GetComponentInParent<TerminalAccessibleObject>() != null) return true;

            string header = node.headerText;
            if (string.IsNullOrWhiteSpace(header)) return false;
            if (header.IndexOf("mesh", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            if (header.IndexOf("wall connector", StringComparison.OrdinalIgnoreCase) >= 0) return false;
            return header.IndexOf("contract", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   header.IndexOf("objective", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   header.IndexOf("quota", StringComparison.OrdinalIgnoreCase) >= 0 ||
                   node.nodeType == 2;
        }

        private static ContextTarget CreateContextTarget(Component component, string displayName, Vector3 position, float radius = -1f)
        {
            return new ContextTarget
            {
                Component = component,
                DisplayName = displayName,
                Position = position,
                Radius = radius > 0f ? radius : EstimateContextRadius(component != null ? component.gameObject : null, position),
                Commandable = true,
                ExpiresAt = Time.unscaledTime + OVERLAY_CONTEXT_DURATION,
            };
        }

        private static float EstimateContextRadius(GameObject root, Vector3 fallbackPosition)
        {
            float radius = 0.65f;
            if (root == null) return radius;

            Collider[] colliders = root.GetComponentsInChildren<Collider>(includeInactive: true);
            for (int i = 0; i < colliders.Length; i++)
            {
                Collider collider = colliders[i];
                if (collider == null) continue;
                radius = Mathf.Max(radius, collider.bounds.extents.magnitude * 0.55f);
            }

            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(includeInactive: true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null) continue;
                radius = Mathf.Max(radius, renderer.bounds.extents.magnitude * 0.55f);
            }

            if (radius <= 0.65f)
            {
                radius = Mathf.Max(radius, Vector3.Distance(root.transform.position, fallbackPosition) + 0.45f);
            }

            return Mathf.Clamp(radius, 0.45f, 3.0f);
        }

        private static void HandleContextTargetAction(ContextTarget target)
        {
            if (target == null || target.Component == null)
                return;

            if (!TryGetDefaultContextCommand(target, out string command))
            {
                return;
            }

            if (TryExecuteCommand(command, out string status, out _))
            {
                CCTVStationEvents.RaiseActionButtonPressed("object-action-accepted");
                PlayInteractSfx();
                SurveillanceBootstrap.Log?.LogInfo($"[LethalCCTV] CCTV direct action target='{target.DisplayName}' command='{command}' status='{status}'.");
            }
        }

        private static bool TryGetDefaultContextCommand(ContextTarget target, out string command)
        {
            command = null;
            if (target == null || target.Component == null)
                return false;

            if (target.Component is Turret || target.Component is Landmine)
            {
                command = "disable";
                return true;
            }

            if (target.Component is TerminalAccessibleObject || target.Component is DoorLock)
            {
                command = "open";
                return true;
            }

            return false;
        }

        private static bool TryExecuteCommand(string raw, out string status, out Color color)
        {
            status = "INVALID COMMAND";
            color = OVERLAY_SCAN_RED;

            if (_contextTarget == null || _contextTarget.Component == null)
            {
                status = "TARGET LOST";
                return false;
            }

            string command = (raw ?? string.Empty).Trim().ToLowerInvariant();
            if (string.IsNullOrEmpty(command)) return false;

            if (_contextTarget.Component is Landmine mine)
            {
                if (!CCTVShipSystemsBridge.IsShipPowerOnline())
                {
                    status = "NO SHIP POWER";
                    return false;
                }
                if (IsDisableCommand(command))
                {
                    mine.ToggleMine(false);
                    status = "MINE DISABLE";
                    color = OVERLAY_ACTIVE_GREEN;
                    return true;
                }
                if (IsEnableCommand(command))
                {
                    mine.ToggleMine(true);
                    status = "MINE ENABLE";
                    color = OVERLAY_ACTIVE_GREEN;
                    return true;
                }
                status = "USE ENABLE / DISABLE";
                return false;
            }

            status = "UNSUPPORTED TARGET";
            return false;
        }

        private static bool IsDisableCommand(string command)
        {
            return command == "disable" || command == "off" || command == "deactivate";
        }

        private static bool IsEnableCommand(string command)
        {
            return command == "enable" || command == "on" || command == "activate";
        }

        private static string CleanTargetName(string name)
        {
            if (string.IsNullOrEmpty(name)) return "CCTV TARGET";
            return name.Replace("(Clone)", string.Empty).Trim().ToUpperInvariant();
        }

        internal static void ClearZoomState()
        {
            _zoomByCamera.Clear();
        }

        internal static void NotifyCameraRotated(float deltaMagnitude)
        {
            if (!IsFocused || deltaMagnitude <= 0.0001f) return;
            BoostStationCameraRenderCadence();
            if (Time.unscaledTime < _nextRotateSfxTime) return;
            _nextRotateSfxTime = Time.unscaledTime + 0.16f;
            PlayFocusSfx(_rotateSfx, Mathf.Clamp(0.20f + deltaMagnitude * 0.025f, 0.20f, 0.38f));
        }

        private static void ApplyZoomToActiveCamera()
        {
            CCTVCamera active = GetActiveCamera();
            if (active == null || active.Cam == null) return;
            ApplyZoom(active);
        }

        private static float GetZoom(CCTVCamera camera)
        {
            if (camera == null) return 0f;
            return _zoomByCamera.TryGetValue(camera, out float zoom) ? zoom : 0f;
        }

        private static void ApplyZoom(CCTVCamera camera)
        {
            if (camera?.Cam == null) return;
            // A dynamic feed (drone lens) keeps its own FOV; it has no zoom.
            if (camera.IsDynamicFeed) return;

            float baseFov = SurveillanceBootstrap.Config != null ? Mathf.Min(SurveillanceBootstrap.Config.FieldOfView.Value, Y4NGZCompany.Facility.Cameras.Placement.CameraPlacementSafety.VerticalFov) : camera.Cam.fieldOfView;
            float minFov = Mathf.Clamp(ZOOM_MIN_FOV, 8f, Mathf.Max(8f, baseFov - 1f));
            float zoom = GetZoom(camera);
            camera.Cam.fieldOfView = Mathf.Lerp(baseFov, minFov, zoom);
        }

    }
}
