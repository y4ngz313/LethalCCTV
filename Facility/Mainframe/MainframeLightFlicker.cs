using System.Collections.Generic;
using UnityEngine;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.Facility.Mainframe
{
    /// <summary>The rack's three activity lamps flicker together without lighting the room.</summary>
    internal sealed class MainframeLightFlicker : MonoBehaviour
    {
        private const float MinMultiplier = 0.72f;
        private const float MaxMultiplier = 1.18f;
        private const float DropEveryMin = 1.8f;
        private const float DropEveryMax = 4.2f;
        private static readonly int EmissiveColor = Shader.PropertyToID("_EmissiveColor");

        private readonly List<(Renderer Renderer, Vector4 Emission)> _lamps = new();
        private MaterialPropertyBlock _properties;
        private float _seed;
        private float _nextDropTime;
        private float _dropBlend;

        private void OnEnable()
        {
            _seed = Mathf.Repeat(GetInstanceID() * 0.137f, 256f);
            _nextDropTime = Time.unscaledTime + Random.Range(DropEveryMin, DropEveryMax);
            _properties ??= new MaterialPropertyBlock();
            foreach (Renderer renderer in GetComponentsInChildren<Renderer>(includeInactive: true))
            {
                if (!renderer.name.StartsWith("Mainframe_LEDs_", System.StringComparison.Ordinal))
                    continue;

                Material material = renderer.sharedMaterial;
                if (material != null && material.HasProperty(EmissiveColor))
                    _lamps.Add((renderer, material.GetVector(EmissiveColor)));
            }

            CctvModuleConfig.Log?.LogInfo($"[MoonContracts] MAINFRAME_LIGHTING activity lamps={_lamps.Count}.");
        }

        private void OnDisable()
        {
            Apply(1f);
            _lamps.Clear();
        }

        private void Update()
        {
            float now = Time.unscaledTime;
            if (now >= _nextDropTime)
            {
                _dropBlend = 1f;
                _nextDropTime = now + Random.Range(DropEveryMin, DropEveryMax);
            }

            _dropBlend = Mathf.MoveTowards(_dropBlend, 0f, Time.unscaledDeltaTime * 6f);

            float slow = Mathf.PerlinNoise(_seed, now * 0.65f);
            float quick = Mathf.PerlinNoise(_seed + 19.37f, now * 3.1f);
            float noise = 0.88f + slow * 0.22f + (quick - 0.5f) * 0.08f;
            float drop = Mathf.Lerp(1f, 0.68f, _dropBlend);
            Apply(Mathf.Clamp(noise * drop, MinMultiplier, MaxMultiplier));
        }

        private void Apply(float multiplier)
        {
            foreach (var (renderer, emission) in _lamps)
            {
                if (renderer == null)
                    continue;

                renderer.GetPropertyBlock(_properties);
                // HDRP stores linear emission. SetColor would gamma-convert it.
                _properties.SetVector(EmissiveColor, emission * multiplier);
                renderer.SetPropertyBlock(_properties);
            }
        }
    }
}
