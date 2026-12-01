#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using Draw = Fraxinus.GPUBatcher.GPUBatcherRenderer.IndirectDraw;

namespace Fraxinus.GPUBatcher.Backends.Indirect
{
    // One instance per culling buffer set. A compute dispatch expands compact visibility
    // into fixed UBO ranges and counts for indexed indirect draws entirely on the GPU.
    internal sealed class IndirectUniformPages : IDisposable
    {
        // Keep the whole-buffer scratch copy bounded across both UBO page sizes.
        private const int MaxBankBytes = 3 * 1024 * 1024;
        private const int MaxBanks = 256;
        private const long MaxPackedBytes = 128L * 1024 * 1024;
        private const int MaxDraws = 65536;
        private const int ShrinkDelay = 45;

        private static readonly int Descriptors = Shader.PropertyToID("_PageDescriptors");
        private static readonly int SourceArgs = Shader.PropertyToID("_PageSourceArgs");
        private static readonly int DrawArgs = Shader.PropertyToID("_PageDrawArgs");
        private static readonly int Visible = Shader.PropertyToID("_PageVisibility");
        private static readonly int MatrixPool = Shader.PropertyToID("_PageMatrixPool");
        private static readonly int PackedData = Shader.PropertyToID("_PagePackedData");
        private static readonly int DescriptorBase = Shader.PropertyToID("_PageDescriptorBase");
        private static readonly int PageCount = Shader.PropertyToID("_PageCount");
        private static readonly int InstancesPerPage = Shader.PropertyToID("_PageInstancesPerPage");
        private static ComputeShader s_shader;

        internal List<Draw> draws { get; } = new();
        internal GraphicsBuffer pageArgsBuffer { get; private set; }
        internal BufferHandle args { get; private set; }
        internal int layoutRevision { get; private set; }

        private readonly List<Draw> _previous = new();
        private readonly List<int> _reservedPages = new();
        private readonly List<int> _activePages = new();
        private readonly List<Draw> _boundDraws = new();
        private readonly List<Bank> _banks = new();
        private readonly Dictionary<int, Bucket> _buckets = new();
        private readonly List<Entry> _entries = new();
        private readonly List<uint4> _descriptors = new();
        private readonly List<MaterialPropertyBlock> _blocks = new();
        private GraphicsBuffer _descriptorBuffer, _scratch;
        private BufferHandle _descriptorHandle, _scratchHandle;
        private int _bankCount, _pagesPerBank, _stride, _kernel, _pageSize;
        private bool _layoutValid, _gathered;
        private int _underusedCaptures;
        private SphericalHarmonicsL2 _lastAmbient;

        private struct Bucket
        {
            public int first, count;
        }
        private struct Entry
        {
            public int draw, page, physical;
            public bool argsOnly;
        }
        private sealed class Bank
        {
            internal GraphicsBuffer buffer;
            internal BufferHandle handle;
            internal int first, count;
            internal bool active => count != 0;
        }
        private sealed class GatherPass
        {
            internal ComputeShader shader;
            internal int kernel, first, count, pageSize;
            internal BufferHandle descriptors, sourceArgs, outputArgs, visible, matrices, scratch;
        }
        private sealed class CopyPass
        {
            internal BufferHandle source, destination;
        }

        internal static bool IsSupported(out string reason)
        {
            reason = null;
            if (!SystemInfo.supportsComputeShaders || !SystemInfo.supportsInstancing || !SystemInfo.supportsIndirectArgumentsBuffer ||
                !SystemInfo.supportsSetConstantBuffer || SystemInfo.maxConstantBufferSize < IndirectMaterialBinding.UniformPageByteSize)
            {
                reason = "Indirect uniform pages require compute, indexed indirect draws and a constant buffer large enough for the selected page.";
                return false;
            }
            if (!s_shader) s_shader = Resources.Load<ComputeShader>("FraxinusGPUBatcher/GPUBatcher_IndirectPages");
            string name = GPUBatcherRenderer.useRawIndirectArgs ? "GatherPagesRawArgs" : "GatherPages";
            if (!s_shader || !s_shader.HasKernel(name) || !s_shader.IsSupported(s_shader.FindKernel(name)))
            {
                reason = "The uniform page gather compute kernel is unavailable on this device.";
                return false;
            }
            return true;
        }

        internal bool Prepare(List<Draw> source, out string reason)
        {
            reason = null;
            _gathered = false;
            args = _descriptorHandle = _scratchHandle = default;
            for (int b = 0; b < _bankCount; b++) _banks[b].handle = default;
            int pageSize = IndirectMaterialBinding.UniformPageInstanceCount;
            bool sameSources = _layoutValid && _pageSize == pageSize && SourcesMatch(source);
            bool fits = sameSources && FitsReservations(source);
            if (fits && _underusedCaptures < ShrinkDelay)
            {
                var ambient = RenderSettings.ambientProbe;
                bool rebind = !_lastAmbient.Equals(ambient);
                if (rebind) BindPages(source);
                SelectActivePages(source, rebind);
                return true;
            }
            _layoutValid = false;
            _pageSize = pageSize;
            if (!IsSupported(out reason)) return false;
            bool grow = sameSources && !fits;
            SetReservations(source, grow);
            if (!BuildLayout(source, out reason))
            {
                if (!grow) return false;
                // Headroom is optional. A view which fits the exact budget must still render.
                SetReservations(source, false);
                if (!BuildLayout(source, out reason)) return false;
            }
            try
            {
                if (_entries.Count > 0)
                {
                    AllocateStorage();
                    _descriptorBuffer.SetData(_descriptors, 0, 0, _descriptors.Count);
                }
                BindPages(source);
                SelectActivePages(source, true);
                _previous.Clear();
                _previous.AddRange(source);
                _kernel = s_shader.FindKernel(GPUBatcherRenderer.useRawIndirectArgs ? "GatherPagesRawArgs" : "GatherPages");
                _layoutValid = true;
                _underusedCaptures = 0;
                ++layoutRevision;
                return true;
            }
            catch (Exception ex) when (ex is ArgumentException || ex is InvalidOperationException ||
                                        ex is UnityException || ex is OutOfMemoryException)
            {
                Dispose();
                reason = "Unable to allocate the indirect uniform pages: " + ex.Message;
                return false;
            }
        }

        private int Pages(int count) => count <= 0 ? 0 : 1 + (count - 1) / _pageSize;

        private bool SourcesMatch(List<Draw> source)
        {
            if (source.Count != _previous.Count) return false;
            for (int i = 0; i < source.Count; i++)
            {
                var a = source[i];
                var b = _previous[i];
                if (a.mesh != b.mesh || a.binding != b.binding || a.submesh != b.submesh || a.layer != b.layer ||
                    a.argsOffsetBytes != b.argsOffsetBytes || a.visibleBase != b.visibleBase ||
                    a.crossFade != b.crossFade ||
                    a.renderingLayerMask != b.renderingLayerMask) return false;
            }
            return true;
        }

        private bool FitsReservations(List<Draw> source)
        {
            int required = 0;
            for (int i = 0; i < source.Count; ++i)
            {
                int pages = Pages(source[i].visibleCapacity);
                if (pages > _reservedPages[i]) return false;
                required += pages;
            }

            // Empty reserved commands get a zero GPU instance count. Reclaim them
            // after the camera has stayed in a substantially smaller view for a while.
            _underusedCaptures = required * 4 < _entries.Count * 3 ? _underusedCaptures + 1 : 0;
            return true;
        }

        private void SetReservations(List<Draw> source, bool grow)
        {
            if (!grow) _reservedPages.Clear();
            for (int i = 0; i < source.Count; ++i)
            {
                int required = Pages(source[i].visibleCapacity);
                if (!grow) _reservedPages.Add(required);
                else if (required > _reservedPages[i])
                {
                    int spare = required < 4 ? 0 : Mathf.Clamp(required / 8, 1, 8);
                    _reservedPages[i] = required + spare;
                }
            }
        }

        private bool BuildLayout(List<Draw> source, out string reason)
        {
            reason = null;
            _entries.Clear();
            _descriptors.Clear();
            draws.Clear();
            _buckets.Clear();
            int alignment = Mathf.Max(1, SystemInfo.constantBufferOffsetAlignment);
            _stride = checked((IndirectMaterialBinding.UniformPageByteSize + alignment - 1) / alignment * alignment);
            int pages = 0;
            for (int i = 0; i < source.Count; ++i)
            {
                var draw = source[i];
                int count = _reservedPages[i];
                if (count == 0) continue;
                bool shared = _buckets.TryGetValue(draw.visibleBase, out var bucket);
                if ((long)_entries.Count + count > MaxDraws ||
                    (!shared && ((long)pages + count) * _stride > MaxPackedBytes))
                {
                    reason = "Uniform page layout exceeds the per-view memory or draw limit.";
                    return false;
                }
                if (!shared)
                {
                    bucket = new Bucket { first = pages, count = count };
                    _buckets.Add(draw.visibleBase, bucket);
                    pages += count;
                }
                if (bucket.count != count)
                {
                    reason = "Draws sharing an instance visibility list disagree on its capacity.";
                    return false;
                }
                for (int j = 0; j < count; ++j)
                    _entries.Add(new Entry { draw = i, page = j, physical = bucket.first + j, argsOnly = shared });
            }
            // CopyBuffer copies the entire scratch buffer and requires equal sizes.
            // Balance pages across the minimum number of banks so the last bank
            // does not cost another full MaxBankBytes on every gather.
            int bankLimit = SystemInfo.constantBufferOffsetAlignment == 0 ? 1 : Mathf.Max(1, MaxBankBytes / _stride);
            int banks = (pages + bankLimit - 1) / bankLimit;
            _pagesPerBank = banks == 0 ? 1 : (pages + banks - 1) / banks;
            // Keep small reservation changes from repeatedly resizing the scratch and all banks.
            if (_pagesPerBank > 4)
                _pagesPerBank = Mathf.Min(bankLimit, (_pagesPerBank + 3) / 4 * 4);
            if (banks > MaxBanks || (long)banks * _pagesPerBank * _stride > MaxPackedBytes)
            {
                reason = "The device needs more independently bindable uniform banks than the per-view budget supports.";
                return false;
            }
            while (_banks.Count < banks) _banks.Add(new Bank());
            _bankCount = banks;

            // Group descriptors by scratch-bank lifetime; each material/submesh keeps
            // its own index parameters but reads exactly the same physical page records.
            _entries.Sort(CompareEntries);
            for (int i = 0; i < _entries.Count; ++i)
            {
                var entry = _entries[i];
                var draw = source[entry.draw];
                uint offset = (uint)((entry.physical % _pagesPerBank) * _stride);
                _descriptors.Add(new uint4((uint)draw.argsOffsetBytes, (uint)draw.visibleBase, (uint)entry.page,
                    entry.argsOnly ? offset | 0x80000000u : offset));
            }
            return true;
        }

        private static int CompareEntries(Entry a, Entry b)
        {
            int order = a.physical.CompareTo(b.physical);
            return order != 0 ? order : a.draw.CompareTo(b.draw);
        }

        private void AllocateStorage()
        {
            int words = checked(_stride * _pagesPerBank / sizeof(uint));
            if (_scratch == null || _scratch.count != words)
            {
                _scratch?.Dispose();
                _scratch = new GraphicsBuffer(GraphicsBuffer.Target.Raw | GraphicsBuffer.Target.CopySource, words, sizeof(uint))
                    { name = "Fraxinus.UniformPageScratch" };
            }
            for (int b = 0; b < _banks.Count; b++)
            {
                var bank = _banks[b];
                if (bank.buffer != null && (b >= _bankCount || bank.buffer.count != words))
                {
                    bank.buffer.Dispose();
                    bank.buffer = null;
                }
                if (b < _bankCount && bank.buffer == null)
                    bank.buffer = new GraphicsBuffer(GraphicsBuffer.Target.Constant | GraphicsBuffer.Target.CopyDestination, words, sizeof(uint))
                        { name = "Fraxinus.UniformPageBank" };
            }
            if (_descriptorBuffer != null && _descriptorBuffer.count >= _entries.Count) return;
            int capacity = Mathf.NextPowerOfTwo(_entries.Count);
            _descriptorBuffer?.Dispose();
            pageArgsBuffer?.Dispose();
            _descriptorBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, capacity, 16) { name = "Fraxinus.UniformPageDescriptors" };
            var target = GPUBatcherRenderer.useRawIndirectArgs ? GraphicsBuffer.Target.Raw : GraphicsBuffer.Target.Structured;
            pageArgsBuffer = new GraphicsBuffer(target | GraphicsBuffer.Target.IndirectArguments, capacity * 5, sizeof(uint))
                { name = "Fraxinus.UniformPageDrawArgs" };
        }

        private void BindPages(List<Draw> source)
        {
            _boundDraws.Clear();
            // Entries with the same physical index, fade flag and rendering layer can
            // share an MPB as well as their constants. The baked buffers stay immutable
            // to the renderer while the graph is executing.
            int lastPhysical = -1, blocksUsed = 0;
            uint lastMask = 0;
            bool lastFade = false;
            MaterialPropertyBlock block = null;
            for (int i = 0; i < _entries.Count; ++i)
            {
                var entry = _entries[i];
                var draw = source[entry.draw];
                if (entry.physical != lastPhysical || draw.renderingLayerMask != lastMask || draw.crossFade != lastFade)
                {
                    if (blocksUsed == _blocks.Count) _blocks.Add(new MaterialPropertyBlock());
                    block = _blocks[blocksUsed++];
                    IndirectMaterialBinding.SetPageDrawProperties(block, _banks[entry.physical / _pagesPerBank].buffer,
                        (entry.physical % _pagesPerBank) * _stride, draw.crossFade, draw.renderingLayerMask);
                    lastPhysical = entry.physical;
                    lastMask = draw.renderingLayerMask;
                    lastFade = draw.crossFade;
                }
                draw.properties = block;
                draw.argsOffsetBytes = i * 5 * sizeof(uint);
                _boundDraws.Add(draw);
            }
            _lastAmbient = RenderSettings.ambientProbe;
        }

        // Storage reservations include growth headroom. Only submit pages that can contain
        // an instance in this view. Argument offsets continue to address the persistent layout.
        private void SelectActivePages(List<Draw> source, bool changed)
        {
            if (_activePages.Count != source.Count)
            {
                _activePages.Clear();
                for (int i = 0; i < source.Count; ++i) _activePages.Add(0);
                changed = true;
            }
            for (int i = 0; i < source.Count; ++i)
            {
                int needed = Pages(source[i].visibleCapacity);
                changed |= needed != _activePages[i];
                _activePages[i] = needed;
            }
            if (!changed) return;
            draws.Clear();
            for (int b = 0; b < _bankCount; ++b) _banks[b].count = 0;
            int firstAtPhysicalPage = 0;
            for (int i = 0; i < _entries.Count; ++i)
            {
                var entry = _entries[i];
                if (i == 0 || _entries[i - 1].physical != entry.physical) firstAtPhysicalPage = i;
                if (entry.page >= _activePages[entry.draw]) continue;
                draws.Add(_boundDraws[i]);
                // Trim unused descriptors at both bank edges. Include the matrix writer
                // at the start of a shared physical page even if only its submesh args are requested.
                var bank = _banks[entry.physical / _pagesPerBank];
                if (!bank.active) bank.first = firstAtPhysicalPage;
                bank.count = i - bank.first + 1;
            }
        }

        internal void InvalidateGather() => _gathered = false;

        internal void RecordGather(RenderGraph graph, BufferHandle sourceArgs, BufferHandle visibility,
            BufferHandle matrices)
        {
            if (_gathered || !_layoutValid || _bankCount == 0) return;
            if (!args.IsValid())
            {
                args = graph.ImportBuffer(pageArgsBuffer);
                _descriptorHandle = graph.ImportBuffer(_descriptorBuffer);
                _scratchHandle = graph.ImportBuffer(_scratch);
                for (int b = 0; b < _bankCount; ++b)
                    if (_banks[b].active) _banks[b].handle = graph.ImportBuffer(_banks[b].buffer);
            }
            for (int b = 0; b < _bankCount; ++b)
            {
                var bank = _banks[b];
                if (!bank.active) continue;
                using (var builder = graph.AddUnsafePass<GatherPass>("FraxinusGPUBatcher.GatherUniformPages", out var data))
                {
                    data.kernel = _kernel;
                    data.shader = s_shader;
                    data.first = bank.first;
                    data.count = bank.count;
                    data.pageSize = _pageSize;
                    data.descriptors = _descriptorHandle;
                    data.sourceArgs = sourceArgs;
                    data.outputArgs = args;
                    data.visible = visibility;
                    data.matrices = matrices;
                    data.scratch = _scratchHandle;
                    builder.UseBuffer(_descriptorHandle, AccessFlags.Read);
                    builder.UseBuffer(sourceArgs, AccessFlags.Read);
                    builder.UseBuffer(visibility, AccessFlags.Read);
                    builder.UseBuffer(matrices, AccessFlags.Read);
                    builder.UseBuffer(_scratchHandle, AccessFlags.Write);
                    builder.UseBuffer(args, AccessFlags.ReadWrite);
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc(static (GatherPass p, UnsafeGraphContext ctx) =>
                    {
                        var cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                        cmd.SetComputeBufferParam(p.shader, p.kernel, Descriptors, (GraphicsBuffer)p.descriptors);
                        cmd.SetComputeBufferParam(p.shader, p.kernel, SourceArgs, (GraphicsBuffer)p.sourceArgs);
                        cmd.SetComputeBufferParam(p.shader, p.kernel, DrawArgs, (GraphicsBuffer)p.outputArgs);
                        cmd.SetComputeBufferParam(p.shader, p.kernel, Visible, (GraphicsBuffer)p.visible);
                        cmd.SetComputeBufferParam(p.shader, p.kernel, MatrixPool, (GraphicsBuffer)p.matrices);
                        cmd.SetComputeBufferParam(p.shader, p.kernel, PackedData, (GraphicsBuffer)p.scratch);
                        cmd.SetComputeIntParam(p.shader, DescriptorBase, p.first);
                        cmd.SetComputeIntParam(p.shader, PageCount, p.count);
                        cmd.SetComputeIntParam(p.shader, InstancesPerPage, p.pageSize);
                        cmd.DispatchCompute(p.shader, p.kernel, Mathf.Min(p.count, 65535), (p.count + 65534) / 65535, 1);
                    });
                }
                using (var builder = graph.AddUnsafePass<CopyPass>("FraxinusGPUBatcher.CopyUniformPages", out var data))
                {
                    data.source = _scratchHandle;
                    data.destination = bank.handle;
                    builder.UseBuffer(_scratchHandle, AccessFlags.Read);
                    builder.UseBuffer(bank.handle, AccessFlags.WriteAll);
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc(static (CopyPass p, UnsafeGraphContext ctx) =>
                        CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd).CopyBuffer((GraphicsBuffer)p.source, (GraphicsBuffer)p.destination));
                }
            }
            _gathered = true;
        }

        internal void DeclareRasterResources(IRasterRenderGraphBuilder builder)
        {
            builder.UseBuffer(args, AccessFlags.Read);
            for (int b = 0; b < _bankCount; ++b)
                if (_banks[b].active) builder.UseBuffer(_banks[b].handle, AccessFlags.Read);
        }

        public void Dispose()
        {
            _layoutValid = _gathered = false;
            _scratch?.Dispose();
            _scratch = null;
            _descriptorBuffer?.Dispose();
            _descriptorBuffer = null;
            pageArgsBuffer?.Dispose();
            pageArgsBuffer = null;
            foreach (var bank in _banks) bank.buffer?.Dispose();
            _banks.Clear();
            _bankCount = 0;
            _blocks.Clear();
            draws.Clear();
            _previous.Clear();
            _reservedPages.Clear();
            _activePages.Clear();
            _boundDraws.Clear();
            _entries.Clear();
            _descriptors.Clear();
            _buckets.Clear();
        }
    }
}
#endif
