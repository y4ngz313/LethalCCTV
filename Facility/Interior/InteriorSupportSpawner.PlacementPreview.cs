using System;
using Y4NGZCompany.Facility.Interior.Placement.Authored;
using Unity.Netcode;
using UnityEngine;

using Y4NGZCompany.Facility.Stash;
namespace Y4NGZCompany.Facility.Interior
{
    internal static partial class InteriorSupportSpawner
    {
        public static GameObject CreatePlacementPreview(string objectKind, string metadataJson)
        {
            string kind = AuthoredInteriorPlacementKinds.Normalize(objectKind);
            GameObject prefab = null;
            string previewName = null;

            switch (kind)
            {
                case AuthoredInteriorPlacementKinds.Mainframe:
                    EnsureRuntimePrefabsRegistered();
                    prefab = _mainframePrefab;
                    previewName = "Y4NGZDebug_MainframePreview";
                    break;
                case AuthoredInteriorPlacementKinds.Vault:
                    EnsureVaultPrefabRegistered();
                    prefab = _vaultPrefab;
                    previewName = "Y4NGZDebug_CompanyStashPreview";
                    break;
                case AuthoredInteriorPlacementKinds.CctvNote:
                    return CreateCctvNotePlacementPreview();
                default:
                    return null;
            }

            if (prefab == null)
                return null;

            GameObject instance = UnityEngine.Object.Instantiate(prefab);
            if (instance == null)
                return null;

            instance.name = previewName;
            StripPlacementPreview(instance);
            instance.SetActive(true);
            if (kind == AuthoredInteriorPlacementKinds.Vault)
            {
                // The editor saves the anchor. Show the same centre offset used by the authored spawn pass.
                var anchor = new GameObject(previewName);
                instance.transform.SetParent(anchor.transform, false);
                instance.transform.localPosition = Vector3.forward * CompanyStashShelfSlots.CenterShift;
                return anchor;
            }
            return instance;
        }

        /// <summary>
        /// Ghost of the CCTV controls sticky note for the F9 authoring flow.
        /// Clones the real registered prefab so the ghost has the note's true mesh
        /// and texture, then strips it like every other preview. The registered
        /// template is inactive and HideAndDontSave; the clone must shed both or
        /// the editor cannot show it. Scaled to the note anchor's current world
        /// scale when the station exists, so the ghost previews the size the note
        /// will actually spawn at.
        /// </summary>
        private static GameObject CreateCctvNotePlacementPreview()
        {
            GameObject prefab = ShipSystems.Surveillance.CCTVStickyNoteItem.Prefab;
            if (prefab == null)
                return null;

            // The registered template ships with an EMPTY MeshFilter/MeshRenderer —
            // the live prop borrows the vanilla note's visual in Start, and the
            // strip below removes that prop before it could ever run. A ghost with
            // no mesh starts a "successful" edit session the user authors blind,
            // so resolve the visual here and decline (aborting the session with
            // the standard "preview failed" message) when it is not available yet.
            if (!ShipSystems.Surveillance.CCTVStickyNoteItem.TryResolveVisual(out Mesh noteMesh, out Material noteMaterial))
                return null;

            GameObject instance = UnityEngine.Object.Instantiate(prefab);
            if (instance == null)
                return null;

            MeshFilter ghostFilter = instance.GetComponent<MeshFilter>();
            MeshRenderer ghostRenderer = instance.GetComponent<MeshRenderer>();
            if (ghostFilter == null || ghostRenderer == null)
            {
                DestroyUnityObject(instance);
                return null;
            }

            ghostFilter.sharedMesh = noteMesh;
            ghostRenderer.sharedMaterial = noteMaterial;

            instance.name = "Y4NGZDebug_CctvNotePreview";
            instance.hideFlags = HideFlags.None;
            Transform anchor = ShipSystems.Surveillance.CCTVOperatorStation.NoteAnchor;
            if (anchor != null)
                instance.transform.localScale = anchor.lossyScale;
            StripPlacementPreview(instance);
            instance.SetActive(true);
            return instance;
        }

        private static void StripPlacementPreview(GameObject root)
        {
            if (root == null)
                return;

            Component[] components = root.GetComponentsInChildren<Component>(true);
            for (int i = components.Length - 1; i >= 0; i--)
            {
                Component component = components[i];
                if (component == null || component is Transform)
                    continue;

                if (component is Collider collider)
                {
                    collider.enabled = false;
                    DestroyUnityObject(collider);
                    continue;
                }

                if (component is NetworkObject ||
                    component is NetworkBehaviour ||
                    component is Rigidbody ||
                    component is VaultInteractor ||
                    component is CompanyStashKeypadInteractor ||
                    component is CompanyStashKeypadButton ||
                    IsNetworkTransformComponent(component))
                {
                    if (component is Behaviour behaviour)
                        behaviour.enabled = false;

                    DestroyUnityObject(component);
                }
            }
        }

        private static bool IsNetworkTransformComponent(Component component)
        {
            Type type = component?.GetType();
            while (type != null)
            {
                if (type.Name.IndexOf("NetworkTransform", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;

                type = type.BaseType;
            }

            return false;
        }

        private static void DestroyUnityObject(UnityEngine.Object obj)
        {
            if (obj == null)
                return;

            if (Application.isPlaying)
                UnityEngine.Object.Destroy(obj);
            else
                UnityEngine.Object.DestroyImmediate(obj);
        }
    }
}
