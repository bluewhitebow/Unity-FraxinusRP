using System;
using System.Collections.Generic;
using Unity.Mathematics;
using UnityEngine;
#if UNITY_6000_4_OR_NEWER
using ViewID = UnityEngine.EntityId;
#else
using ViewID = System.Int32;
#endif

namespace Fraxinus.GPUBatcher
{
    public partial class GPUBatcherRenderer
    {
        private int[] _uniformPagePrototypeBounds;
        private const int UniformLodCount = 8;
        private int[] _uniformPageLodExclusions;
        private Dictionary<int, UniformLodChunk> _uniformLodChunks;

        private struct UniformLodChunk
        {
            public int prototype;
            public float2 scaleRange;
        }

        private void ForgetUniformLodSlot(int slot)
        {
            if (_uniformLodChunks?.Count > 0)
                _uniformLodChunks.Remove(_poolToChunk[slot / k_poolSize]);
        }

        // Certify only whole chunks of a single hard-LOD signature with a centered
        // mesh. In that case the GPU culling center is exactly the instance position.
        private bool CanCertifyUniformLod(int p)
        {
            if (!usesIndirectBackend || !_usesUniformPages || (uint)p >= (uint)_renderSignatures.Count) return false;
            var proto = _renderSignatures[p];
            if (proto == null || proto.lodCount < 2 || proto.fadeMode != LODFadeMode.None || !proto.mesh) return false;
            if (_gpuSignatureScratch.IsCreated && (uint)p < (uint)_gpuSignatureScratch.Length &&
                math.any(_gpuSignatureScratch[p].boundsCenter != 0f)) return false;
            foreach (var mesh in proto.asset.lodMeshes)
                if (mesh && math.any((float3)mesh.bounds.center != 0f)) return false;
            return true;
        }

        private static bool IncludeUniformLodInstance(ref UniformLodChunk cert, in InstanceData item,
            float3 min, float3 max)
        {
            float3 position = item.position;
            float scale = math.cmax(math.abs(item.scale));
            if (item.signatureIndex != cert.prototype || !math.all(math.isfinite(item.scale)) ||
                !math.all(math.isfinite(item.rotation.value)) || !math.all(position >= min & position <= max) ||
                !(scale > 0f)) return false;
            cert.scaleRange = new float2(math.min(cert.scaleRange.x, scale), math.max(cert.scaleRange.y, scale));
            return true;
        }

        private void ExcludeUniformLods(CameraCullingContext camera, Bounds bounds, int count, UniformLodChunk cert)
        {
            if (!_gpuSignatureScratch.IsCreated || (uint)cert.prototype >= (uint)_gpuSignatureScratch.Length) return;
            var sig = _gpuSignatureScratch[cert.prototype];
            int lods = (int)(sig.flags0 & 7u) + 1;
            var fadeWidths = new uint4(sig.lodFadeWidths01, sig.lodFadeWidths23, sig.lodFadeWidths45, sig.lodFadeWidths67);
            int last = lods - 1;
            // With crossfade disabled only the last width matters: the shader may keep the last LOD
            // alive below its screen threshold, even when it writes no fade to the vertex input.
            if (lods < 2 || (sig.flags0 & 24u) != 0 || math.any(sig.boundsCenter != 0f) ||
                ((fadeWidths[last >> 1] >> ((last & 1) * 16)) & 0xffffu) != 0)
                return;
            float size = math.f16tof32(sig.boundsRadiusLodSize >> 16);
            float2 ratio = cert.scaleRange * size * camera.screenRatioScale;
            if (!camera.isOrthographic)
            {
                float3 eye = camera.cameraPosition, min = bounds.min, max = bounds.max;
                float nearest = math.distance(eye, math.clamp(eye, min, max));
                float farthest = math.length(math.max(math.abs(eye - min), math.abs(eye - max)));
                // GPU has a distinct ratio at distSq == 0. Leave camera-containing chunks conservative.
                if (!(nearest > 1e-6f)) return;
                ratio /= new float2(farthest, nearest);
            }
            if (!(ratio.x > 0f) || !math.all(math.isfinite(ratio))) return;
            // Widen the interval for shader rsqrt and floating-point operation order.
            ratio = new float2(ratio.x * .999f - .00001f, ratio.y * 1.001f + .00001f);
            float previous = float.PositiveInfinity;
            var pairs = new uint4(sig.lodScreenSizes01, sig.lodScreenSizes23, sig.lodScreenSizes45, sig.lodScreenSizes67);
            for (int level = 0; level < lods; ++level)
            {
                float threshold = math.f16tof32((pairs[level >> 1] >> ((level & 1) * 16)) & 0xffffu);
                if (!math.isfinite(threshold)) return;
                // GPU checks the last LOD's threshold before testing the preceding LODs.
                // Failing any preceding threshold is required to reach a coarser LOD.
                if (ratio.y < threshold || ratio.x > previous)
                    _uniformPageLodExclusions[cert.prototype * UniformLodCount + level] += count;
                previous = math.min(previous, threshold);
            }
        }

        // Borrowed until the next view is captured. Both GPU culling phases can only
        // remove instances from the CPU candidate list for this camera.
        private int[] GetUniformPagePrototypeBounds(ViewID cameraId, CullingBufferSet view)
        {
            if (!_deferredContexts.TryGetValue(cameraId, out var camera) || camera.splits.Count != 1 ||
                !_chunkProtoBreakdown.IsCreated || !_chunks.IsCreated ||
                _protoBreakdownStride <= 0 || _protoBreakdownStride != _renderSignatures.Count)
                return null;

            var split = camera.splits[0];
            if (split.viewSet != view || !split.chunkCullJobScheduled || !view.cpuVisibleChunkIds.IsCreated ||
                !split.visibilitySlot.visibleCount.IsCreated) return null;

            // Reuse the same CompactVisibleChunksJob consumed by ExecuteDeferredCulling.
            // Keep the scheduled flag set so that the normal GPU path uses this list.
            split.chunkCullJobHandle.Complete();
            int count = split.visibilitySlot.visibleCount[0];
            bool hasLodChunks = _uniformLodChunks?.Count > 0;
            if (count < 0 || count > _allocatedCount || count > view.cpuVisibleChunkIds.Length ||
                (count == _allocatedCount && !hasLodChunks)) return null;

            int stride = _protoBreakdownStride;
            if (_uniformPagePrototypeBounds == null || _uniformPagePrototypeBounds.Length < stride)
                _uniformPagePrototypeBounds = new int[stride];
            else
                Array.Clear(_uniformPagePrototypeBounds, 0, stride);
            if (hasLodChunks)
            {
                int entries = checked(stride * UniformLodCount);
                if (_uniformPageLodExclusions == null || _uniformPageLodExclusions.Length < entries)
                    _uniformPageLodExclusions = new int[entries];
                else
                    Array.Clear(_uniformPageLodExclusions, 0, entries);
            }

            int rows = _chunkProtoBreakdown.Length / stride;
            for (int i = 0; i < count; ++i)
            {
                int chunk = view.cpuVisibleChunkIds[i];
                if ((uint)chunk >= (uint)rows || (uint)chunk >= (uint)_chunks.Length) return null;
                int row = chunk * stride;
                int remaining = _chunks[chunk].instanceCount;
                for (int prototype = 0; prototype < stride; ++prototype)
                {
                    int instances = _chunkProtoBreakdown[row + prototype];
                    if ((uint)instances > (uint)remaining) return null;
                    remaining -= instances;
                    _uniformPagePrototypeBounds[prototype] += instances;
                }
                // A partial histogram (e.g. an unresolved signature) cannot certify
                // the upper bound. Use the original global capacities for this view.
                if (remaining != 0) return null;
                if (hasLodChunks && _uniformLodChunks.TryGetValue(chunk, out var cert) &&
                    (uint)cert.prototype < (uint)stride)
                    ExcludeUniformLods(camera, _chunks[chunk].bounds, _chunkProtoBreakdown[row + cert.prototype], cert);
            }
            return _uniformPagePrototypeBounds;
        }

        private int GetUniformLodBound(int[] totals, int prototype, int lod)
            => totals[prototype] - (_uniformLodChunks?.Count > 0 && (uint)lod < UniformLodCount
                ? _uniformPageLodExclusions[prototype * UniformLodCount + lod] : 0);
    }
}
