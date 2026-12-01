using System;
using UnityEngine;
using UnityEngine.Rendering;

namespace Fraxinus.GPUBatcher
{
    /// <summary>A private, per-source material for the static opaque indirect experiment.</summary>
    internal sealed class IndirectMaterialBinding : IDisposable
    {
        const string ShaderResource = "FraxinusGPUBatcherIndirectLit";
        const string TextureShaderResource = "FraxinusGPUBatcherIndirectTextureLit";
        const string PageShaderResource = "FraxinusGPUBatcherIndirectPageLit";
        const string LargePageShaderResource = "FraxinusGPUBatcherIndirectLargePageLit";
        const int SmallPageInstances = 240;
        const int LargePageInstances = 992;
        const int InstanceBytes = 48 + 1; // packed O2W, plus a signed byte in the page's fade table
#if UNITY_EDITOR
        // Set before creating a test renderer and its materials.
        internal static bool ForceSmallUniformPagesForTests { get; set; }
#endif
        internal static int UniformPageInstanceCount
        {
            get
            {
#if UNITY_EDITOR
                if (ForceSmallUniformPagesForTests) return SmallPageInstances;
#endif
                return SystemInfo.maxConstantBufferSize >= LargePageInstances * InstanceBytes
                    ? LargePageInstances : SmallPageInstances;
            }
        }
        internal static int UniformPageByteSize => UniformPageInstanceCount * InstanceBytes;
        static Shader s_shader, s_textureShader, s_pageShader, s_largePageShader;
        static readonly int s_matrixAtlas = Shader.PropertyToID("_FraxinusIndirectMatrixAtlas");
        static readonly int s_visibilityAtlas = Shader.PropertyToID("_FraxinusIndirectVisibilityAtlas");
        static readonly int s_matrixWidthShift = Shader.PropertyToID("_FraxinusIndirectMatrixWidthShift");
        static readonly int s_visibilityWidthShift = Shader.PropertyToID("_FraxinusIndirectVisibilityWidthShift");
        static readonly int s_uniformPage = Shader.PropertyToID("_FraxinusIndirectPage");
        static readonly int s_matrices = Shader.PropertyToID("_FraxinusIndirectMatrices");
        static readonly int s_visibility = Shader.PropertyToID("_FraxinusIndirectVisibility");
        static readonly int s_base = Shader.PropertyToID("_FraxinusIndirectVisibleBase");
        static readonly int s_crossFade = Shader.PropertyToID("_FraxinusIndirectCrossFade");
        static readonly int s_renderingLayer = Shader.PropertyToID("_FraxinusIndirectRenderingLayer");
        static readonly int s_ambient = Shader.PropertyToID("_FraxinusIndirectAmbientSH");
        static readonly Vector4[] s_ambientValues = new Vector4[7];

        internal Material material { get; private set; }
        internal int forwardPass { get; }
        internal int forwardPrimedPass { get; }
        internal int depthPass { get; }
        internal int depthNormalsPass { get; }
        internal int gbufferPass { get; }
        internal int gbufferPrimedPass { get; }

        IndirectMaterialBinding(Material adapted)
        {
            material = adapted;
            forwardPass = adapted.FindPass("ForwardLit");
            forwardPrimedPass = adapted.FindPass("ForwardPrimed");
            depthPass = adapted.FindPass("DepthOnly");
            depthNormalsPass = adapted.FindPass("DepthNormals");
            gbufferPass = adapted.FindPass("GBuffer");
            gbufferPrimedPass = adapted.FindPass("GBufferPrimed");
        }

        static Shader GetShader(bool useUniformPages, bool useVertexTextures)
        {
            if (useVertexTextures)
            {
                if (!s_textureShader) s_textureShader = Resources.Load<Shader>(TextureShaderResource);
                return s_textureShader;
            }
            if (useUniformPages)
            {
                if (UniformPageInstanceCount == LargePageInstances)
                {
                    if (!s_largePageShader) s_largePageShader = Resources.Load<Shader>(LargePageShaderResource);
                    return s_largePageShader;
                }
                if (!s_pageShader) s_pageShader = Resources.Load<Shader>(PageShaderResource);
                return s_pageShader;
            }
            if (!s_shader) s_shader = Resources.Load<Shader>(ShaderResource);
            return s_shader;
        }

        internal static bool CanAdapt(Material source, out string reason, bool useUniformPages = false,
            bool useVertexTextures = false)
        {
            if (!source || !source.shader || source.shader.name != "Ultra Render Pipeline/Lit" || !source.shader.isSupported)
                reason = "The indirect experiment accepts the Fraxinus Lit shader only.";
            else if (!source.enableInstancing)
                reason = "Enable GPU Instancing on the source material.";
            else if (source.renderQueue != (int)RenderQueue.Geometry || source.GetFloat("_Surface") != 0 ||
                     source.GetFloat("_AlphaClip") != 0 || source.GetFloat("_AlphaToMask") != 0 ||
                     source.GetFloat("_ZWrite") != 1 || source.GetFloat("_SrcBlend") != 1 || source.GetFloat("_DstBlend") != 0 ||
                     source.GetFloat("_SrcBlendAlpha") != 1 || source.GetFloat("_DstBlendAlpha") != 0)
                reason = "Only ordinary, depth-writing opaque materials in the Geometry queue are supported.";
            else if (source.GetFloat("_WorkflowMode") != 1 || source.GetFloat("_ReceiveShadows") != 1 ||
                     source.GetFloat("_SpecularHighlights") != 1 || source.GetFloat("_EnvironmentReflections") != 1 ||
                     source.GetFloat("_AddPrecomputedVelocity") != 0 || source.enabledKeywords.Length != 0)
                reason = "Only the default metallic Lit workflow without material keywords or velocity overrides is supported.";
            else if (!source.GetShaderPassEnabled("UltraForward") || !source.GetShaderPassEnabled("DepthOnly"))
                reason = "The source material has disabled a required pass.";
            else
            {
                var shader = GetShader(useUniformPages, useVertexTextures);
                reason = shader && shader.isSupported ? null : "The indirect Lit shader is unavailable on this device.";
            }
            return reason == null;
        }

        internal static bool TryCreate(Material source, out IndirectMaterialBinding binding, out string reason,
            bool useUniformPages = false, bool useVertexTextures = false)
        {
            binding = null;
            if (!CanAdapt(source, out reason, useUniformPages, useVertexTextures)) return false;
            var adapted = new Material(GetShader(useUniformPages, useVertexTextures));
            adapted.CopyPropertiesFromMaterial(source);
            adapted.name = source.name + " (Fraxinus Indirect)";
            adapted.hideFlags = HideFlags.HideAndDontSave;
            adapted.enableInstancing = true;
            var candidate = new IndirectMaterialBinding(adapted);
            // Fraxinus Lit and its indirect adapter use the Forward path on OpenGL.
            bool needsGBuffer = SystemInfo.graphicsDeviceType != GraphicsDeviceType.OpenGLES3 &&
                                SystemInfo.graphicsDeviceType != GraphicsDeviceType.OpenGLCore;
            if (candidate.forwardPass >= 0 && candidate.forwardPrimedPass >= 0 && candidate.depthPass >= 0 &&
                candidate.depthNormalsPass >= 0 && (!needsGBuffer || (candidate.gbufferPass >= 0 && candidate.gbufferPrimedPass >= 0)))
            {
                binding = candidate;
                return true;
            }
            candidate.Dispose();
            reason = "The indirect Lit shader is missing a required GBuffer, forward or depth pass.";
            return false;
        }

        internal static void SetDrawProperties(MaterialPropertyBlock block, GraphicsBuffer matrices,
            GraphicsBuffer visibility, int visibleBase, bool crossFade = false, uint renderingLayerMask = 1u)
        {
            block.SetBuffer(s_matrices, matrices);
            block.SetBuffer(s_visibility, visibility);
            block.SetInteger(s_base, visibleBase);
            SetLightingAndFade(block, crossFade, renderingLayerMask);
        }

        internal static void SetPageDrawProperties(MaterialPropertyBlock block, GraphicsBuffer constants,
            int pageOffsetBytes, bool crossFade, uint renderingLayerMask = 1u)
        {
            block.SetConstantBuffer(s_uniformPage, constants, pageOffsetBytes, UniformPageByteSize);
            SetLightingAndFade(block, crossFade, renderingLayerMask);
        }

        internal static void SetTextureDrawProperties(MaterialPropertyBlock block, Texture matrices, int matrixWidthShift,
            Texture visibility, int visibilityWidthShift, int visibleBase, bool crossFade, uint renderingLayerMask = 1u)
        {
            block.SetTexture(s_matrixAtlas, matrices);
            block.SetTexture(s_visibilityAtlas, visibility);
            block.SetInteger(s_matrixWidthShift, matrixWidthShift);
            block.SetInteger(s_visibilityWidthShift, visibilityWidthShift);
            block.SetInteger(s_base, visibleBase);
            SetLightingAndFade(block, crossFade, renderingLayerMask);
        }

        static void SetLightingAndFade(MaterialPropertyBlock block, bool crossFade, uint renderingLayerMask)
        {
            block.SetInteger(s_crossFade, crossFade ? 1 : 0);
            block.SetInteger(s_renderingLayer, unchecked((int)renderingLayerMask));
            var sh = new SHCoefficients(RenderSettings.ambientProbe);
            s_ambientValues[0] = sh.SHAr;
            s_ambientValues[1] = sh.SHAg;
            s_ambientValues[2] = sh.SHAb;
            s_ambientValues[3] = sh.SHBr;
            s_ambientValues[4] = sh.SHBg;
            s_ambientValues[5] = sh.SHBb;
            s_ambientValues[6] = sh.SHC;
            block.SetVectorArray(s_ambient, s_ambientValues);
        }

        public void Dispose()
        {
            if (!material) return;
            CoreUtils.Destroy(material);
            material = null;
        }
    }
}
