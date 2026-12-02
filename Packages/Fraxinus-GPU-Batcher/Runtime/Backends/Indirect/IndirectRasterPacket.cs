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
        private IndirectVertexTextures _textures;
        private Camera _camera;
        private int[] _order;

        internal void Prepare(Camera camera, OpaqueRasterPath path, int layerMask, bool depthPrimed,
            List<GPUBatcherRenderer.IndirectDraw> draws, BufferHandle args, BufferHandle visibility, BufferHandle matrices,
            IndirectVertexTextures textures, int[] order)
        {
            _path = path;
            _layerMask = layerMask;
            _depthPrimed = depthPrimed;
            _draws = draws;
            _args = args;
            _visibility = visibility;
            _matrices = matrices;
            _textures = textures;
            _camera = camera;
            _order = order;
        }

        public void DeclareResources(IRasterRenderGraphBuilder builder)
        {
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
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            const string marker = "FraxinusGPUBatcher.Indirect.Draw";
            cmd.BeginSample(marker);
#endif
            ExecuteDraws(cmd);
#if UNITY_EDITOR || DEVELOPMENT_BUILD
            cmd.EndSample(marker);
#endif
        }

        private void ExecuteDraws(RasterCommandBuffer cmd)
        {
            GraphicsBuffer arguments = _args;
            int count = 0;
            int materialChanges = 0, meshChanges = 0;
            bool color = _path == OpaqueRasterPath.GBuffer || _path == OpaqueRasterPath.Forward;
            Material lastMaterial = null;
            Mesh lastMesh = null;
            for (int i = 0; i < _draws.Count; i++)
            {
                var draw = _draws[_order == null ? i : _order[i]];
                if ((_layerMask & (1 << draw.layer)) == 0) continue;
                int pass = PassIndex(draw.binding, _path, _depthPrimed);
                if (pass < 0) continue;
                cmd.DrawMeshInstancedIndirect(draw.mesh, draw.submesh, draw.material, pass,
                    arguments, draw.argsOffsetBytes, draw.properties);
                if (color)
                {
                    if (count != 0)
                    {
                        if (!ReferenceEquals(lastMaterial, draw.material)) ++materialChanges;
                        if (!ReferenceEquals(lastMesh, draw.mesh)) ++meshChanges;
                    }
                    lastMaterial = draw.material;
                    lastMesh = draw.mesh;
                }
                ++count;
            }
            if (color)
                GPUBatcherRenderer.activeIndirectRenderer?.RecordIndirectSubmission(_camera, count,
                    _path == OpaqueRasterPath.GBuffer ? "Draw GBuffer" : "Draw Objects Pass",
                    materialChanges, meshChanges);
        }

        internal static int PassIndex(IndirectMaterialBinding binding, OpaqueRasterPath path, bool primed) => path switch
        {
            OpaqueRasterPath.GBuffer => primed ? binding.gbufferPrimedPass : binding.gbufferPass,
            OpaqueRasterPath.Forward => primed ? binding.forwardPrimedPass : binding.forwardPass,
            OpaqueRasterPath.DepthOnly => binding.depthPass,
            OpaqueRasterPath.DepthNormals => binding.depthNormalsPass,
            _ => -1
        };
    }
}
#endif
