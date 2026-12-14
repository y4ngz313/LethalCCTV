using System;
using GameNetcodeStuff;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.InputSystem;
using Y4NGZCore.Bindings;

namespace Y4NGZCompany.Facility.Stash
{
    /// <summary>
    /// Lightweight in-world interaction hook for the placeholder mini-vault. It detects the
    /// local player by overlap and opens the keypad on the player's Interact action.
    /// </summary>
    public sealed class VaultInteractor : MonoBehaviour
    {
        public MiniVault Vault;
        // Player-facing label. "Storage Locker" is the one name this fixture goes by.
        public string DisplayName = StorageLockerLabels.SingularUpper;
        public float InteractRadius = 2.4f;

        private Transform _localPlayerTransform;
        private bool _isPlayerInRange;
        private bool _promptApplied;
        private string _capturedControlTip = string.Empty;
        // The vanilla Interact action, kept once found, and the prompt composed from its last token.
        private InputAction _interactAction;
        private string _promptToken;
        private string _prompt;

        private void Update()
        {
            if (Vault == null)
            {
                SetControlPromptVisible(false);
                return;
            }
            if (GameNetworkManager.Instance == null || GameNetworkManager.Instance.localPlayerController == null)
            {
                SetControlPromptVisible(false);
                return;
            }

            Transform playerTransform = GameNetworkManager.Instance.localPlayerController.transform;
            if (playerTransform == null) return;
            _localPlayerTransform = playerTransform;
            float sqr = (playerTransform.position - transform.position).sqrMagnitude;
            bool nowInRange = sqr <= InteractRadius * InteractRadius;
            if (nowInRange != _isPlayerInRange)
            {
                _isPlayerInRange = nowInRange;
                SetControlPromptVisible(_isPlayerInRange && !Vault.IsUnlocked);
            }
            else if (_isPlayerInRange)
            {
                SetControlPromptVisible(!Vault.IsUnlocked);
            }

            if (_isPlayerInRange && Interact() is InputAction interact && interact.WasPressedThisFrame())
            {
                OpenKeypadForLocalPlayer();
            }
        }

        private void OnDisable()
        {
            SetControlPromptVisible(false);
            _isPlayerInRange = false;
        }

        private void SetControlPromptVisible(bool visible)
        {
            HUDManager hud = HUDManager.Instance;
            if (hud == null || hud.controlTipLines == null || hud.controlTipLines.Length == 0 || hud.controlTipLines[0] == null)
                return;

            if (visible)
            {
                if (!_promptApplied)
                {
                    _capturedControlTip = hud.controlTipLines[0].text ?? string.Empty;
                    _promptApplied = true;
                }

                // The fixture is called the Storage Locker everywhere a player can see it (scan node,
                // terminal codes, CCTV feed), so the prompt names it too rather than naming its keypad.
                // The game does not key-substitute a HUD control tip, so the prompt carries the
                // bound Interact key itself and is written straight to the line.
                string token = BindingLabel.Token(Interact());
                if (!ReferenceEquals(token, _promptToken))
                {
                    _promptToken = token;
                    _prompt = StorageLockerLabels.OpenInteractVerb + " : " + token;
                }
                if (!string.Equals(hud.controlTipLines[0].text, _prompt, StringComparison.Ordinal))
                    hud.controlTipLines[0].text = _prompt;
                return;
            }

            if (!_promptApplied)
                return;

            hud.controlTipLines[0].text = _capturedControlTip;
            _capturedControlTip = string.Empty;
            _promptApplied = false;
        }

        // InputSystem.actions is the one asset for the whole session, so the action is kept once found.
        private InputAction Interact()
        {
            return _interactAction ??= BindingLabel.Vanilla("Interact");
        }

        private void OpenKeypadForLocalPlayer()
        {
            if (Vault == null) return;
            if (Vault.IsUnlocked) return;

            PlayerControllerB localPlayer = GameNetworkManager.Instance?.localPlayerController;
            if (localPlayer == null) return;

            SetControlPromptVisible(false);

            // Anchor the overlay under the local player so the canvas persists
            // across scene loads and is destroyed cleanly when the player leaves.
            VaultKeypadOverlay overlay = VaultKeypadOverlay.EnsureInstance(localPlayer.transform);
            overlay.Open(Vault, DisplayName);
        }
    }
}
