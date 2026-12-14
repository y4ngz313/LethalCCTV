using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    // HDRP resolves this camera's stack before beginCameraRendering and samples
    // its sky for ambient lighting just afterwards. No scene Volume or Light
    // belongs to this override. Keep some directionality for the shelf edges.
    internal readonly struct SupportAmbient
    {
        private readonly VisualEnvironment _environment;
        private readonly GradientSky _sky;
        private readonly Fog _fog;
        private readonly IndirectLightingController _lighting;
        private readonly int _type;
        private readonly SkyAmbientMode _mode;
        private readonly Color _top, _middle, _bottom;
        private readonly SkyIntensityMode _intensityMode;
        private readonly float _multiplier, _diffuse;
        private readonly bool _fogEnabled;

        internal SupportAmbient(VolumeStack stack)
        {
            _environment = stack.GetComponent<VisualEnvironment>();
            _sky = stack.GetComponent<GradientSky>();
            _fog = stack.GetComponent<Fog>();
            _lighting = stack.GetComponent<IndirectLightingController>();
            _type = _environment.skyType.value;
            _mode = _environment.skyAmbientMode.value;
            _top = _sky.top.value;
            _middle = _sky.middle.value;
            _bottom = _sky.bottom.value;
            _intensityMode = _sky.skyIntensityMode.value;
            _multiplier = _sky.multiplier.value;
            _diffuse = _lighting.indirectDiffuseLightingMultiplier.value;
            _fogEnabled = _fog.enabled.value;
        }

        internal void Apply()
        {
            _environment.skyType.value = (int)SkyType.Gradient;
            _environment.skyAmbientMode.value = SkyAmbientMode.Dynamic;
            _sky.top.value = Color.white * 0.32f;
            _sky.middle.value = Color.white * 0.17f;
            _sky.bottom.value = Color.white * 0.08f;
            _sky.skyIntensityMode.value = SkyIntensityMode.Multiplier;
            _sky.multiplier.value = 1f;
            _lighting.indirectDiffuseLightingMultiplier.value = 1f;
            _fog.enabled.value = false;
        }

        internal void Restore()
        {
            _environment.skyType.value = _type;
            _environment.skyAmbientMode.value = _mode;
            _sky.top.value = _top;
            _sky.middle.value = _middle;
            _sky.bottom.value = _bottom;
            _sky.skyIntensityMode.value = _intensityMode;
            _sky.multiplier.value = _multiplier;
            _lighting.indirectDiffuseLightingMultiplier.value = _diffuse;
            _fog.enabled.value = _fogEnabled;
        }
    }
}
