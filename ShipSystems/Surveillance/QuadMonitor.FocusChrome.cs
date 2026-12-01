using System;
using System.Collections.Generic;
using Y4NGZCompany.Facility.Cameras;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.HighDefinition;
using Y4NGZCompany.Bootstrap;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    internal static partial class QuadMonitor
    {
        // The chrome is built in two stages: the
        // geometry (root, materials, rules, corners) here, the TMP labels in
        // CreateFocusChromeLabels on the next frame. The root stays active and unpublished between
        // them; DisableStagedRenderers keeps it from drawing.
        private static void CreateFocusChromeGeometry(SpawnBuild b)
        {
            Mesh quadMesh = b.QuadMesh;
            b.FocusChromeRoot = new GameObject("PhysicalFocusChrome");
            Transform chrome = b.FocusChromeRoot.transform;
            chrome.SetParent(b.Root.transform, worldPositionStays: false);
            chrome.localPosition = Vector3.zero;
            chrome.localRotation = Quaternion.identity;
            chrome.localScale = Vector3.one;

            long childStartedAt = CctvChildTiming.Start();
            Material rule = CreateFocusChromeMaterial("LethalCCTV_FocusChromeRule", new Color(0.025f, 0.58f, 0.22f, 1f), b.FocusChromeMaterials);
            Material ruleDim = CreateFocusChromeMaterial("LethalCCTV_FocusChromeRuleDim", new Color(0.014f, 0.22f, 0.12f, 1f), b.FocusChromeMaterials);
            childStartedAt = CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeGeometry.Materials", childStartedAt, 2);
            const float outerW = 944f;
            const float outerH = 690f;
            const float line = 2.0f;
            const float thick = 3.0f;
            const float topSectionH = 480f;
            const float bottomDividerX = 56f;
            const float rightColumnCenterX = 267f;
            const float rightTopPanelH = 92f;

            CreateFocusChromeRule(chrome, "ChromeTopRule", new Vector2(0f, outerH * 0.5f), new Vector2(outerW, line), ruleDim, quadMesh);
            CreateFocusChromeRule(chrome, "ChromeBottomRule", new Vector2(0f, -outerH * 0.5f), new Vector2(outerW, line), ruleDim, quadMesh);
            CreateFocusChromeRule(chrome, "ChromeLeftRule", new Vector2(-outerW * 0.5f, 0f), new Vector2(line, outerH), ruleDim, quadMesh);
            CreateFocusChromeRule(chrome, "ChromeRightRule", new Vector2(outerW * 0.5f, 0f), new Vector2(line, outerH), ruleDim, quadMesh);

            float mainDividerY = FOCUS_CHROME_LAYOUT_HEIGHT_PX * 0.5f - topSectionH;
            CreateFocusChromeRule(chrome, "ChromeMainDivider", new Vector2(0f, mainDividerY), new Vector2(outerW, thick), rule, quadMesh);
            CreateFocusChromeRule(chrome, "ChromeBottomColumnDivider", new Vector2(bottomDividerX, -248f), new Vector2(thick, 210f), rule, quadMesh);
            CreateFocusChromeRule(chrome, "ChromeRightSectionDivider", new Vector2(rightColumnCenterX, -226f), new Vector2(392f, line), ruleDim, quadMesh);
            CreateFocusChromeRule(chrome, "ChromeControlsDivider", new Vector2(rightColumnCenterX, -166f), new Vector2(thick, rightTopPanelH), ruleDim, quadMesh);

            CreateFocusChromeCorner(chrome, "ChromeCameraCornerTL", new Vector2(-456f, 254f), true, true, rule, quadMesh);
            CreateFocusChromeCorner(chrome, "ChromeCameraCornerTR", new Vector2(456f, 254f), false, true, rule, quadMesh);
            CreateFocusChromeCorner(chrome, "ChromeCameraCornerBL", new Vector2(-456f, -104f), true, false, rule, quadMesh);
            CreateFocusChromeCorner(chrome, "ChromeCameraCornerBR", new Vector2(456f, -104f), false, false, rule, quadMesh);
            CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeGeometry.Rules", childStartedAt, chrome.childCount);
        }

        /// <summary>
        /// The font the chrome labels use, resolved on its own frame: the first resolve of the
        /// session scans the loaded font assets, which the material and TMP setup of
        /// <see cref="WarmFocusChromeFont"/> must not share a frame with. A missing font skips
        /// the warm; CreateFocusChromeLabels reports it.
        /// </summary>
        private static void ResolveFocusChromeFont(SpawnBuild b)
        {
            b.FocusChromeFontAsset = ResolveTMPFontAsset();
            b.Stage = b.FocusChromeFontAsset != null ? SpawnStage.FocusChromeFontWarm : SpawnStage.FocusChromeLabels;
        }

        /// <summary>
        /// The first TextMeshPro of the session carries a large one-time TMP setup cost, so the
        /// warm is three stages on
        /// three gate frames, after <see cref="ResolveFocusChromeFont"/>: this one builds the one
        /// font material every chrome label shares
        /// (cull-off, so no label instances <c>tmp.fontMaterial</c> of its own) and the hidden
        /// warm label with the exact font, bold style and material (TMP component setup and font
        /// definition read); <see cref="WarmFocusChromeFontAtlas"/> populates a dynamic glyph atlas;
        /// <see cref="WarmFocusChromeFontMesh"/> runs the first text parse and mesh build and
        /// discards the label. The labels stage then finds the whole TMP pipeline warm.
        /// </summary>
        private static void WarmFocusChromeFont(SpawnBuild b)
        {
            TMP_FontAsset fontAsset = b.FocusChromeFontAsset;
            if (fontAsset == null)
            {
                b.Stage = SpawnStage.FocusChromeLabels;
                return;
            }
            long childStartedAt = CctvChildTiming.Start();
            Material fontMaterial = EnsureFocusChromeFontMaterial(b, fontAsset);
            childStartedAt = CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeFontWarm.Material", childStartedAt);

            var go = new GameObject("ChromeFontWarm");
            go.transform.SetParent(b.FocusChromeRoot.transform, worldPositionStays: false);
            var tmp = go.AddComponent<TextMeshPro>();
            childStartedAt = CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeFontWarm.AddTMP", childStartedAt);
            tmp.font = fontAsset;
            tmp.fontSharedMaterial = fontMaterial;
            tmp.fontStyle = FontStyles.Bold;
            tmp.fontSize = 0.0095f;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Overflow;
            CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeFontWarm.Configure", childStartedAt);
            b.FocusChromeWarmText = tmp;
            // A static atlas has nothing to populate; skip the stage so no frame is spent on it.
            b.Stage = fontAsset.atlasPopulationMode == AtlasPopulationMode.Dynamic
                ? SpawnStage.FocusChromeFontWarmAtlas
                : SpawnStage.FocusChromeFontWarmMesh;
        }

        /// <summary>Every glyph the chrome labels draw, added to the dynamic atlas on its own frame
        /// (the FreeType rasterise and the atlas texture upload) so the mesh stage only parses.</summary>
        private static void WarmFocusChromeFontAtlas(SpawnBuild b)
        {
            long childStartedAt = CctvChildTiming.Start();
            TMP_FontAsset fontAsset = b.FocusChromeFontAsset;
            if (fontAsset != null)
                fontAsset.TryAddCharacters(FocusChromeWarmGlyphs, out _);
            CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeFontWarm.Atlas", childStartedAt, FocusChromeWarmGlyphs.Length);
            b.Stage = SpawnStage.FocusChromeFontWarmMesh;
        }

        /// <summary>The first text parse and mesh build of the session, then the warm label goes.</summary>
        private static void WarmFocusChromeFontMesh(SpawnBuild b)
        {
            long childStartedAt = CctvChildTiming.Start();
            TextMeshPro tmp = b.FocusChromeWarmText;
            b.FocusChromeWarmText = null;
            if (tmp != null)
            {
                tmp.text = FocusChromeWarmGlyphs;
                tmp.ForceMeshUpdate();
                GameObject go = tmp.gameObject;
                go.SetActive(false);
                UnityEngine.Object.Destroy(go);
            }
            CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeFontWarm.Mesh", childStartedAt, FocusChromeWarmGlyphs.Length);
            b.Stage = SpawnStage.FocusChromeLabels;
        }

        private const string FocusChromeWarmGlyphs = "LETHALCCTV SECURITY FEED PAGE RADAR MAP INTERIOR CONTROLS SIGNAL LOG";

        /// <summary>The cull-off clone of the font's material that all focus chrome labels share.
        /// It lives in <see cref="SpawnBuild.FocusChromeMaterials"/>, so an abort or a despawn
        /// destroys it with the rest of the chrome.</summary>
        private static Material EnsureFocusChromeFontMaterial(SpawnBuild b, TMP_FontAsset fontAsset)
        {
            if (b.FocusChromeFontMaterial != null && b.FocusChromeFontAsset == fontAsset)
                return b.FocusChromeFontMaterial;

            var material = new Material(fontAsset.material) { name = "LethalCCTV_FocusChromeFont" };
            material.SetFloat("_CullMode", 0f);
            material.EnableKeyword("_FACE_CULLING_OFF");
            b.FocusChromeMaterials.Add(material);
            b.FocusChromeFontMaterial = material;
            b.FocusChromeFontAsset = fontAsset;
            return material;
        }

        private static void CreateFocusChromeLabels(SpawnBuild b)
        {
            Transform chrome = b.FocusChromeRoot.transform;
            long childStartedAt = CctvChildTiming.Start();
            TMP_FontAsset fontAsset = ResolveTMPFontAsset();
            childStartedAt = CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeLabels.Font", childStartedAt);
            if (fontAsset != null)
            {
                Material fontMaterial = EnsureFocusChromeFontMaterial(b, fontAsset);
                childStartedAt = CctvChildTiming.Start();
                CreateFocusChromeText(chrome, "ChromeTitle", "LETHALCCTV SECURITY FEED", new Vector2(-438f, 326f), new Vector2(360f, 26f), 0.0095f, new Color(0.16f, 1f, 0.32f, 1f), TextAlignmentOptions.TopLeft, fontAsset, fontMaterial, timeFirstText: true);
                // The first TMP text of the session may carry one-time TMP setup; timed alone,
                // with its AddTMP / FontMaterial / ForceMeshUpdate parts as sub-receipts.
                childStartedAt = CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeLabels.FirstText", childStartedAt, 1);
                CreateFocusChromeText(chrome, "ChromePage", "PAGE", new Vector2(382f, 326f), new Vector2(70f, 22f), 0.0066f, new Color(0.72f, 0.75f, 0.72f, 1f), TextAlignmentOptions.TopRight, fontAsset, fontMaterial);
                CreateFocusChromeText(chrome, "ChromeRadar", "RADAR MAP", new Vector2(-438f, -112f), new Vector2(130f, 22f), 0.0069f, new Color(1f, 0.60f, 0.10f, 1f), TextAlignmentOptions.TopLeft, fontAsset, fontMaterial);
                CreateFocusChromeText(chrome, "ChromeInterior", "INTERIOR", new Vector2(92f, -112f), new Vector2(100f, 22f), 0.0062f, Color.white, TextAlignmentOptions.TopLeft, fontAsset, fontMaterial);
                CreateFocusChromeText(chrome, "ChromeControls", "CONTROLS", new Vector2(274f, -112f), new Vector2(110f, 22f), 0.0062f, new Color(0.57f, 0.82f, 0.64f, 1f), TextAlignmentOptions.TopLeft, fontAsset, fontMaterial);
                CreateFocusChromeText(chrome, "ChromeSignal", "SIGNAL LOG", new Vector2(92f, -226f), new Vector2(140f, 22f), 0.0064f, new Color(1f, 0.60f, 0.10f, 1f), TextAlignmentOptions.TopLeft, fontAsset, fontMaterial);
                CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeLabels.RestTexts", childStartedAt, 5);
            }
            else
            {
                SurveillanceBootstrap.Log.LogWarning("[LethalCCTV] Focus chrome labels skipped: TMP font unavailable.");
            }

            b.FocusChromeRoot.SetActive(false);
            SurveillanceBootstrap.Log.LogInfo("[LethalCCTV] Physical focus chrome overlay created.");
        }

        private static void CreateFocusChromeCorner(Transform parent, string name, Vector2 cornerPx, bool left, bool top, Material material, Mesh quadMesh)
        {
            float sx = left ? 1f : -1f;
            float sy = top ? -1f : 1f;
            CreateFocusChromeRule(parent, name + "_H", new Vector2(cornerPx.x + sx * 22f, cornerPx.y), new Vector2(44f, 2.4f), material, quadMesh);
            CreateFocusChromeRule(parent, name + "_V", new Vector2(cornerPx.x, cornerPx.y + sy * 22f), new Vector2(2.4f, 44f), material, quadMesh);
        }

        private static void CreateFocusChromeRule(Transform parent, string name, Vector2 centerPx, Vector2 sizePx, Material material, Mesh quadMesh)
        {
            if (material == null || quadMesh == null) return;

            var go = new GameObject(name);
            go.transform.SetParent(parent, worldPositionStays: false);
            go.transform.localPosition = FocusChromePixelToLocal(centerPx, FOCUS_CHROME_Z_M);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = new Vector3(
                Mathf.Max(0.0006f, sizePx.x / FOCUS_CHROME_LAYOUT_WIDTH_PX * QUADRANT_WIDTH_M * 2f),
                Mathf.Max(0.0006f, sizePx.y / FOCUS_CHROME_LAYOUT_HEIGHT_PX * QUADRANT_HEIGHT_M * 2f),
                1f);

            var mf = go.AddComponent<MeshFilter>();
            mf.sharedMesh = quadMesh;
            var mr = go.AddComponent<MeshRenderer>();
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            mr.lightProbeUsage = UnityEngine.Rendering.LightProbeUsage.Off;
            mr.reflectionProbeUsage = UnityEngine.Rendering.ReflectionProbeUsage.Off;
            mr.sharedMaterial = material;
        }

        private static void CreateFocusChromeText(
            Transform parent,
            string name,
            string text,
            Vector2 topLeftPx,
            Vector2 sizePx,
            float fontSize,
            Color color,
            TextAlignmentOptions alignment,
            TMP_FontAsset fontAsset,
            Material fontMaterial,
            bool timeFirstText = false)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, worldPositionStays: false);
            go.transform.localPosition = FocusChromePixelToLocal(topLeftPx, FOCUS_CHROME_TEXT_Z_M);
            go.transform.localRotation = Quaternion.identity;
            go.transform.localScale = Vector3.one;

            long childStartedAt = timeFirstText ? CctvChildTiming.Start() : 0L;
            var tmp = go.AddComponent<TextMeshPro>();
            tmp.font = fontAsset;
            tmp.fontSize = fontSize;
            tmp.fontStyle = FontStyles.Bold;
            tmp.alignment = alignment;
            tmp.color = color;
            tmp.text = text;
            tmp.enableWordWrapping = false;
            tmp.overflowMode = TextOverflowModes.Overflow;
            var rt = go.GetComponent<RectTransform>();
            if (rt != null)
            {
                rt.pivot = new Vector2(0f, 1f);
                rt.sizeDelta = new Vector2(
                    sizePx.x / FOCUS_CHROME_LAYOUT_WIDTH_PX * QUADRANT_WIDTH_M * 2f,
                    sizePx.y / FOCUS_CHROME_LAYOUT_HEIGHT_PX * QUADRANT_HEIGHT_M * 2f);
            }
            if (timeFirstText)
                childStartedAt = CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeLabels.FirstText.AddTMP", childStartedAt);

            // The cull-off material is the one WarmFocusChromeFont built; no per-label
            // tmp.fontMaterial instance. Colour is a vertex colour, so sharing is safe.
            tmp.fontSharedMaterial = fontMaterial;
            if (timeFirstText)
                childStartedAt = CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeLabels.FirstText.FontMaterial", childStartedAt);

            tmp.ForceMeshUpdate();
            if (timeFirstText)
                CctvChildTiming.Record("QuadMonitor.Spawn.FocusChromeLabels.FirstText.ForceMeshUpdate", childStartedAt);
        }

        private static Vector3 FocusChromePixelToLocal(Vector2 centeredPx, float z)
        {
            float x = centeredPx.x / FOCUS_CHROME_LAYOUT_WIDTH_PX * QUADRANT_WIDTH_M * 2f;
            float y = centeredPx.y / FOCUS_CHROME_LAYOUT_HEIGHT_PX * QUADRANT_HEIGHT_M * 2f;
            return new Vector3(x, y, z);
        }

        private static Material CreateFocusChromeMaterial(string name, Color color, List<Material> sink)
        {
            Material mat = VanillaShaderInfo.SourceMaterial != null
                ? UnityEngine.Object.Instantiate(VanillaShaderInfo.SourceMaterial)
                : new Material(Shader.Find("HDRP/Unlit") ?? Shader.Find("Unlit/Color") ?? Shader.Find("Standard"));
            mat.name = name;
            BindDisplayTexture(mat, Texture2D.whiteTexture);
            SetRuntimeMaterialColor(mat, color);
            if (mat.HasProperty("_EmissiveColor")) mat.SetColor("_EmissiveColor", Color.black);
            if (mat.HasProperty("_EmissiveColorLDR")) mat.SetColor("_EmissiveColorLDR", Color.black);
            if (mat.HasProperty("_DoubleSidedEnable")) mat.SetFloat("_DoubleSidedEnable", 1f);
            if (mat.HasProperty("_CullMode")) mat.SetFloat("_CullMode", (float)UnityEngine.Rendering.CullMode.Off);
            mat.EnableKeyword("_DOUBLESIDED_ON");
            ValidateMaterial(mat);
            sink.Add(mat);
            return mat;
        }

        private static void SetFocusChromeVisible(bool visible)
        {
            if (_focusChromeRoot != null && _focusChromeRoot.activeSelf != visible)
                _focusChromeRoot.SetActive(visible);
            if (_physicalMonitorVisualsHidden)
                SetRendererTreeEnabled(_focusChromeRoot, visible);
        }

        private static void SetRendererTreeEnabled(GameObject root, bool enabled)
        {
            if (root == null)
                return;

            Renderer[] renderers = root.GetComponentsInChildren<Renderer>(includeInactive: true);
            for (int i = 0; i < renderers.Length; i++)
            {
                if (renderers[i] != null)
                    renderers[i].enabled = enabled;
            }
        }

    }
}
