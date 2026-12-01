#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;

namespace Fraxinus.GPUBatcher.Backends.Indirect
{
    internal sealed class IndirectVertexTextures : IDisposable
    {
        private const GraphicsFormat MatrixFormat = GraphicsFormat.R32G32B32A32_SFloat;
        private const GraphicsFormat VisibilityFormat = GraphicsFormat.R32_UInt;
        private static readonly int MatrixInput = Shader.PropertyToID("_TextureMatrixPool");
        private static readonly int MatrixOutput = Shader.PropertyToID("_TextureMatricesOut");
        private static readonly int VisibilityInput = Shader.PropertyToID("_TextureVisibility");
        private static readonly int VisibilityOutput = Shader.PropertyToID("_TextureVisibilityOut");
        private static readonly int CopyStart = Shader.PropertyToID("_TextureCopyStart");
        private static readonly int CopyCount = Shader.PropertyToID("_TextureCopyCount");
        private static readonly int WidthShift = Shader.PropertyToID("_TextureWidthShift");
        private static ComputeShader s_shader;
        private static int s_matrixKernel, s_visibilityKernel, s_tileKernel;
        private static readonly int DirtyTiles = Shader.PropertyToID("_TextureDirtyTiles");

        internal sealed class MatrixAtlas : IDisposable
        {
            internal readonly Atlas storage = new();
            internal GraphicsBuffer source;
            internal int capacity;
            internal ulong copiedEpoch;
            internal bool valid;
            // Writes accumulate until a graph actually copies them. Tile stamps survive
            // a skipped render and can be compared independently for each queued epoch.
            internal const int TileShift = 7; // One CopyMatrixTiles thread group per tile.
            internal const int TileSize = 1 << TileShift;
            private const int TilesPerDispatch = 256;
            internal ulong[] dirtyEpochs;
            private readonly int[] _dispatchTiles = new int[TilesPerDispatch];
            internal ulong trackedEpoch, fullEpoch;
            internal int lastCopiedSlots, lastCopyDispatches;
            internal bool lastCopyWasFull;

            internal void MarkRange(ulong epoch, int first, int count)
            {
                trackedEpoch = epoch;
                if (dirtyEpochs == null || count == 0) return;
                if (first < 0 || count < 0 || (long)first + count > capacity)
                {
                    fullEpoch = epoch;
                    return;
                }
                int last = (first + count - 1) >> TileShift;
                for (int i = first >> TileShift; i <= last; ++i) dirtyEpochs[i] = epoch;
            }

            internal void MarkAll(ulong epoch) { trackedEpoch = fullEpoch = epoch; }

            internal void RecordMatrixCopies(CommandBuffer cmd, in CopyData pass)
            {
                // Two graphs can request the same epoch before either graph executes.
                if (valid && copiedEpoch == pass.epoch) return;
                int dirty = 0;
                bool full = !valid || copiedEpoch > pass.epoch || fullEpoch > copiedEpoch ||
                    trackedEpoch < pass.epoch || s_tileKernel < 0;
                if (!full)
                {
                    for (int i = 0; i < dirtyEpochs.Length; ++i)
                        if (dirtyEpochs[i] > copiedEpoch) ++dirty;
                    full = dirty == 0 || dirty > dirtyEpochs.Length / 2 || dirty > 8 * TilesPerDispatch;
                }
                int kernel = full ? s_matrixKernel : s_tileKernel;
                cmd.SetComputeBufferParam(s_shader, kernel, MatrixInput, (GraphicsBuffer)pass.input);
                cmd.SetComputeTextureParam(s_shader, kernel, MatrixOutput, (RenderTargetIdentifier)pass.output);
                cmd.SetComputeIntParam(s_shader, CopyStart, 0);
                cmd.SetComputeIntParam(s_shader, CopyCount, pass.count);
                cmd.SetComputeIntParam(s_shader, WidthShift, pass.shift);
                lastCopyWasFull = full;
                lastCopiedSlots = 0;
                lastCopyDispatches = 0;
                if (full)
                {
                    int groups = 1 + (pass.count - 1) / 128;
                    cmd.DispatchCompute(s_shader, kernel, Mathf.Min(groups, 65535), 1 + (groups - 1) / 65535, 1);
                    lastCopiedSlots = pass.count;
                    lastCopyDispatches = 1;
                }
                else
                {
                    int batch = 0;
                    for (int i = 0; i < dirtyEpochs.Length; ++i)
                    {
                        if (dirtyEpochs[i] <= copiedEpoch) continue;
                        _dispatchTiles[batch++] = i;
                        lastCopiedSlots += Mathf.Min(TileSize, pass.count - (i << TileShift));
                        --dirty;
                        if (batch != TilesPerDispatch && dirty != 0) continue;
                        cmd.SetComputeIntParams(s_shader, DirtyTiles, _dispatchTiles);
                        cmd.DispatchCompute(s_shader, kernel, batch, 1, 1);
                        ++lastCopyDispatches;
                        batch = 0;
                    }
                }
                copiedEpoch = pass.epoch;
                valid = true;
            }

            public void Dispose()
            {
                storage.Dispose();
                valid = false;
                source = null;
                dirtyEpochs = null;
            }
        }

        internal sealed class Atlas : IDisposable
        {
            internal RTHandle texture;
            internal int shift;

            internal bool Ensure(long texelCount, GraphicsFormat format, string name)
            {
                if (texelCount < 1 || texelCount > int.MaxValue) throw new ArgumentException("Invalid atlas size.");
                int max = SystemInfo.maxTextureSize;
                int width = 1, shiftNeeded = 0;
                while ((long)width * width < texelCount && width <= max / 2)
                {
                    width *= 2;
                    shiftNeeded++;
                }
                long height = (texelCount + width - 1) / width;
                if (height > max || width > max) throw new ArgumentException($"{name} exceeds the device's {max}-texel texture dimensions.");
                var old = texture?.rt;
                if (old && old.IsCreated() && old.width == width && old.height == (int)height) return false;
                var desc = new RenderTextureDescriptor(width, (int)height, format, 0)
                {
                    dimension = TextureDimension.Tex2D, msaaSamples = 1, volumeDepth = 1,
                    enableRandomWrite = true, useMipMap = false, autoGenerateMips = false, sRGB = false
                };
                var replacement = new RenderTexture(desc)
                {
                    name = name, filterMode = FilterMode.Point, wrapMode = TextureWrapMode.Clamp,
                    hideFlags = HideFlags.HideAndDontSave
                };
                try
                {
                    if (!replacement.Create()) throw new InvalidOperationException($"Could not create {name} ({width} x {height}).");
                    var handle = RTHandles.Alloc(replacement, transferOwnership: true);
                    texture?.Release();
                    texture = handle;
                    shift = shiftNeeded;
                }
                catch
                {
                    CoreUtils.Destroy(replacement);
                    throw;
                }
                return true;
            }

            public void Dispose()
            {
                texture?.Release();
                texture = null;
            }
        }

        private readonly Atlas _visibilityAtlas = new();
        private MatrixAtlas _matrices;
        private int _visibleCapacity;
        private TextureHandle _matrixHandle, _visibilityHandle;
        private bool _visibilityRecorded;

        internal static bool IsSupported(out string reason)
        {
            reason = null;
            if (s_shader) return true;
            if (!SystemInfo.supportsComputeShaders || !SystemInfo.supportsInstancing || !SystemInfo.supportsIndirectArgumentsBuffer ||
                !SupportsTexture(MatrixFormat) || !SupportsVisibilityTexture())
            {
                reason = "Vertex texture draws require indirect arguments, compute and sampleable RGBA32F / R32UInt storage textures.";
                return false;
            }
            var shader = Resources.Load<ComputeShader>("FraxinusGPUBatcher/GPUBatcher_IndirectTextures");
            if (!shader || !shader.HasKernel("CopyMatrixSlots") || !shader.HasKernel("CopyVisibleSlots"))
            {
                reason = "The indirect vertex texture copy kernels could not be loaded.";
                return false;
            }
            s_matrixKernel = shader.FindKernel("CopyMatrixSlots");
            s_visibilityKernel = shader.FindKernel("CopyVisibleSlots");
            s_tileKernel = shader.HasKernel("CopyMatrixTiles") ? shader.FindKernel("CopyMatrixTiles") : -1;
            if (s_tileKernel >= 0 && !shader.IsSupported(s_tileKernel)) s_tileKernel = -1;
            if (!shader.IsSupported(s_matrixKernel) || !shader.IsSupported(s_visibilityKernel))
            {
                reason = "The indirect vertex texture copy kernels are unsupported on this device.";
                return false;
            }
            s_shader = shader;
            return true;
        }

        private static bool SupportsTexture(GraphicsFormat format) => SystemInfo.IsFormatSupported(format, FormatUsage.Sample) &&
            SystemInfo.IsFormatSupported(format, FormatUsage.LoadStore);

        private static bool SupportsVisibilityTexture()
        {
            if (!SystemInfo.IsFormatSupported(VisibilityFormat, FormatUsage.LoadStore)) return false;
            // The vertex shader only fetches integer texels. Vulkan, GLES 3.1 and D3D11
            // support unfiltered R32_UINT reads even when Tuanjie reports Sample=false.
            var api = SystemInfo.graphicsDeviceType;
            return api == GraphicsDeviceType.Direct3D11 || api == GraphicsDeviceType.OpenGLES3 || api == GraphicsDeviceType.Vulkan ||
                SystemInfo.IsFormatSupported(VisibilityFormat, FormatUsage.Sample);
        }

        internal bool Prepare(MatrixAtlas matrices, GraphicsBuffer source, int matrixCapacity, int visibleCapacity, out string reason)
        {
            _matrixHandle = _visibilityHandle = default;
            _visibilityRecorded = false;
            if (!IsSupported(out reason)) return false;
            try
            {
                bool recreated = matrices.storage.Ensure(3L * matrixCapacity, MatrixFormat, "Fraxinus.IndirectMatrixTexels");
                if (recreated || matrices.source != source || matrices.capacity != matrixCapacity)
                {
                    matrices.valid = false;
                    int tiles = 1 + (matrixCapacity - 1) / MatrixAtlas.TileSize;
                    if (matrices.dirtyEpochs == null || matrices.dirtyEpochs.Length != tiles)
                        matrices.dirtyEpochs = new ulong[tiles];
                }
                matrices.source = source;
                matrices.capacity = matrixCapacity;
                _matrices = matrices;
                _visibilityAtlas.Ensure(visibleCapacity, VisibilityFormat, "Fraxinus.IndirectVisibleTexels");
                _visibleCapacity = visibleCapacity;
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException ||
                                         ex is OutOfMemoryException || ex is UnityException)
            {
                reason = "Cannot prepare indirect vertex textures: " + ex.Message;
                return false;
            }
        }

        internal Texture matrixTexture => _matrices.storage.texture.rt;
        internal Texture visibilityTexture => _visibilityAtlas.texture.rt;

        internal void SetDrawProperties(MaterialPropertyBlock block, int visibleBase, bool crossFade, uint renderingLayerMask) =>
            IndirectMaterialBinding.SetTextureDrawProperties(block, _matrices.storage.texture.rt, _matrices.storage.shift,
                _visibilityAtlas.texture.rt, _visibilityAtlas.shift, visibleBase, crossFade, renderingLayerMask);

        internal void InvalidateVisibility() => _visibilityRecorded = false;

        internal int visibilityWidthShift => _visibilityAtlas.shift;
        internal TextureHandle visibilityHandle => _visibilityHandle;
        internal TextureHandle ImportVisibility(RenderGraph graph)
        {
            if (!_visibilityHandle.IsValid())
                _visibilityHandle = graph.ImportTexture(_visibilityAtlas.texture);
            return _visibilityHandle;
        }

        internal void RecordCopy(RenderGraph graph, BufferHandle matrices, BufferHandle visibility, ulong matrixEpoch, bool directVisibility)
        {
            if (!_matrixHandle.IsValid())
            {
                _matrixHandle = graph.ImportTexture(_matrices.storage.texture);
                ImportVisibility(graph);
                if (!_matrices.valid || _matrices.copiedEpoch != matrixEpoch)
                    Record(graph, matrices, _matrixHandle, _matrices.capacity, _matrices.storage.shift, _matrices, matrixEpoch);
            }
            if (directVisibility || _visibilityRecorded) return;
            Record(graph, visibility, _visibilityHandle, _visibleCapacity, _visibilityAtlas.shift, null, 0);
            _visibilityRecorded = true;
        }

        internal sealed class CopyData
        {
            internal BufferHandle input;
            internal TextureHandle output;
            internal int count, shift;
            internal MatrixAtlas matrices;
            internal ulong epoch;
        }

        private static void Record(RenderGraph graph, BufferHandle input, TextureHandle output, int count, int shift,
            MatrixAtlas matrices, ulong epoch)
        {
            string name = matrices != null ? "FraxinusGPUBatcher.CopyMatrixTexture" : "FraxinusGPUBatcher.CopyVisibilityTexture";
            using var builder = graph.AddUnsafePass<CopyData>(name, out var data);
            data.input = input;
            data.output = output;
            data.count = count;
            data.shift = shift;
            data.matrices = matrices;
            data.epoch = epoch;
            builder.UseBuffer(input, AccessFlags.Read);
            builder.UseTexture(output, AccessFlags.Write);
            builder.AllowPassCulling(false);
            builder.SetRenderFunc(static (CopyData pass, UnsafeGraphContext ctx) =>
            {
                var cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                if (pass.matrices != null)
                {
                    pass.matrices.RecordMatrixCopies(cmd, pass);
                    return;
                }
                int kernel = s_visibilityKernel;
                cmd.SetComputeBufferParam(s_shader, kernel, VisibilityInput, (GraphicsBuffer)pass.input);
                ctx.cmd.SetComputeTextureParam(s_shader, kernel, VisibilityOutput, pass.output);
                cmd.SetComputeIntParam(s_shader, CopyStart, 0);
                cmd.SetComputeIntParam(s_shader, CopyCount, pass.count);
                cmd.SetComputeIntParam(s_shader, WidthShift, pass.shift);
                int groups = 1 + (pass.count - 1) / 128;
                cmd.DispatchCompute(s_shader, kernel, Mathf.Min(groups, 65535), 1 + (groups - 1) / 65535, 1);
            });
        }

        internal void DeclareRasterResources(IRasterRenderGraphBuilder builder)
        {
            builder.UseTexture(_matrixHandle, AccessFlags.Read);
            builder.UseTexture(_visibilityHandle, AccessFlags.Read);
        }

        public void Dispose() => _visibilityAtlas.Dispose();
    }
}
#endif
