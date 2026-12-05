using System;
using System.Collections;
using System.Collections.Generic;
using GameNetcodeStuff;
using TMPro;
using UnityEngine;
using UnityEngine.InputSystem;
using Y4NGZCompany.Bootstrap;
using Y4NGZCompany.Facility.Interior;
using Y4NGZCore.Diagnostics;

namespace Y4NGZCompany.Facility.Stash
{
    public enum CompanyStashKeypadDisplayState
    {
        Normal,
        Denied,
        Granted
    }

    public sealed class CompanyStashKeypadInteractor : MonoBehaviour
    {
        public const int EnterButton = -1;

        private const int InteractLayer = 9;
        private const float RefreshInterval = 0.2f;
        private const float ButtonPressDistance = 0.0025f;
        private const float ButtonPressDuration = 0.1f;
        private const float ButtonReturnDuration = 0.1f;

        /// <summary>
        /// Resolved from the parent chain, never assigned by callers. See
        /// <see cref="ICompanyStashKeypadClient"/> for why this is an interface.
        /// </summary>
        public ICompanyStashKeypadClient Client { get; private set; }

        private readonly List<CompanyStashKeypadButton> _buttons = new List<CompanyStashKeypadButton>(11);
        private readonly Dictionary<Transform, Coroutine> _buttonAnimations = new Dictionary<Transform, Coroutine>();

        private TMP_Text _displayText;
        private Renderer _displayRenderer;
        private Material _ownedDisplayMaterial;
        private AudioSource _audioSource;
        private AudioClip _clickClip;
        private AudioClip _deniedClip;
        private AudioClip _grantedClip;
        private bool _built;
        private float _nextRefreshAt;
        private bool _warnedMissingButtonVisuals;

        private static readonly Color NormalColor = new Color(0.98f, 0.50f, 0.032f, 1f);
        private static readonly Color DeniedColor = new Color(1f, 0.04f, 0.02f, 1f);
        private static readonly Color GrantedColor = new Color(0.08f, 0.72f, 0.14f, 1f);

        private void Awake()
        {
            ResolveOwner();
            EnsureBuilt();
        }

        private void Start()
        {
            ResolveOwner();
            EnsureBuilt();
            RefreshButtons();
        }

        private void Update()
        {
            ResolveOwner();
            EnsureBuilt();
            HandleKeyboardEnterSubmit();

            if (Time.time < _nextRefreshAt)
                return;

            _nextRefreshAt = Time.time + RefreshInterval;
            RefreshButtons();
        }

        internal void EnsureBuilt()
        {
            if (_built)
                return;

            DisableDemoKeypadBehaviours();
            ResolveDisplay();
            ResolveAudio();
            BuildButtonInteractions();
            _built = true;
        }

        internal void RefreshButtons()
        {
            for (int i = 0; i < _buttons.Count; i++)
                _buttons[i]?.RefreshState();
        }

        internal int BuiltButtonCount => _buttons.Count;

        internal void RequestButtonPress(int button, PlayerControllerB player, Transform visual)
        {
            ResolveOwner();
            ICompanyStashKeypadClient client = Client;
            if (client == null)
                return;

            if (!client.IsKeypadInteractable())
            {
                SetDisplayText(client.GetKeypadLockedDisplayText(), client.GetKeypadLockedDisplayState());
                RefreshButtons();
                return;
            }

            PlayClick();
            AnimateButton(visual);
            client.PressKeypadButtonLocally(button, player);
            RefreshButtons();
        }

        internal string GetButtonTip(int button)
        {
            ResolveOwner();
            return Client != null ? Client.GetKeypadButtonTip(button) : ButtonLabel(button);
        }

        internal string GetDisabledTip()
        {
            ResolveOwner();
            return Client != null ? Client.GetKeypadDisabledTip() : "[ Keypad unavailable ]";
        }

        internal bool IsButtonInteractable()
        {
            ResolveOwner();
            return Client != null && Client.IsKeypadInteractable();
        }

        internal void SetDisplayText(string text, CompanyStashKeypadDisplayState state)
        {
            ResolveDisplay();

            if (_displayText != null)
                _displayText.text = text ?? string.Empty;

            Color color = GetDisplayColor(state);
            if (_displayText != null)
                _displayText.color = color;

            if (_displayRenderer != null)
            {
                if (_ownedDisplayMaterial == null)
                    _ownedDisplayMaterial = _displayRenderer.material;
                Material material = _ownedDisplayMaterial;
                if (material != null)
                {
                    if (material.HasProperty("_EmissionColor"))
                        material.SetColor("_EmissionColor", color * 2.4f);
                    if (material.HasProperty("_EmissiveColor"))
                        material.SetColor("_EmissiveColor", color * 2.4f);
                    if (material.HasProperty("_BaseColor"))
                        material.SetColor("_BaseColor", color);
                    if (material.HasProperty("_Color"))
                        material.SetColor("_Color", color);
                }
            }

            if (state == CompanyStashKeypadDisplayState.Denied)
                PlayDenied();
            else if (state == CompanyStashKeypadDisplayState.Granted)
                PlayGranted();
        }

        private void OnDestroy()
        {
            if (_ownedDisplayMaterial != null)
            {
                Destroy(_ownedDisplayMaterial);
                _ownedDisplayMaterial = null;
            }
        }

        private void ResolveOwner()
        {
            if (Client != null)
                return;

            Client = GetComponentInParent<ICompanyStashKeypadClient>()
                     ?? GetComponent<ICompanyStashKeypadClient>();
        }

        private void ResolveDisplay()
        {
            if (_displayText == null)
                _displayText = GetComponentInChildren<TMP_Text>(true);

            if (_displayRenderer == null)
            {
                Renderer[] renderers = GetComponentsInChildren<Renderer>(true);
                for (int i = 0; i < renderers.Length; i++)
                {
                    Renderer renderer = renderers[i];
                    if (renderer == null)
                        continue;

                    string path = GetTransformPath(renderer.transform);
                    if (path.IndexOf("display", StringComparison.OrdinalIgnoreCase) >= 0
                        || path.IndexOf("screen", StringComparison.OrdinalIgnoreCase) >= 0)
                    {
                        _displayRenderer = renderer;
                        break;
                    }
                }
            }

            if (_displayText == null && Client != null && Client.AllowsFallbackDisplayText)
                _displayText = CreateFallbackDisplayText();
        }

        private void ResolveAudio()
        {
            if (_audioSource == null)
            {
                _audioSource = GetComponentInChildren<AudioSource>(true);
                if (_audioSource == null)
                    _audioSource = gameObject.AddComponent<AudioSource>();
                _audioSource.playOnAwake = false;
                _audioSource.spatialBlend = 1f;
                _audioSource.rolloffMode = AudioRolloffMode.Linear;
                _audioSource.volume = 0.72f;
                _audioSource.minDistance = 1.5f;
                _audioSource.maxDistance = 14f;
            }

            _clickClip = _clickClip ?? LoadKeypadClip("sfx_keypadClick", "sfx_keypadClick.wav");
            _deniedClip = _deniedClip ?? LoadKeypadClip("sfx_keypadDeniedd", "sfx_keypadDeniedd.wav");
            _grantedClip = _grantedClip ?? LoadKeypadClip("sfx_keypadGranted", "sfx_keypadGranted.wav");
        }

        private static AudioClip LoadKeypadClip(params string[] names)
        {
            try
            {
                return CctvFixtureAssets.GetBundledAudioClip(names);
            }
            catch (Exception ex)
            {
                if (LogGate.Once("LethalCCTV.Keypad.clip." + names[0]))
                    CctvModuleConfig.Log?.LogWarning(
                        "[Keypad] Audio clip load failed for '" + string.Join("/", names) + "': " + ex.Message
                        + "; the keypad plays no sound for that cue.");
                return null;
            }
        }

        private void BuildButtonInteractions()
        {
            _buttons.Clear();
            for (int digit = 0; digit <= 9; digit++)
                BuildButtonInteraction(digit);
            BuildButtonInteraction(EnterButton);
        }

        private void BuildButtonInteraction(int button)
        {
            Transform visual = FindButtonVisual(button);
            if (visual == null && Client != null && !Client.AllowsFallbackButtonVisuals)
            {
                if (!_warnedMissingButtonVisuals)
                {
                    _warnedMissingButtonVisuals = true;
                    string warning = Client.MissingButtonVisualsWarning;
                    if (!string.IsNullOrEmpty(warning))
                        CctvModuleConfig.Log?.LogWarning(warning);
                }

                return;
            }

            if (visual == null)
                visual = CreateFallbackButtonVisual(button);

            GameObject triggerObject = FindOrCreateTriggerChild(visual, $"CompanyStash_KeypadButton_{ButtonObjectName(button)}_Interact");
            ConfigureTriggerCollider(triggerObject, visual, button);

            CompanyStashKeypadButton interactable = triggerObject.GetComponent<CompanyStashKeypadButton>();
            if (interactable == null)
                interactable = triggerObject.AddComponent<CompanyStashKeypadButton>();
            interactable.Owner = this;
            interactable.Button = button;
            interactable.Visual = visual;
            interactable.ConfigureTrigger();
            _buttons.Add(interactable);
        }

        private Transform FindButtonVisual(int button)
        {
            Transform[] transforms = GetComponentsInChildren<Transform>(true);
            string[] exactNames = button == EnterButton
                ? new[] { "bttnEnter", "bttn10", "buttonEnter", "button10", "keyEnter", "key10", "Enter", "Submit", "Confirm", "Return", "OK" }
                : new[] { $"bttn{button}", $"button{button}", $"key{button}", button.ToString() };

            for (int i = 0; i < transforms.Length; i++)
            {
                Transform candidate = transforms[i];
                if (!IsUsableButtonVisual(candidate))
                    continue;

                string name = candidate.name ?? string.Empty;
                for (int n = 0; n < exactNames.Length; n++)
                {
                    if (IsExactOrPrefixedButtonName(name, exactNames[n]))
                        return candidate;
                }
            }

            for (int i = 0; i < transforms.Length; i++)
            {
                Transform candidate = transforms[i];
                if (!IsUsableButtonVisual(candidate))
                    continue;

                string name = candidate.name ?? string.Empty;
                if (button == EnterButton)
                {
                    if (IsEnterButtonName(name))
                        return candidate;
                    continue;
                }

                if (IsDigitButtonName(name, button))
                    return candidate;
            }

            return null;
        }

        private static bool IsUsableButtonVisual(Transform candidate)
        {
            if (candidate == null)
                return false;

            string path = GetTransformPath(candidate);
            if (path.IndexOf("Interact", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("Trigger", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("Fallback", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("DD_Wire", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("DD_KeypadTerminal", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("DD_Detonator", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("DD_Display", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("DD_Marking", StringComparison.OrdinalIgnoreCase) >= 0
                || path.IndexOf("Socket", StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return false;
            }

            return candidate.GetComponent<Renderer>() != null
                   || candidate.GetComponentsInChildren<Renderer>(true).Length > 0;
        }

        private static bool IsExactOrPrefixedButtonName(string name, string exactName)
        {
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(exactName))
                return false;

            if (string.Equals(name, exactName, StringComparison.OrdinalIgnoreCase))
                return true;

            return name.EndsWith("_" + exactName, StringComparison.OrdinalIgnoreCase)
                   || name.EndsWith("-" + exactName, StringComparison.OrdinalIgnoreCase)
                   || name.EndsWith("." + exactName, StringComparison.OrdinalIgnoreCase);
        }

        private void HandleKeyboardEnterSubmit()
        {
            Keyboard keyboard = Keyboard.current;
            bool enterPressed = keyboard != null &&
                (keyboard.enterKey.wasPressedThisFrame || keyboard.numpadEnterKey.wasPressedThisFrame);
            if (!enterPressed)
                return;

            ResolveOwner();
            ICompanyStashKeypadClient client = Client;
            bool hasInput = client != null && client.HasLocalKeypadInput;
            bool interactable = client != null && client.IsKeypadInteractable();
            if (!hasInput || !interactable)
                return;

            PlayerControllerB player = GameNetworkManager.Instance?.localPlayerController
                                       ?? StartOfRound.Instance?.localPlayerController;
            if (!CanLocalPlayerSubmitKeyboardEnter(player))
                return;

            RequestButtonPress(EnterButton, player, FindButtonVisual(EnterButton));
        }

        private TMP_Text CreateFallbackDisplayText()
        {
            Renderer surface = _displayRenderer ?? FindPanelRenderer();
            if (surface == null)
                return null;

            GameObject canvasObject = new GameObject("DisplayCanvas");
            canvasObject.transform.SetParent(surface.transform, false);

            Bounds bounds = CalculateRendererLocalBounds(surface.transform, surface);
            int normalAxis = SmallestAxis(bounds.size);
            Vector3 normal = AxisVector(normalAxis);
            Vector3 extents = bounds.extents;
            float normalExtent = normalAxis == 0 ? extents.x : normalAxis == 1 ? extents.y : extents.z;
            canvasObject.transform.localPosition = bounds.center + normal * (normalExtent + 0.001f);
            canvasObject.transform.localRotation = Quaternion.FromToRotation(Vector3.forward, normal);
            canvasObject.transform.localScale = Vector3.one * 0.018f;

            GameObject textObject = new GameObject("DisplayText");
            textObject.transform.SetParent(canvasObject.transform, false);
            textObject.transform.localPosition = Vector3.zero;
            textObject.transform.localRotation = Quaternion.identity;
            textObject.transform.localScale = Vector3.one;

            TextMeshPro text = textObject.AddComponent<TextMeshPro>();
            text.text = "_ _ _ _";
            text.alignment = TextAlignmentOptions.Center;
            text.enableWordWrapping = false;
            text.enableAutoSizing = true;
            text.fontSizeMin = 0.18f;
            text.fontSizeMax = 0.85f;
            text.color = NormalColor;
            text.rectTransform.sizeDelta = new Vector2(5.4f, 1.3f);
            return text;
        }

        private Renderer FindPanelRenderer()
        {
            Renderer[] renderers = GetComponentsInChildren<Renderer>(true);
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null)
                    continue;

                string path = GetTransformPath(renderer.transform);
                if (path.IndexOf("panel", StringComparison.OrdinalIgnoreCase) >= 0
                    || path.IndexOf("keypad", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    return renderer;
                }
            }

            return null;
        }

        private bool CanLocalPlayerSubmitKeyboardEnter(PlayerControllerB player)
        {
            if (player == null)
                return false;
            if (player.inTerminalMenu)
                return false;
            if (player.quickMenuManager != null && player.quickMenuManager.isMenuOpen)
                return false;
            if (player.isTypingChat)
                return false;

            Vector3 playerPosition = player.gameplayCamera != null
                ? player.gameplayCamera.transform.position
                : player.transform.position;
            return Vector3.Distance(playerPosition, transform.position) <= 4f;
        }

        private static bool IsEnterButtonName(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;

            string lower = name.ToLowerInvariant();
            if (lower.Contains("enter") || lower.Contains("submit") || lower.Contains("confirm") || lower.Contains("return"))
                return true;
            if (lower == "ok" || lower.EndsWith("_ok") || lower.EndsWith("-ok"))
                return true;

            return lower.Contains("10") &&
                   (lower.Contains("bttn") || lower.Contains("button") || lower.Contains("key"));
        }

        private static bool IsDigitButtonName(string name, int digit)
        {
            if (string.IsNullOrWhiteSpace(name))
                return false;

            string digitText = Mathf.Clamp(digit, 0, 9).ToString();
            string lower = name.ToLowerInvariant();
            return lower.Contains(digitText) &&
                   (lower.Contains("bttn") || lower.Contains("button") || lower.Contains("key"));
        }

        private Transform CreateFallbackButtonVisual(int button)
        {
            var buttonObject = GameObject.CreatePrimitive(PrimitiveType.Cube);
            buttonObject.name = button == EnterButton ? "bttnEnter" : $"bttn{button}";
            buttonObject.transform.SetParent(transform, false);
            buttonObject.transform.localPosition = EstimateFallbackButtonPosition(button);
            buttonObject.transform.localRotation = Quaternion.identity;
            buttonObject.transform.localScale = button == EnterButton
                ? new Vector3(0.13f, 0.035f, 0.045f)
                : new Vector3(0.045f, 0.035f, 0.045f);

            Collider collider = buttonObject.GetComponent<Collider>();
            if (collider != null)
                Destroy(collider);

            return buttonObject.transform;
        }

        private static Vector3 EstimateFallbackButtonPosition(int button)
        {
            if (button == EnterButton)
                return new Vector3(0.055f, 0.73f, 0.435f);

            int index = button == 0 ? 10 : button - 1;
            int row = index / 3;
            int col = index % 3;
            return new Vector3((col - 1) * 0.055f, 0.92f - row * 0.06f, 0.435f);
        }

        private static GameObject FindOrCreateTriggerChild(Transform visual, string name)
        {
            Transform existing = visual != null ? visual.Find(name) : null;
            GameObject child = existing != null ? existing.gameObject : new GameObject(name);
            if (visual != null)
                child.transform.SetParent(visual, false);
            child.transform.localPosition = Vector3.zero;
            child.transform.localRotation = Quaternion.identity;
            child.transform.localScale = Vector3.one;
            return child;
        }

        private static void ConfigureTriggerCollider(GameObject triggerObject, Transform visual, int button)
        {
            triggerObject.layer = ResolveLayer("InteractableObject", InteractLayer);
            SetTagSafe(triggerObject, "InteractTrigger");

            BoxCollider collider = triggerObject.GetComponent<BoxCollider>();
            if (collider == null)
                collider = triggerObject.AddComponent<BoxCollider>();
            collider.isTrigger = true;
            Bounds bounds = CalculateButtonColliderBounds(visual);
            if (button == EnterButton)
            {
                bounds.size = new Vector3(
                    ExpandLocalColliderAxis(bounds.size.x, 2.0f, 0.002f),
                    ExpandLocalColliderAxis(bounds.size.y, 2.0f, 0.002f),
                    ExpandLocalColliderAxis(bounds.size.z, 2.5f, 0.002f));
            }
            collider.center = bounds.center;
            collider.size = bounds.size;
        }

        private static Bounds CalculateButtonColliderBounds(Transform visual)
        {
            if (visual == null)
                return new Bounds(Vector3.zero, new Vector3(0.006f, 0.006f, 0.004f));

            Renderer[] renderers = visual.GetComponentsInChildren<Renderer>(true);
            if (renderers == null || renderers.Length == 0)
                return new Bounds(Vector3.zero, new Vector3(0.006f, 0.006f, 0.004f));

            bool initialized = false;
            Bounds bounds = default;
            for (int i = 0; i < renderers.Length; i++)
            {
                Renderer renderer = renderers[i];
                if (renderer == null)
                    continue;

                Mesh mesh = GetRendererMesh(renderer);
                if (mesh == null)
                    continue;

                Bounds meshBounds = mesh.bounds;
                Vector3 min = meshBounds.min;
                Vector3 max = meshBounds.max;
                Vector3[] corners =
                {
                    new Vector3(min.x, min.y, min.z),
                    new Vector3(max.x, min.y, min.z),
                    new Vector3(min.x, max.y, min.z),
                    new Vector3(max.x, max.y, min.z),
                    new Vector3(min.x, min.y, max.z),
                    new Vector3(max.x, min.y, max.z),
                    new Vector3(min.x, max.y, max.z),
                    new Vector3(max.x, max.y, max.z),
                };

                for (int corner = 0; corner < corners.Length; corner++)
                {
                    Vector3 local = visual.InverseTransformPoint(renderer.transform.TransformPoint(corners[corner]));
                    if (!initialized)
                    {
                        bounds = new Bounds(local, Vector3.zero);
                        initialized = true;
                    }
                    else
                    {
                        bounds.Encapsulate(local);
                    }
                }
            }

            if (!initialized)
                return new Bounds(Vector3.zero, new Vector3(0.006f, 0.006f, 0.004f));

            bounds.size = new Vector3(
                ExpandLocalColliderAxis(bounds.size.x, 1.45f, 0.0005f),
                ExpandLocalColliderAxis(bounds.size.y, 1.45f, 0.0005f),
                ExpandLocalColliderAxis(bounds.size.z, 2.25f, 0.0015f));
            return bounds;
        }

        private static Bounds CalculateRendererLocalBounds(Transform localRoot, Renderer renderer)
        {
            if (localRoot == null || renderer == null)
                return new Bounds(Vector3.zero, Vector3.one * 0.01f);

            Mesh mesh = GetRendererMesh(renderer);
            if (mesh == null)
                return new Bounds(Vector3.zero, Vector3.one * 0.01f);

            Bounds meshBounds = mesh.bounds;
            Vector3 min = meshBounds.min;
            Vector3 max = meshBounds.max;
            Vector3[] corners =
            {
                new Vector3(min.x, min.y, min.z),
                new Vector3(max.x, min.y, min.z),
                new Vector3(min.x, max.y, min.z),
                new Vector3(max.x, max.y, min.z),
                new Vector3(min.x, min.y, max.z),
                new Vector3(max.x, min.y, max.z),
                new Vector3(min.x, max.y, max.z),
                new Vector3(max.x, max.y, max.z),
            };

            Bounds bounds = new Bounds(localRoot.InverseTransformPoint(renderer.transform.TransformPoint(corners[0])), Vector3.zero);
            for (int i = 1; i < corners.Length; i++)
                bounds.Encapsulate(localRoot.InverseTransformPoint(renderer.transform.TransformPoint(corners[i])));

            return bounds;
        }

        private static int SmallestAxis(Vector3 size)
        {
            if (size.x <= size.y && size.x <= size.z)
                return 0;
            if (size.y <= size.x && size.y <= size.z)
                return 1;
            return 2;
        }

        private static Vector3 AxisVector(int axis)
        {
            switch (axis)
            {
                case 0:
                    return Vector3.right;
                case 1:
                    return Vector3.up;
                default:
                    return Vector3.forward;
            }
        }

        private static Mesh GetRendererMesh(Renderer renderer)
        {
            if (renderer == null)
                return null;

            MeshFilter filter = renderer.GetComponent<MeshFilter>();
            if (filter != null && filter.sharedMesh != null)
                return filter.sharedMesh;

            SkinnedMeshRenderer skinned = renderer as SkinnedMeshRenderer;
            return skinned != null ? skinned.sharedMesh : null;
        }

        private static float ExpandLocalColliderAxis(float size, float multiplier, float padding)
        {
            if (size <= 0.00001f)
                return padding;

            return Mathf.Max(size * multiplier, size + padding);
        }

        private void AnimateButton(Transform visual)
        {
            if (visual == null)
                return;

            if (_buttonAnimations.TryGetValue(visual, out Coroutine running) && running != null)
                StopCoroutine(running);

            _buttonAnimations[visual] = StartCoroutine(AnimateButtonRoutine(visual));
        }

        private IEnumerator AnimateButtonRoutine(Transform visual)
        {
            Vector3 start = visual.localPosition;
            Vector3 pressed = start + new Vector3(0f, 0f, ButtonPressDistance);
            float elapsed = 0f;

            while (elapsed < ButtonPressDuration)
            {
                elapsed += Time.deltaTime;
                visual.localPosition = Vector3.Lerp(start, pressed, Mathf.Clamp01(elapsed / ButtonPressDuration));
                yield return null;
            }

            visual.localPosition = pressed;
            elapsed = 0f;

            while (elapsed < ButtonReturnDuration)
            {
                elapsed += Time.deltaTime;
                visual.localPosition = Vector3.Lerp(pressed, start, Mathf.Clamp01(elapsed / ButtonReturnDuration));
                yield return null;
            }

            visual.localPosition = start;
            _buttonAnimations.Remove(visual);
        }

        private void DisableDemoKeypadBehaviours()
        {
            MonoBehaviour[] behaviours = GetComponentsInChildren<MonoBehaviour>(true);
            for (int i = 0; i < behaviours.Length; i++)
            {
                MonoBehaviour behaviour = behaviours[i];
                if (behaviour == null)
                    continue;

                Type type = behaviour.GetType();
                string fullName = type.FullName ?? string.Empty;
                if (string.Equals(fullName, "NavKeypad.Keypad", StringComparison.Ordinal)
                    || string.Equals(fullName, "NavKeypad.KeypadInteractionFPV", StringComparison.Ordinal))
                {
                    behaviour.enabled = false;
                }
            }
        }

        private void PlayClick()
        {
            PlayOneShot(_clickClip, 0.62f);
        }

        private void PlayDenied()
        {
            PlayOneShot(_deniedClip, 0.75f);
        }

        private void PlayGranted()
        {
            PlayOneShot(_grantedClip, 0.8f);
        }

        private void PlayOneShot(AudioClip clip, float volume)
        {
            ResolveAudio();
            if (_audioSource != null && clip != null)
                _audioSource.PlayOneShot(clip, volume);
        }

        private static Color GetDisplayColor(CompanyStashKeypadDisplayState state)
        {
            switch (state)
            {
                case CompanyStashKeypadDisplayState.Denied:
                    return DeniedColor;
                case CompanyStashKeypadDisplayState.Granted:
                    return GrantedColor;
                default:
                    return NormalColor;
            }
        }

        private static string ButtonLabel(int button)
        {
            return button == EnterButton ? "Press [Enter]" : $"Press [{Mathf.Clamp(button, 0, 9)}]";
        }

        private static string ButtonObjectName(int button)
        {
            return button == EnterButton ? "Enter" : button.ToString();
        }

        private static Bounds Encapsulate(Bounds a, Bounds b)
        {
            a.Encapsulate(b.min);
            a.Encapsulate(b.max);
            return a;
        }

        private static string GetTransformPath(Transform transform)
        {
            if (transform == null)
                return string.Empty;

            string path = transform.name;
            Transform current = transform.parent;
            while (current != null)
            {
                path = current.name + "/" + path;
                current = current.parent;
            }
            return path;
        }

        private static int ResolveLayer(string name, int fallback)
        {
            int layer = LayerMask.NameToLayer(name);
            return layer >= 0 ? layer : fallback;
        }

        private static void SetTagSafe(GameObject obj, string tag)
        {
            try
            {
                obj.tag = tag;
            }
            catch
            {
                obj.tag = "Untagged";
            }
        }
    }

    public sealed class CompanyStashKeypadButton : MonoBehaviour
    {
        public CompanyStashKeypadInteractor Owner;
        public int Button;
        public Transform Visual;

        private InteractTrigger _trigger;
        private Collider _collider;

        internal void ConfigureTrigger()
        {
            _collider = GetComponent<Collider>();
            _trigger = GetComponent<InteractTrigger>();
            if (_trigger == null)
                _trigger = gameObject.AddComponent<InteractTrigger>();

            ConfigureCommonTrigger(_trigger);
            _trigger.onInteract.RemoveListener(OnInteract);
            _trigger.onInteract.AddListener(OnInteract);
            RefreshState();
        }

        internal void RefreshState()
        {
            if (_trigger == null)
                return;

            bool available = Owner != null && Owner.IsButtonInteractable();
            _trigger.interactable = available;
            _trigger.hoverTip = Owner != null ? Owner.GetButtonTip(Button) : "Press keypad";
            _trigger.disabledHoverTip = Owner != null ? Owner.GetDisabledTip() : "[ Keypad unavailable ]";
            ApplyInteractionIcons(_trigger);
            if (_collider != null)
                _collider.enabled = true;
        }

        public void OnInteract(PlayerControllerB player)
        {
            Owner?.RequestButtonPress(Button, player, Visual);
            RefreshState();
        }

        /// <summary>Vanilla's grab icon, reused as the keypad hover icon.</summary>
        private static void ApplyInteractionIcons(InteractTrigger trigger)
        {
            if (trigger == null || trigger.hoverIcon != null)
                return;

            PlayerControllerB player = GameNetworkManager.Instance?.localPlayerController
                                       ?? StartOfRound.Instance?.localPlayerController;
            if (player?.grabItemIcon == null)
                return;

            trigger.hoverIcon = player.grabItemIcon;
            trigger.disabledHoverIcon = player.grabItemIcon;
        }

        private static void ConfigureCommonTrigger(InteractTrigger trigger)
        {
            trigger.oneHandedItemAllowed = true;
            trigger.twoHandedItemAllowed = true;
            trigger.holdInteraction = false;
            trigger.timeToHold = 0.1f;
            trigger.timeToHoldSpeedMultiplier = 1f;
            trigger.interactCooldown = true;
            trigger.cooldownTime = 0.08f;
            trigger.disableTriggerMesh = true;
            // A null disabledHoverTip throws inside vanilla
            // PlayerControllerB.SetHoverTipAndCurrentInteractTrigger (it assigns cursorTip.text from
            // the field and then calls .Replace on it). AddComponent leaves both fields null.
            trigger.hoverTip ??= string.Empty;
            trigger.disabledHoverTip ??= string.Empty;
            ApplyInteractionIcons(trigger);

            if (trigger.onInteract == null)
                trigger.onInteract = new InteractEvent();
            if (trigger.onInteractEarly == null)
                trigger.onInteractEarly = new InteractEvent();
            if (trigger.onInteractEarlyOtherClients == null)
                trigger.onInteractEarlyOtherClients = new InteractEvent();
            if (trigger.onStopInteract == null)
                trigger.onStopInteract = new InteractEvent();
            if (trigger.onCancelAnimation == null)
                trigger.onCancelAnimation = new InteractEvent();
            if (trigger.holdingInteractEvent == null)
                trigger.holdingInteractEvent = new InteractEventFloat();
        }
    }
}
