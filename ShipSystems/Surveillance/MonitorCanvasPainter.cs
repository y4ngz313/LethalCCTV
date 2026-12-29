using System.Collections.Generic;
using TMPro;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Sprites;
using UnityEngine.UI;

namespace Y4NGZCompany.ShipSystems.Surveillance
{
    /// <summary>
    /// Draws a monitor canvas straight into its render texture: the canvas's active graphics in hierarchy
    /// order, as one mesh, with the materials and textures the canvas would use. The picture is the one an
    /// HDRP camera makes of the same canvas, without the cost of that camera (#2366).
    /// Knows plain <see cref="Image"/>, <see cref="RawImage"/> and <see cref="TextMeshProUGUI"/> graphics
    /// without masks. <see cref="TryPaint"/> returns false, with the texture untouched, for anything else;
    /// the caller then renders its camera.
    /// </summary>
    internal sealed class MonitorCanvasPainter
    {
        private static readonly int MainTexId = Shader.PropertyToID("_MainTex");
        private static readonly int ScreenParamsId = Shader.PropertyToID("_ScreenParams");
        private static readonly byte[] LinearByte = BuildLinearTable();

        private struct Run
        {
            internal Material Material;
            // Null for text: the font material carries its own atlas.
            internal Texture Texture;
            internal int IndexStart;
            internal int IndexCount;
        }

        private readonly List<Vector3> _vertices = new List<Vector3>(1024);
        private readonly List<Color32> _colors = new List<Color32>(1024);
        private readonly List<Vector2> _uv0 = new List<Vector2>(1024);
        private readonly List<Vector2> _uv1 = new List<Vector2>(1024);
        private readonly List<ushort> _indices = new List<ushort>(1536);
        private readonly List<Run> _runs = new List<Run>(32);
        private Mesh _mesh;
        private CommandBuffer _commands;
        private MaterialPropertyBlock _block;
        private Matrix4x4 _worldToCanvas;

        /// <summary>The type name of the graphic the last refused paint stopped at.</summary>
        internal string Unsupported { get; private set; }

        /// <summary>Paints <paramref name="canvas"/>, centred on its own origin, over the whole of <paramref name="target"/>.</summary>
        internal bool TryPaint(RectTransform canvas, Vector2 canvasSize, Color background, RenderTexture target)
        {
            Unsupported = null;
            if (canvas == null || target == null || !target.IsCreated())
                return false;

            _vertices.Clear();
            _colors.Clear();
            _uv0.Clear();
            _uv1.Clear();
            _indices.Clear();
            _runs.Clear();
            _worldToCanvas = canvas.worldToLocalMatrix;
            if (!Collect(canvas, 1f) || _vertices.Count > ushort.MaxValue)
                return false;

            UploadMesh();
            Draw(canvasSize, background, target);
            return true;
        }

        internal void Release()
        {
            if (_mesh != null)
                Object.Destroy(_mesh);
            _mesh = null;
            _commands?.Release();
            _commands = null;
            _runs.Clear();
        }

        // Hierarchy order is canvas draw order: a parent, then its children from first to last.
        private bool Collect(Transform node, float alpha)
        {
            if (node.TryGetComponent(out CanvasGroup group) && group.enabled)
                alpha = group.ignoreParentGroups ? group.alpha : alpha * group.alpha;

            if (node.TryGetComponent(out Graphic graphic) && graphic.isActiveAndEnabled && !AddGraphic(graphic, alpha))
            {
                Unsupported = graphic.GetType().Name;
                return false;
            }

            for (int i = 0; i < node.childCount; i++)
            {
                Transform child = node.GetChild(i);
                if (child.gameObject.activeSelf && !Collect(child, alpha))
                    return false;
            }
            return true;
        }

        private bool AddGraphic(Graphic graphic, float alpha)
        {
            // The owning text adds its fallback-font meshes itself.
            if (graphic is TMP_SubMeshUI)
                return true;
            if (graphic is TextMeshProUGUI text)
                return AddText(text, alpha);
            if (graphic is RawImage raw)
                return AddRawImage(raw, alpha);
            // An exact type: a subclass may build its own geometry.
            if (graphic.GetType() == typeof(Image))
                return AddImage((Image)graphic, alpha);
            return false;
        }

        private bool AddImage(Image image, float alpha)
        {
            Rect rect = image.rectTransform.rect;
            Sprite sprite = image.overrideSprite;
            if (sprite == null)
            {
                AddQuad(image, alpha, rect.min, rect.max, Vector2.zero, Vector2.one);
                return true;
            }

            if (image.type != Image.Type.Simple || image.useSpriteMesh || image.preserveAspect)
                return false;

            // As Image.GenerateSimpleSprite: the quad covers the packed part of the sprite's rect.
            Vector4 padding = DataUtility.GetPadding(sprite);
            Vector4 uv = DataUtility.GetOuterUV(sprite);
            int width = Mathf.RoundToInt(sprite.rect.width);
            int height = Mathf.RoundToInt(sprite.rect.height);
            Vector2 min = rect.min + Vector2.Scale(rect.size, new Vector2(padding.x / width, padding.y / height));
            Vector2 max = rect.min + Vector2.Scale(rect.size, new Vector2((width - padding.z) / width, (height - padding.w) / height));
            AddQuad(image, alpha, min, max, new Vector2(uv.x, uv.y), new Vector2(uv.z, uv.w));
            return true;
        }

        private bool AddRawImage(RawImage raw, float alpha)
        {
            Rect rect = raw.rectTransform.rect;
            Rect uv = raw.uvRect;
            AddQuad(raw, alpha, rect.min, rect.max, uv.min, uv.max);
            return true;
        }

        private void AddQuad(Graphic graphic, float alpha, Vector2 min, Vector2 max, Vector2 uvMin, Vector2 uvMax)
        {
            Color32 color = VertexColor(graphic.color, alpha);
            if (color.a == 0)
                return;

            BeginRun(graphic.materialForRendering, graphic.mainTexture);
            Matrix4x4 toCanvas = _worldToCanvas * graphic.rectTransform.localToWorldMatrix;
            int first = _vertices.Count;
            AddVertex(toCanvas.MultiplyPoint3x4(new Vector3(min.x, min.y)), color, uvMin, Vector2.zero);
            AddVertex(toCanvas.MultiplyPoint3x4(new Vector3(min.x, max.y)), color, new Vector2(uvMin.x, uvMax.y), Vector2.zero);
            AddVertex(toCanvas.MultiplyPoint3x4(new Vector3(max.x, max.y)), color, uvMax, Vector2.zero);
            AddVertex(toCanvas.MultiplyPoint3x4(new Vector3(max.x, min.y)), color, new Vector2(uvMax.x, uvMin.y), Vector2.zero);
            AddQuadIndices(first);
        }

        private bool AddText(TextMeshProUGUI text, float alpha)
        {
            // Lays out a changed text now; the canvas would only do it later this frame.
            text.Rebuild(CanvasUpdate.PreRender);
            TMP_TextInfo info = text.textInfo;
            if (info == null || info.characterCount == 0)
                return true;

            Matrix4x4 toCanvas = _worldToCanvas * text.rectTransform.localToWorldMatrix;
            for (int m = 0; m < info.materialCount; m++)
            {
                TMP_MeshInfo mesh = info.meshInfo[m];
                int count = mesh.vertices == null ? 0 : Mathf.Min(mesh.vertexCount, mesh.vertices.Length);
                if (count < 4)
                    continue;

                Material material = m == 0 ? text.materialForRendering : mesh.material;
                if (material == null)
                    return false;

                BeginRun(material, null);
                for (int v = 0; v + 3 < count; v += 4)
                {
                    int first = _vertices.Count;
                    for (int corner = v; corner < v + 4; corner++)
                    {
                        AddVertex(toCanvas.MultiplyPoint3x4(mesh.vertices[corner]), VertexColor(mesh.colors32[corner], alpha),
                            mesh.uvs0[corner], mesh.uvs2[corner]);
                    }
                    AddQuadIndices(first);
                }
            }
            return true;
        }

        private void BeginRun(Material material, Texture texture)
        {
            if (_runs.Count > 0)
            {
                Run last = _runs[_runs.Count - 1];
                if (ReferenceEquals(last.Material, material) && ReferenceEquals(last.Texture, texture))
                    return;
            }
            _runs.Add(new Run { Material = material, Texture = texture, IndexStart = _indices.Count });
        }

        private void AddVertex(Vector3 position, Color32 color, Vector2 uv0, Vector2 uv1)
        {
            _vertices.Add(position);
            _colors.Add(color);
            _uv0.Add(uv0);
            _uv1.Add(uv1);
        }

        private void AddQuadIndices(int first)
        {
            _indices.Add((ushort)first);
            _indices.Add((ushort)(first + 1));
            _indices.Add((ushort)(first + 2));
            _indices.Add((ushort)(first + 2));
            _indices.Add((ushort)(first + 3));
            _indices.Add((ushort)first);
            Run run = _runs[_runs.Count - 1];
            run.IndexCount += 6;
            _runs[_runs.Count - 1] = run;
        }

        private void UploadMesh()
        {
            if (_mesh == null)
            {
                _mesh = new Mesh { name = "LethalCCTV_MonitorCanvas", hideFlags = HideFlags.HideAndDontSave };
                _mesh.MarkDynamic();
            }

            const MeshUpdateFlags Unchecked = MeshUpdateFlags.DontRecalculateBounds | MeshUpdateFlags.DontValidateIndices;
            _mesh.Clear();
            _mesh.SetVertices(_vertices);
            _mesh.SetColors(_colors);
            _mesh.SetUVs(0, _uv0);
            _mesh.SetUVs(1, _uv1);
            _mesh.SetIndexBufferParams(_indices.Count, IndexFormat.UInt16);
            _mesh.SetIndexBufferData(_indices, 0, 0, _indices.Count, Unchecked);
            _mesh.subMeshCount = _runs.Count;
            for (int i = 0; i < _runs.Count; i++)
                _mesh.SetSubMesh(i, new SubMeshDescriptor(_runs[i].IndexStart, _runs[i].IndexCount), Unchecked);
        }

        private void Draw(Vector2 canvasSize, Color background, RenderTexture target)
        {
            if (_commands == null)
                _commands = new CommandBuffer { name = "LethalCCTV Monitor Canvas" };
            if (_block == null)
                _block = new MaterialPropertyBlock();

            // The text shader sizes its edge from the pixels per canvas unit, which it takes from here.
            Vector4 screenParams = Shader.GetGlobalVector(ScreenParamsId);
            _commands.Clear();
            _commands.SetRenderTarget(target);
            _commands.ClearRenderTarget(false, true, background);
            _commands.SetGlobalVector(ScreenParamsId, new Vector4(target.width, target.height, 1f + 1f / target.width, 1f + 1f / target.height));
            Vector2 half = canvasSize * 0.5f;
            _commands.SetViewProjectionMatrices(Matrix4x4.identity, Matrix4x4.Ortho(-half.x, half.x, -half.y, half.y, -1f, 1f));
            for (int i = 0; i < _runs.Count; i++)
            {
                Run run = _runs[i];
                _block.Clear();
                if (run.Texture != null)
                    _block.SetTexture(MainTexId, run.Texture);
                _commands.DrawMesh(_mesh, Matrix4x4.identity, run.Material, i, 0, _block);
            }
            _commands.SetGlobalVector(ScreenParamsId, screenParams);

            RenderTexture active = RenderTexture.active;
            bool srgbWrite = GL.sRGBWrite;
            GL.sRGBWrite = QualitySettings.activeColorSpace == ColorSpace.Linear;
            try
            {
                Graphics.ExecuteCommandBuffer(_commands);
            }
            finally
            {
                GL.sRGBWrite = srgbWrite;
                RenderTexture.active = active;
            }
        }

        // A canvas hands its shaders linear vertex colours; graphics and text store them as authored.
        private static Color32 VertexColor(Color32 color, float alpha)
        {
            color.r = LinearByte[color.r];
            color.g = LinearByte[color.g];
            color.b = LinearByte[color.b];
            color.a = (byte)Mathf.RoundToInt(color.a * Mathf.Clamp01(alpha));
            return color;
        }

        private static byte[] BuildLinearTable()
        {
            var table = new byte[256];
            for (int i = 0; i < table.Length; i++)
                table[i] = (byte)Mathf.RoundToInt(Mathf.GammaToLinearSpace(i / 255f) * 255f);
            return table;
        }
    }
}
