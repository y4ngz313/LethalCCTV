using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using GameNetcodeStuff;
using UnityEngine;
using UnityEngine.InputSystem;
using UnityEngine.Rendering;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal sealed partial class OperatorAnimSession
    {
        private static Transform FindChildRecursive(Transform root, string name)
        {
            if (root == null || string.IsNullOrWhiteSpace(name))
                return null;
            if (string.Equals(root.name, name, StringComparison.Ordinal))
                return root;

            for (int i = 0; i < root.childCount; i++)
            {
                Transform found = FindChildRecursive(root.GetChild(i), name);
                if (found != null)
                    return found;
            }

            return null;
        }

        private static string GetTransformPath(Transform transform)
        {
            if (transform == null)
                return "<null>";

            string path = transform.name;
            Transform parent = transform.parent;
            int depth = 0;
            while (parent != null && depth++ < 28)
            {
                path = parent.name + "/" + path;
                parent = parent.parent;
            }

            return path;
        }

        /// <summary>
        /// Presentation gate for the manual two-bone solve: the local
        /// operator's arms only.
        ///
        /// NOTE: this gates the arm SOLVE only. It does not place the
        /// shoulders.
        /// </summary>
        private bool ShouldSolveFirstPersonArms()
        {
            return _isLocal;
        }

        private void SetLayerWeight(int layerIndex, float weight)
        {
            if (_animator == null || layerIndex < 0 || layerIndex >= _animator.layerCount)
                return;

            _animator.SetLayerWeight(layerIndex, Mathf.Clamp01(weight));
        }

        private static string FormatPlayerForLog(PlayerControllerB player)
        {
            if (player == null)
                return "<null>";

            string username = string.IsNullOrEmpty(player.playerUsername) ? "<unnamed>" : player.playerUsername;
            return "#" + player.playerClientId + " '" + username + "'";
        }

        private void CacheParameters(Animator animator)
        {
            _parameterTypes.Clear();
            if (animator == null)
                return;

            AnimatorControllerParameter[] parameters = animator.parameters;
            for (int i = 0; i < parameters.Length; i++)
            {
                AnimatorControllerParameter parameter = parameters[i];
                _parameterTypes[parameter.nameHash] = parameter.type;
            }
        }

        private void SetFloat(int hash, float value)
        {
            if (_animator != null &&
                _parameterTypes.TryGetValue(hash, out AnimatorControllerParameterType type) &&
                type == AnimatorControllerParameterType.Float)
            {
                _animator.SetFloat(hash, value);
            }
        }
    }
}
