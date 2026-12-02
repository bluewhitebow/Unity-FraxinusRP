using System;
using System.Collections.Generic;
using UnityEngine;
#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
using Fraxinus.GPUBatcher.Backends.Indirect;
using FraxinusEngine.Rendering.Ultra;
using UnityEngine.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
#endif

namespace Fraxinus.GPUBatcher
{
    public partial class GPUBatcherRenderer
    {
        /// <summary>
        /// Request once before rendering a Game camera (e.g. from Update). Delivers the GPU
        /// instanceCount of each submitted color command for this signature, including zero counts
        /// and separate submesh and LOD commands. An empty array means no matching draws.
        /// A null result means readback failed or the renderer/signature changed. False means
        /// this request was declined. Call on the main thread and keep the camera rendering.
        /// </summary>
        public bool TryRequestIndirectColorInstanceCounts(Camera camera, int signatureIndex, Action<uint[]> completed)
        {
#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
            if (completed == null || !TryQueueColorSample(camera, signatureIndex, false, out var sample)) return false;
            sample.callback = completed;
            return true;
#else
            return false;
#endif
        }

        /// <summary>
        /// For a single logical color draw, query 1–32 physical pool slots after the final camera
        /// cull. Bit i refers to slotIds[i].
        /// A valid empty submission returns zero. Multiple matching logical draws, readback errors
        /// and invalidated registrations return null. Pass the request before the target Game
        /// camera renders and keep the physical slots allocated until completion.
        /// </summary>
        public bool TryRequestIndirectVisibleSlotMask(Camera camera, int signatureIndex, int[] slotIds, Action<uint?> completed)
        {
#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
            if (completed == null || slotIds == null || slotIds.Length < 1 || slotIds.Length > 32) return false;
            foreach (int slot in slotIds) if ((uint)slot > 0x00ffffffu) return false;
            if (!TryQueueColorSample(camera, signatureIndex, true, out var sample)) return false;
            sample.maskCallback = completed;
            sample.slotCount = slotIds.Length;
            sample.slots = new int[32];
            Array.Copy(slotIds, sample.slots, slotIds.Length);
            return true;
#else
            return false;
#endif
        }

#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
        private List<ColorCountRequest> _colorCountRequests;
        private ComputeShader _slotMaskShader;

        private bool TryQueueColorSample(Camera camera, int signatureIndex, bool mask, out ColorCountRequest sample)
        {
            sample = null;
            if (activeIndirectRenderer != this || !camera || camera.cameraType != CameraType.Game ||
                !SystemInfo.supportsAsyncGPUReadback || (uint)signatureIndex >= (uint)_renderSignatures.Count ||
                IsProtoVacant(signatureIndex)) return false;
            _colorCountRequests ??= new List<ColorCountRequest>();
            foreach (var request in _colorCountRequests)
                if (request.camera == camera && request.signature == signatureIndex && (request.slots != null) == mask) return false;
            sample = new ColorCountRequest
            {
                camera = camera, signature = signatureIndex, registered = _renderSignatures[signatureIndex], owner = this
            };
            _colorCountRequests.Add(sample);
            return true;
        }

        private sealed class ColorCountRequest
        {
            internal Camera camera;
            internal int signature;
            internal RenderSignature registered;
            internal GPUBatcherRenderer owner;
            internal Action<uint[]> callback;
            internal Action<uint?> maskCallback;
            internal int[] slots;
            internal int slotCount;
            internal bool recorded;
            internal bool issued;
            internal int[] offsets;
            internal int first;

            internal void Finish(uint[] counts, uint? mask = null)
            {
                var notify = callback;
                var notifyMask = maskCallback;
                if (notify == null && notifyMask == null) return;
                callback = null;
                maskCallback = null;
                owner._colorCountRequests?.Remove(this);
                try { notify?.Invoke(counts); notifyMask?.Invoke(mask); }
                catch (Exception e) { Debug.LogException(e); }
            }

            internal bool SignatureIsCurrent() => camera && (uint)signature < (uint)owner._renderSignatures.Count &&
                !owner.IsProtoVacant(signature) && ReferenceEquals(registered, owner._renderSignatures[signature]);

            internal void OnReadback(AsyncGPUReadbackRequest result)
            {
                if (callback == null && maskCallback == null) return;
                if (result.hasError || !SignatureIsCurrent()) { Finish(null); return; }
                var words = result.GetData<uint>();
                if (maskCallback != null) { Finish(null, words[0]); return; }
                var counts = new uint[offsets.Length];
                for (int i = 0; i < counts.Length; ++i) counts[i] = words[(offsets[i] - first) / sizeof(uint)];
                Finish(counts);
            }
        }

        private sealed class ColorCountPass
        {
            internal BufferHandle args;
            internal ColorCountRequest sample;
            internal int size;
        }

        private sealed class SlotMaskPass
        {
            internal static readonly int SlotIds = Shader.PropertyToID("_QuerySlotIds");
            internal static readonly int SlotCount = Shader.PropertyToID("_QuerySlotCount");
            internal static readonly int Args = Shader.PropertyToID("_QueryArgs");
            internal static readonly int CountOffset = Shader.PropertyToID("_QueryCountOffset");
            internal static readonly int VisibleBase = Shader.PropertyToID("_QueryVisibleBase");
            internal static readonly int Visible = Shader.PropertyToID("_QueryVisible");
            internal static readonly int Atlas = Shader.PropertyToID("_QueryAtlas");
            internal static readonly int WidthShift = Shader.PropertyToID("_QueryWidthShift");
            internal static readonly int Result = Shader.PropertyToID("_QueryResult");
            internal ColorCountRequest sample;
            internal ComputeShader shader;
            internal int kernel, countOffset, visibleBase, widthShift;
            internal BufferHandle args, visible, result;
            internal TextureHandle atlas;

            internal static void Execute(SlotMaskPass pass, UnsafeGraphContext ctx)
            {
                if (pass.sample.maskCallback == null) return;
                var cmd = CommandBufferHelpers.GetNativeCommandBuffer(ctx.cmd);
                var shader = pass.shader;
                cmd.SetComputeBufferParam(shader, pass.kernel, Args, (GraphicsBuffer)pass.args);
                cmd.SetComputeBufferParam(shader, pass.kernel, Result, (GraphicsBuffer)pass.result);
                if (pass.atlas.IsValid())
                {
                    cmd.SetComputeTextureParam(shader, pass.kernel, Atlas, (RenderTargetIdentifier)pass.atlas);
                    cmd.SetComputeIntParam(shader, WidthShift, pass.widthShift);
                }
                else cmd.SetComputeBufferParam(shader, pass.kernel, Visible, (GraphicsBuffer)pass.visible);
                cmd.SetComputeIntParams(shader, SlotIds, pass.sample.slots);
                cmd.SetComputeIntParam(shader, SlotCount, pass.sample.slotCount);
                cmd.SetComputeIntParam(shader, CountOffset, pass.countOffset);
                cmd.SetComputeIntParam(shader, VisibleBase, pass.visibleBase);
                cmd.DispatchCompute(shader, pass.kernel, 1, 1, 1);
                cmd.RequestAsyncReadback((GraphicsBuffer)pass.result, pass.sample.OnReadback);
                pass.sample.issued = true;
            }
        }

        private void RecordVisibleSlotMask(RenderGraph graph, IndirectFrame frame, ColorCountRequest sample,
            OpaqueRasterPath path, int layerMask, bool primed)
        {
            IndirectDraw? logical = null;
            foreach (var draw in frame.draws)
            {
                if (draw.signatureIndex != sample.signature || (layerMask & (1 << draw.layer)) == 0 ||
                    IndirectRasterPacket.PassIndex(draw.binding, path, primed) < 0) continue;
                if (logical.HasValue)
                {
                    sample.recorded = true; // No single visibility list for this signature.
                    return;
                }
                logical = draw;
            }
            if (!logical.HasValue) return;
            sample.recorded = true;
            if (!_slotMaskShader) _slotMaskShader = Resources.Load<ComputeShader>("FraxinusGPUBatcher/GPUBatcher_DebugSlotMask");
            string name = frame.directVisibility
                ? (useRawIndirectArgs ? "SlotMaskAtlasRawArgs" : "SlotMaskAtlas")
                : (useRawIndirectArgs ? "SlotMaskBufferRawArgs" : "SlotMaskBuffer");
            if (!_slotMaskShader || !_slotMaskShader.HasKernel(name)) return;
            int kernel = _slotMaskShader.FindKernel(name);
            if (!_slotMaskShader.IsSupported(kernel)) return;
            // Only a four-byte result crosses the GPU boundary. RenderGraph owns its transient
            // lifetime and orders its reuse after the readback command captured the value.
            var result = graph.CreateBuffer(new BufferDesc(1, sizeof(uint), GraphicsBuffer.Target.Structured)
                { name = "Fraxinus.VisibleSlotMask" });
            using (var builder = graph.AddUnsafePass<SlotMaskPass>("FraxinusGPUBatcher.ReadVisibleSlotMask", out var data))
            {
                data.sample = sample;
                data.shader = _slotMaskShader;
                data.kernel = kernel;
                data.args = frame.args;
                data.countOffset = logical.Value.argsOffsetBytes + sizeof(uint);
                data.visibleBase = logical.Value.visibleBase;
                data.result = result;
                data.atlas = default;
                builder.UseBuffer(frame.args, AccessFlags.Read);
                builder.UseBuffer(result, AccessFlags.WriteAll);
                if (frame.directVisibility)
                {
                    data.atlas = frame.textures.visibilityHandle;
                    data.widthShift = frame.textures.visibilityWidthShift;
                    builder.UseTexture(data.atlas, AccessFlags.Read);
                }
                else
                {
                    data.visible = frame.visibility;
                    builder.UseBuffer(frame.visibility, AccessFlags.Read);
                }
                builder.AllowPassCulling(false);
                builder.SetRenderFunc(static (SlotMaskPass p, UnsafeGraphContext ctx) => SlotMaskPass.Execute(p, ctx));
            }
        }

        // Called after the final cull has been recorded, immediately
        // before the owning opaque pass. Snapshot offsets here: frames/buffers are pooled per view.
        private void RecordIndirectColorCounts(RenderGraph graph, Camera camera, IndirectFrame frame,
            OpaqueRasterPath path, int layerMask, bool primed)
        {
            var draws = frame.draws;
            var args = frame.args;
            foreach (var sample in _colorCountRequests)
            {
                if (sample.recorded || sample.camera != camera || !sample.SignatureIsCurrent()) continue;
                if (sample.slots != null)
                {
                    RecordVisibleSlotMask(graph, frame, sample, path, layerMask, primed);
                    continue;
                }
                var offsets = new List<int>();
                int first = int.MaxValue, last = -1;
                var order = frame.drawOrder.permutation;
                for (int i = 0; i < draws.Count; ++i)
                {
                    var draw = draws[order == null ? i : order[i]];
                    if (draw.signatureIndex != sample.signature || (layerMask & (1 << draw.layer)) == 0 ||
                        IndirectRasterPacket.PassIndex(draw.binding, path, primed) < 0) continue;
                    int offset = draw.argsOffsetBytes + sizeof(uint);
                    offsets.Add(offset);
                    first = Math.Min(first, offset);
                    last = Math.Max(last, offset);
                }
                if (offsets.Count == 0) continue; // Resolved at endCameraRendering.
                sample.first = first;
                sample.offsets = offsets.ToArray();
                using (var builder = graph.AddUnsafePass<ColorCountPass>("FraxinusGPUBatcher.ReadColorInstanceCounts", out var data))
                {
                    data.args = args;
                    data.sample = sample;
                    data.size = last - first + sizeof(uint);
                    builder.UseBuffer(args, AccessFlags.Read);
                    builder.AllowPassCulling(false);
                    builder.SetRenderFunc(static (ColorCountPass pass, UnsafeGraphContext context) =>
                    {
                        if (pass.sample.callback == null) return;
                        var cmd = CommandBufferHelpers.GetNativeCommandBuffer(context.cmd);
                        cmd.RequestAsyncReadback((GraphicsBuffer)pass.args, pass.size, pass.sample.first, pass.sample.OnReadback);
                        pass.sample.issued = true;
                    });
                }
                sample.recorded = true;
            }
        }

        private void FinishUnsubmittedColorCounts(Camera camera)
        {
            // Snapshot before invoking callbacks. A callback may queue the next sample or stop this renderer.
            List<ColorCountRequest> missing = null;
            foreach (var sample in _colorCountRequests)
                if (!sample.issued && (sample.camera == camera || !sample.camera))
                    (missing ??= new List<ColorCountRequest>()).Add(sample);
            if (missing == null) return;
            foreach (var sample in missing)
            {
                bool empty = !sample.recorded && sample.SignatureIsCurrent();
                sample.Finish(empty ? Array.Empty<uint>() : null, empty ? 0u : (uint?)null);
            }
        }

        private void ClearIndirectColorCountRequests()
        {
            var pending = _colorCountRequests;
            _colorCountRequests = null;
            if (pending == null) return;
            foreach (var sample in pending) sample.Finish(null);
        }
#endif
    }
}
