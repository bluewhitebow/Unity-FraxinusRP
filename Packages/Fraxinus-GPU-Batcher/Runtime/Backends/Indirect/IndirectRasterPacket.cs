#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
using System.Collections.Generic;
using FraxinusEngine.Rendering.Ultra;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

namespace Fraxinus.GPUBatcher.Backends.Indirect
{
    // Recorded by the owning native opaque or depth pass, alongside its renderer list.
    internal sealed class IndirectRasterPacket : IOpaqueRasterExtension
    {
        private List<GPUBatcherRenderer.IndirectDraw> _draws;
        private BufferHandle _args, _visibility, _matrices;
        private OpaqueRasterPath _path;
        private int _layerMask;
        private bool _depthPrimed;
        private IndirectUniformPages _pages;
        private IndirectVertexTextures _textures;
        private Camera _camera;

        internal void Prepare(Camera camera, OpaqueRasterPath path, int layerMask, bool depthPrimed,
            List<GPUBatcherRenderer.IndirectDraw> draws, BufferHandle args, BufferHandle visibility, BufferHandle matrices,
            IndirectUniformPages pages, IndirectVertexTextures textures)
        {
            _path = path;
            _layerMask = layerMask;
            _depthPrimed = depthPrimed;
            _draws = draws;
            _args = args;
            _visibility = visibility;
            _matrices = matrices;
            _pages = pages;
            _textures = textures;
            _camera = camera;
        }

        public void DeclareResources(IRasterRenderGraphBuilder builder)
        {
            if (_pages != null)
            {
                _pages.DeclareRasterResources(builder);
                return;
            }
            builder.UseBuffer(_args, AccessFlags.Read);
            if (_textures != null)
            {
                _textures.DeclareRasterResources(builder);
                return;
            }
            builder.UseBuffer(_visibility, AccessFlags.Read);
            builder.UseBuffer(_matrices, AccessFlags.Read);
        }

        public void Execute(RasterCommandBuffer cmd)
        {
            GraphicsBuffer arguments = _args;
            int count = 0;
            foreach (var draw in _draws)
            {
                if ((_layerMask & (1 << draw.layer)) == 0) continue;
                var binding = draw.binding;
                int pass = _path switch
                {
                    OpaqueRasterPath.GBuffer => _depthPrimed ? binding.gbufferPrimedPass : binding.gbufferPass,
                    OpaqueRasterPath.Forward => _depthPrimed ? binding.forwardPrimedPass : binding.forwardPass,
                    OpaqueRasterPath.DepthOnly => binding.depthPass,
                    OpaqueRasterPath.DepthNormals => binding.depthNormalsPass,
                    _ => -1
                };
                if (pass < 0) continue;
                cmd.DrawMeshInstancedIndirect(draw.mesh, draw.submesh, draw.material, pass,
                    arguments, draw.argsOffsetBytes, draw.properties);
                ++count;
            }
            if (_path == OpaqueRasterPath.GBuffer || _path == OpaqueRasterPath.Forward)
                GPUBatcherRenderer.activeIndirectRenderer?.RecordIndirectSubmission(_camera, count,
                    _path == OpaqueRasterPath.GBuffer ? "Draw GBuffer" : "Draw Objects Pass");
        }
    }
}
#endif
