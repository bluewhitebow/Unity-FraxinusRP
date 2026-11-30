using System.Collections.Generic;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

namespace FraxinusEngine.Rendering.Ultra
{
    public enum OpaqueRasterPath { Forward, GBuffer, DepthOnly, DepthNormals }

    // The packet belongs to a particular camera render and remains valid until graph execution.
    public interface IOpaqueRasterExtension
    {
        void DeclareResources(IRasterRenderGraphBuilder builder);
        void Execute(RasterCommandBuffer cmd);
    }

    public static class OpaqueRasterExtensions
    {
        public delegate IOpaqueRasterExtension PrepareHandler(RenderGraph graph, ContextContainer frame,
            ScriptableRenderPassNode producer, OpaqueRasterPath path, int layerMask, bool depthPrimed);

        private static readonly List<PrepareHandler> s_handlers = new();
        public static event PrepareHandler prepare
        {
            add { if (value != null && !s_handlers.Contains(value)) s_handlers.Add(value); }
            remove { s_handlers.Remove(value); }
        }

        internal static bool hasProviders => s_handlers.Count != 0;

        internal static IOpaqueRasterExtension Prepare(RenderGraph graph, ContextContainer frame,
            ScriptableRenderPassNode producer, OpaqueRasterPath path, int layerMask, bool depthPrimed,
            TextureHandle color, TextureHandle depth)
        {
            if (!hasProviders || producer == null || layerMask == 0) return null;
            var camera = frame.Get<CameraData>();
            var resources = frame.Get<ResourceData>();
            if (camera.isSubContext || camera.isPreviewCamera || camera.renderType != CameraRenderType.Base) return null;
            if (path == OpaqueRasterPath.Forward || path == OpaqueRasterPath.GBuffer)
            {
                if (!RenderGraphUtils.TextureHandlesEqual(color, resources.activeColorTexture) ||
                    !RenderGraphUtils.TextureHandlesEqual(depth, resources.activeDepthTexture)) return null;
            }
            else if (!RenderGraphUtils.TextureHandlesEqual(depth, resources.activeDepthTexture) &&
                     !RenderGraphUtils.TextureHandlesEqual(depth, resources.cameraDepthTexture)) return null;
            layerMask &= camera.camera.cullingMask;
            if (layerMask == 0) return null;

            IOpaqueRasterExtension first = null;
            PacketList other = null;
            for (int i = 0; i < s_handlers.Count; i++)
            {
                var packet = s_handlers[i](graph, frame, producer, path, layerMask, depthPrimed);
                if (packet == null) continue;
                if (first == null) first = packet;
                else
                {
                    other ??= new PacketList(first);
                    other.packets.Add(packet);
                }
            }
            return other ?? first;
        }

        internal static void Declare(IRasterRenderGraphBuilder builder, IOpaqueRasterExtension packet)
        {
            if (packet == null) return;
            packet.DeclareResources(builder);
            // An empty renderer list can still have explicit draws.
            builder.AllowPassCulling(false);
        }

        private sealed class PacketList : IOpaqueRasterExtension
        {
            internal readonly List<IOpaqueRasterExtension> packets = new();
            internal PacketList(IOpaqueRasterExtension first) { packets.Add(first); }
            public void DeclareResources(IRasterRenderGraphBuilder builder)
            {
                foreach (var packet in packets) packet.DeclareResources(builder);
            }
            public void Execute(RasterCommandBuffer cmd)
            {
                foreach (var packet in packets) packet.Execute(cmd);
            }
        }
    }
}
