using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Unity.Burst;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Fraxinus.GPUBatcher.Rendering;
using BatchDrawCommandIndirect = Fraxinus.GPUBatcher.Rendering.BatchDrawCommandIndirect;
#if DEBUG
using Unity.Profiling;
#endif

#if UNITY_6000_4_OR_NEWER
using ViewID = UnityEngine.EntityId;
#else
using ViewID = System.Int32;
#endif

namespace Fraxinus.GPUBatcher
{
    /// <summary>
    /// GPU culling, occlusion, BRG OnPerformCulling callback, and draw command emission.
    /// </summary>
    public partial class GPUBatcherRenderer
    {
        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private struct ChunkCullJob : IJobParallelFor
        {
            [ReadOnly, NativeDisableContainerSafetyRestriction]
            public NativeArray<int> activeChunks;

            [ReadOnly, NativeDisableContainerSafetyRestriction]
            public NativeArray<bool> chunkEnabled;

            [ReadOnly, NativeDisableContainerSafetyRestriction]
            public NativeArray<ChunkData> chunks;

            [ReadOnly, NativeDisableContainerSafetyRestriction]
            public NativeArray<uint> chunkLayerMask;

            [WriteOnly, NativeDisableContainerSafetyRestriction]
            public NativeArray<bool> cullResults; // parallel to activeChunks: true = visible

            // frustum culling
            public float4 plane0, plane1, plane2, plane3, plane4, plane5;

            // distance culling
            public float3 cameraPosition;

            // layer mask culling
            public uint cullingLayerMask;

            public void Execute(int i)
            {
                int chunkId = activeChunks[i];

                if (!chunkEnabled[chunkId] || chunks[chunkId].poolCount == 0
                    || (chunkLayerMask[chunkId] & cullingLayerMask) == 0)
                {
                    cullResults[i] = false;
                    return;
                }

                var chunk = chunks[chunkId];
                var bounds = chunk.bounds;
                float3 center = bounds.center;
                float3 extents = bounds.extents;
                float3 aabbMin = center - extents;
                float3 aabbMax = center + extents;

                // distance cull (closest point on AABB to camera)
                if (chunk.cullDistanceSq > 0)
                {
                    float3 closest = math.clamp(cameraPosition, aabbMin, aabbMax);
                    float3 delta = closest - cameraPosition;
                    if (math.dot(delta, delta) > chunk.cullDistanceSq)
                    {
                        cullResults[i] = false;
                        return;
                    }
                }

                // frustum cull (6-plane AABB test)
                cullResults[i] = AABBInFrustum(aabbMin, aabbMax);
            }

            private bool AABBInFrustum(float3 aabbMin, float3 aabbMax)
            {
                if (!PlaneTest(plane0, aabbMin, aabbMax)) return false;
                if (!PlaneTest(plane1, aabbMin, aabbMax)) return false;
                if (!PlaneTest(plane2, aabbMin, aabbMax)) return false;
                if (!PlaneTest(plane3, aabbMin, aabbMax)) return false;
                if (!PlaneTest(plane4, aabbMin, aabbMax)) return false;
                if (!PlaneTest(plane5, aabbMin, aabbMax)) return false;
                return true;
            }

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private static bool PlaneTest(float4 plane, float3 aabbMin, float3 aabbMax)
            {
                // p-vertex: corner most in direction of plane normal
                float3 p;
                p.x = plane.x >= 0 ? aabbMax.x : aabbMin.x;
                p.y = plane.y >= 0 ? aabbMax.y : aabbMin.y;
                p.z = plane.z >= 0 ? aabbMax.z : aabbMin.z;
                return math.dot(plane.xyz, p) + plane.w >= 0;
            }
        }

        // chains after ChunkCullJob: builds compacted visible chunk list from cull results
        [BurstCompile(OptimizeFor = OptimizeFor.Performance)]
        private struct CompactVisibleChunksJob : IJob
        {
            [ReadOnly, NativeDisableContainerSafetyRestriction]
            public NativeArray<bool> cullResults;

            [ReadOnly, NativeDisableContainerSafetyRestriction]
            public NativeArray<int> activeChunks;

            public int activeChunkCount;

            [WriteOnly, NativeDisableContainerSafetyRestriction]
            public NativeArray<int> visibleChunkIds;

            [WriteOnly, NativeDisableContainerSafetyRestriction]
            public NativeArray<int> visibleCount; // length-1 output

            public void Execute()
            {
                int count = 0;
                for (int a = 0; a < activeChunkCount; a++)
                {
                    if (cullResults[a])
                        visibleChunkIds[count++] = activeChunks[a];
                }
                visibleCount[0] = count;
            }
        }

        #region Per-View Culling Buffers

        /// <summary>
        /// Per-view output buffer set for camera or shadow rendering.
        /// Each OnPerformCulling call acquires one from the pool.
        /// </summary>
        internal sealed class CullingBufferSet : System.IDisposable
        {
            public GraphicsBuffer drawBucketBuffer;
            public GraphicsBuffer visibilityBuffer;
            public GraphicsBuffer indirectArgsBuffer;
            public GraphicsBuffer visibleChunksBuffer;
            public GraphicsBuffer visibleChunkCountBuffer;
            public NativeArray<int> cpuVisibleChunkIds; // survives until cmd executes
            // Renderer-owned scratch; native submission copies it into engine-owned allocations.
            public NativeArray<BatchDrawCommandIndirect> cpuDrawCommands;
            public NativeArray<BatchDrawRange> cpuDrawRanges;
            public int generation;  // matches _bufferPoolGeneration when valid

            public void Dispose()
            {
                drawBucketBuffer?.Dispose();
                visibilityBuffer?.Dispose();
                indirectArgsBuffer?.Dispose();
                visibleChunksBuffer?.Dispose();
                visibleChunkCountBuffer?.Dispose();
                cpuVisibleChunkIds.DisposeIfCreated();
                cpuDrawCommands.DisposeIfCreated();
                cpuDrawRanges.DisposeIfCreated();
            }
        }

        /// <summary>
        /// Per-view animated crossfade state. Each camera needs its own fade buffer
        /// so LOD transitions are correct for that view's distance.
        /// </summary>
        private sealed class ViewFadeState : System.IDisposable
        {
            public GraphicsBuffer fadeStateBuffer;
            public uint lastSeenFrame;
            public uint lastFadeUpdateFrame;
            public bool snapRequested;  // set true to snap on next cull, auto-clears
#if UNITY_EDITOR
            public bool isPersistent;  // never evicted or pooled (scene view only)
#endif


#if UNITY_EDITOR
            public float deltaTime => _calculatedDT;
            private float _calculatedDT;
            private double _lastTime;
            public void CalculateDeltaTime()
            {
                double now = Time.realtimeSinceStartupAsDouble;
                _calculatedDT = (float)(now - _lastTime);
                _lastTime = now;
            }
#else
            public float deltaTime => Time.unscaledDeltaTime;
#endif

            public void Dispose()
            {
                fadeStateBuffer?.Dispose();
            }
        }

        // per-view buffer pools

        // camera view pool: each OnPerformCulling(Camera) grabs one set, index resets each frame
        private readonly List<CullingBufferSet> _cameraBufferPool = new();
        private int _cameraPoolNextIndex;
        private int _lastCameraPoolActive;

        // shadow view pool: each OnPerformCulling(Light) grabs one set
        private readonly List<CullingBufferSet> _shadowBufferPool = new();
        private int _shadowPoolNextIndex;
        private int _lastShadowPoolActive;
        private int _peakCameraPoolIndex;
        private int _peakShadowPoolIndex;

        // pool acquisition is single-threaded: OnPerformCulling callbacks are sequential

        // Advances in SystemUpdate independently of Time.frameCount for editor rendering.
        private uint _renderCycleCounter = 1;
        internal uint renderCycleCounter => _renderCycleCounter;

        // bump after modifying bucket/args templates - triggers per-view buffer re-seed via SetData
        private int _bufferPoolGeneration;

        // per-camera animated crossfade state, keyed by BatchCullingContext.viewID
        private readonly Dictionary<ViewID, ViewFadeState> _viewFadeStates = new();
        private readonly List<ViewID> _viewFadeStateKeys = new();  // mirror of _viewFadeStates keys
        private int _trackedTotalFadeStates;  // running total of fade state buffer elements across all views
        private readonly List<ViewID> _staleViewKeys = new();
        private const int k_viewFadeEvictFrames = 3;

        private const int k_maxCascades = 6;

        private int _shadowSplitCapacity = 4;
        private bool _pendingShadowSplitWiden;

        // re-creates the set if buffer generation doesn't match (sizes changed)
        private CullingBufferSet AcquireBufferSet(List<CullingBufferSet> pool, ref int nextIndex,
            int bucketCount, int visCount, int drawCmdCount,
            string prefix,
            NativeArray<DrawBucket> bucketTemplate, NativeArray<uint> argsTemplate)
        {
            CullingBufferSet set;
            if (nextIndex < pool.Count)
            {
                set = pool[nextIndex];
                if (set.generation != _bufferPoolGeneration)
                    UpdateBufferSet(set, bucketCount, visCount, drawCmdCount, prefix, bucketTemplate, argsTemplate);
            }
            else
            {
                set = new CullingBufferSet();
                UpdateBufferSet(set, bucketCount, visCount, drawCmdCount, prefix, bucketTemplate, argsTemplate);
                pool.Add(set);
            }
            nextIndex++;
            return set;
        }

        private CullingBufferSet AcquireCameraBufferSet()
        {
            var set = AcquireBufferSet(_cameraBufferPool, ref _cameraPoolNextIndex,
                _bucketCount, _maxVisibleInstances, _drawCommandCount,
                "Camera", _buckets, _cameraIndirectArgsTemplate);
            _peakCameraPoolIndex = math.max(_peakCameraPoolIndex, _cameraPoolNextIndex);
            return set;
        }

        private CullingBufferSet AcquireShadowBufferSet()
        {
            var set = AcquireBufferSet(_shadowBufferPool, ref _shadowPoolNextIndex,
                _shadowBucketCount, _shadowMaxVisibleInstances, _shadowDrawCommandCount,
                "Shadow", _shadowBuckets, _shadowIndirectArgsTemplate);
            _peakShadowPoolIndex = math.max(_peakShadowPoolIndex, _shadowPoolNextIndex);
            return set;
        }

        // recreates buffers whose size doesn't match, seeds static template data
        private void UpdateBufferSet(CullingBufferSet set, int bucketCount, int visCount,
            int drawCmdCount, string prefix,
            NativeArray<DrawBucket> bucketTemplate, NativeArray<uint> argsTemplate)
        {
            bucketCount = math.max(1, bucketCount);
            visCount = math.max(1, visCount);
            int argsCount = math.max(1, drawCmdCount) * 5;
            int chunkCount = math.max(1, _maxChunks);
            int bucketStride = UnsafeUtility.SizeOf<DrawBucket>();

            if (set.drawBucketBuffer == null || set.drawBucketBuffer.count != bucketCount)
            {
                set.drawBucketBuffer?.Dispose();
                set.drawBucketBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Structured, bucketCount, bucketStride);
#if DEBUG
                set.drawBucketBuffer.name = $"FraxinusGPUBatcher_{prefix}Buckets";
#endif
            }

            if (set.visibilityBuffer == null || set.visibilityBuffer.count < visCount)
            {
                set.visibilityBuffer?.Dispose();
                set.visibilityBuffer = new GraphicsBuffer(GraphicsBuffer.Target.Raw, visCount, sizeof(uint));
#if DEBUG
                set.visibilityBuffer.name = $"FraxinusGPUBatcher_{prefix}Visibility";
#endif
            }

            if (set.indirectArgsBuffer == null || set.indirectArgsBuffer.count != argsCount)
            {
                set.indirectArgsBuffer?.Dispose();
                var indirectArgsFlags = GraphicsBuffer.Target.IndirectArguments |
                    (useRawIndirectArgs ? GraphicsBuffer.Target.Raw : GraphicsBuffer.Target.Structured);
                set.indirectArgsBuffer = new GraphicsBuffer(indirectArgsFlags, argsCount, sizeof(uint));
#if DEBUG
                set.indirectArgsBuffer.name = $"FraxinusGPUBatcher_{prefix}IndirectArgs";
#endif
            }

            // seed static template data (bufferOffset, maxSlots, indexCount, etc.)
            // only runs on batch rebuild / buffer resize, not per-frame
            if (bucketTemplate.IsCreated)
                set.drawBucketBuffer.SetData(bucketTemplate, 0, 0, bucketCount);
            if (argsTemplate.IsCreated)
                set.indirectArgsBuffer.SetData(argsTemplate, 0, 0, argsCount);

            if (set.visibleChunksBuffer == null || set.visibleChunksBuffer.count < chunkCount)
            {
                set.visibleChunksBuffer?.Dispose();
                set.visibleChunksBuffer = new GraphicsBuffer(
                    GraphicsBuffer.Target.Structured, chunkCount, sizeof(uint));
#if DEBUG
                set.visibleChunksBuffer.name = $"FraxinusGPUBatcher_{prefix}VisibleChunks";
#endif
                set.cpuVisibleChunkIds.DisposeIfCreated();
                set.cpuVisibleChunkIds = new NativeArray<int>(chunkCount, Allocator.Persistent);
            }

            if (set.visibleChunkCountBuffer == null)
            {
                var chunkCountFlags = GraphicsBuffer.Target.IndirectArguments |
                    (useRawIndirectArgs ? GraphicsBuffer.Target.Raw : GraphicsBuffer.Target.Structured);
                set.visibleChunkCountBuffer = new GraphicsBuffer(chunkCountFlags, 4, sizeof(uint));
#if DEBUG
                set.visibleChunkCountBuffer.name = $"FraxinusGPUBatcher_{prefix}VisibleChunkCount";
#endif
                set.visibleChunkCountBuffer.SetData(s_counterResetData);
            }

            set.generation = _bufferPoolGeneration;
        }

        // called from OnBeginCameraRendering (main thread, before any culling for this camera)
        private ViewFadeState CreateViewFadeState(ViewID viewID)
        {
            var state = new ViewFadeState();
            int fadeStateCount = math.max(1, _poolCapacity * k_poolSize);
            state.fadeStateBuffer = new GraphicsBuffer(
                GraphicsBuffer.Target.Structured,
                fadeStateCount,
                sizeof(int) * 2  // fadeState: lodPacked (int), fadeProgress (float)
            );
            state.fadeStateBuffer.name = $"FraxinusGPUBatcher_FadeState_View{viewID}";
            GPUInitFadeStateTyped(state.fadeStateBuffer, 0, fadeStateCount);
            state.lastSeenFrame = _renderCycleCounter;
            state.lastFadeUpdateFrame = 0;
            state.snapRequested = true;

            _viewFadeStates[viewID] = state;
            _viewFadeStateKeys.Add(viewID);
            _trackedTotalFadeStates += fadeStateCount;
            return state;
        }

        // reset fade states for a slot range across all views to prevent stale data in new occupants
        private void ResetFadeStatesForSlots(int baseOffset, int count)
        {
            if (count <= 0 || _viewFadeStates.Count == 0)
                return;

            AddStagedMerged(_stagedFadeResets, 0, baseOffset, count, matchStaging: false);
            _stagingDirty = true;
        }

        /// <summary>
        /// Snap all crossfade animations to target LODs, for all cameras. Call after teleportation or scene load.
        /// </summary>
        public void SnapAllCrossfadeStates()
        {
            foreach (var kvp in _viewFadeStates)
                kvp.Value.snapRequested = true;
        }

        /// <summary>
        /// Snap crossfade for a single view. Returns false if the view hasn't been seen yet.
        /// </summary>
        public bool SnapCrossfadeState(Camera camera) => SnapCrossfadeState(GPUBatcherHelpers.GetViewID(camera));

        public bool SnapCrossfadeState(ViewID viewID)
        {
            if (_viewFadeStates.TryGetValue(viewID, out var state))
            {
                state.snapRequested = true;
                return true;
            }
            return false;
        }

        // mark all existing views for snap (new views snap by default in CreateViewFadeState)
        public void RequestSnapAllViews() => SnapAllCrossfadeStates();

        #endregion

        #region Culling Fields

        // kernel indices
        private int _finalizeDrawArgsKernel = -1;
        private int _resetCullingStateKernel = -1;
        private int _finalizeShadowDrawArgsKernel = -1;
        private int _updateFadeStatesPerInstanceKernel = -1;
        private int _updateFadeStatesPerPrototypeKernel = -1;
        private int _cullChunksKernel = -1;
        private int _cullInstancesKernel = -1;
        private int _cullInstancesToTextureKernel = -1;
        private int _cullChunksShadowKernel = -1;
        private int _cullInstancesShadowKernel = -1;
        private LocalKeyword _hzbEnabledKeyword;
        private LocalKeyword _rawIndirectArgsKeyword;
        private int _copyBufferRegionKernel = -1;
        private int _initFadeStateTypedKernel = -1;
        private int _copyChunkRegionKernel = -1;
        private int _copyFadeStateRegionKernel = -1;
        private int _scatterWriteChunksKernel = -1;
        private int _settleMotionVectorsKernel = -1;
        private int _computeMatricesBatchedKernel = -1;
        private int _batchUploadInstancesKernel = -1;
        private int _trsPatchInstancesKernel = -1;
        private int _batchComputeMatricesKernel = -1;
        private int _batchClearInstancesKernel = -1;
        private int _batchUploadIntsKernel = -1;
        private int _batchInitFadeStatesKernel = -1;
        private int _copyInstanceBufferKernel = -1;
        private int _copyRotScaleBufferKernel = -1;
        private int _scatterWriteColorsKernel = -1;
        private int _scatterWriteSigOverridesKernel = -1;
        private int _scatterWriteSignaturesKernel = -1;
        private int _shiftAllInstancesKernel = -1;
        private int _shiftAllChunksKernel = -1;

        private bool _gpuCullingReady;

        private CommandBuffer _cullingCmd;

        // cached shader property IDs
        private static readonly int s_idAnimatedPoolCount = Shader.PropertyToID("_AnimatedPoolCount");
        private static readonly int s_idAnimatedPools = Shader.PropertyToID("_AnimatedPools");
        private static readonly int s_idArgsToBucket = Shader.PropertyToID("_ArgsToBucket");
        private static readonly int s_idBucketCount = Shader.PropertyToID("_BucketCount");
        private static readonly int s_idCameraHalfFOV = Shader.PropertyToID("_CameraHalfFOV");
        private static readonly int s_idCameraPosition = Shader.PropertyToID("_CameraPosition");
        private static readonly int s_idCascadeCount = Shader.PropertyToID("_CascadeCount");
        private static readonly int s_idCascadePlaneCounts = Shader.PropertyToID("_CascadePlaneCounts");
        private static readonly int s_idCascadePlanes = Shader.PropertyToID("_CascadePlanes");
        private static readonly int s_idCascadeSpheres = Shader.PropertyToID("_CascadeSpheres");
        private static readonly int s_idCrossFadeWidth = Shader.PropertyToID("_CrossFadeWidth");
        private static readonly int s_idMergeCameraFadeBuckets = Shader.PropertyToID("_MergeCameraFadeBuckets");
        private static readonly int s_idCullDistanceSq = Shader.PropertyToID("_CullDistanceSq");
        private static readonly int s_idDeltaTime = Shader.PropertyToID("_DeltaTime");
        private static readonly int s_idDrawBuckets = Shader.PropertyToID("_DrawBuckets");
        private static readonly int s_idDrawCommandCount = Shader.PropertyToID("_DrawCommandCount");
        private static readonly int s_idFadeStates = Shader.PropertyToID("_FadeStates");
        private static readonly int s_idFrustumPlanes = Shader.PropertyToID("_FrustumPlanes");
        private static readonly int s_idIndirectArgs = Shader.PropertyToID("_IndirectArgs");
        private static readonly int s_idInitialVisibleCount = Shader.PropertyToID("_InitialVisibleCount");
        private static readonly int s_idInstanceMultiplierShift = Shader.PropertyToID("_InstanceMultiplierShift");
        private static readonly int s_idInstances = Shader.PropertyToID("_Instances");
        private static readonly int s_idLodBias = Shader.PropertyToID("_LODBias");
        private static readonly int s_idScreenRatioScale = Shader.PropertyToID("_ScreenRatioScale");
        private static readonly int s_idCpuVisibleChunkIds = Shader.PropertyToID("_CpuVisibleChunkIds");
        private static readonly int s_idCpuVisibleChunkCount = Shader.PropertyToID("_CpuVisibleChunkCount");
        private static readonly int s_idPoolRefs = Shader.PropertyToID("_PoolRefs");
        private static readonly int s_idSignatures = Shader.PropertyToID("_Signatures");

        private static readonly int s_idIsOrthographic = Shader.PropertyToID("_IsOrthographic");
        private static readonly int s_idOrthoSize = Shader.PropertyToID("_OrthoSize");
        private static readonly int s_idShadowArgsToBucket = Shader.PropertyToID("_ShadowArgsToBucket");
        private static readonly int s_idShadowDrawBuckets = Shader.PropertyToID("_ShadowDrawBuckets");
        private static readonly int s_idShadowDrawCommandCount = Shader.PropertyToID("_ShadowDrawCommandCount");
        private static readonly int s_idShadowIndirectArgs = Shader.PropertyToID("_ShadowIndirectArgs");
        private static readonly int s_idShadowVisibilityBuffer = Shader.PropertyToID("_ShadowVisibilityBuffer");
        private static readonly int s_idSkipIntermediateLODs = Shader.PropertyToID("_SkipIntermediateLODs");
        private static readonly int s_idSnapFadeStates = Shader.PropertyToID("_SnapFadeStates");
        private static readonly int s_idAnimatedCrossfadeMode = Shader.PropertyToID("_AnimatedCrossfadeMode");
        private static readonly int s_idProtoCrossfadeStates = Shader.PropertyToID("_ProtoCrossfadeStates");
        private static readonly int s_idChunks = Shader.PropertyToID("_Chunks");
        private static readonly int s_idVisibilityBuffer = Shader.PropertyToID("_VisibilityBuffer");
        private static readonly int s_idCullVisibilityTexture = Shader.PropertyToID("_CullVisibilityTexture");
        private static readonly int s_idCullVisibilityWidthShift = Shader.PropertyToID("_CullVisibilityWidthShift");
        private static readonly int s_idVisibleChunkCount = Shader.PropertyToID("_VisibleChunkCount");
        private static readonly int s_idVisibleChunks = Shader.PropertyToID("_VisibleChunks");
        private static readonly int s_idVisibleShadowChunkCount = Shader.PropertyToID("_VisibleShadowChunkCount");
        private static readonly int s_idVisibleShadowChunks = Shader.PropertyToID("_VisibleShadowChunks");
        private static readonly int s_idShadowChunkIds = Shader.PropertyToID("_ShadowChunkIds");
        private static readonly int s_idShadowChunkCount = Shader.PropertyToID("_ShadowChunkCount");
        private static readonly int s_idCullingLayerMask = Shader.PropertyToID("_CullingLayerMask");
        private static readonly int s_idCounterBuffer = Shader.PropertyToID("_CounterBuffer");
        // light-space cascade culling (ReceiverSphereCuller port)
        private static readonly int s_idWorldToLightRotation = Shader.PropertyToID("_WorldToLightRotation");
        private static readonly int s_idCascadeBlendFactors = Shader.PropertyToID("_CascadeBlendFactors");
        private static readonly int s_idApplyCascadeLimits = Shader.PropertyToID("_ApplyCascadeLimits");
        private static readonly int s_idLightFacingPlanes = Shader.PropertyToID("_LightFacingPlanes");
        private static readonly int s_idLightFacingPlaneCount = Shader.PropertyToID("_LightFacingPlaneCount");
        // perspective receiver cull planes (spot/point shadow tightening)
        private static readonly int s_idReceiverCullPlanes = Shader.PropertyToID("_ReceiverCullPlanes");
        private static readonly int s_idReceiverCullPlaneCount = Shader.PropertyToID("_ReceiverCullPlaneCount");

        // cached values
        private Vector4[] _cachedFrustumPlanes = new Vector4[6];

        // per-split chunk visibility arrays, pooled and sized to _maxChunks
        private struct ChunkVisibilitySlot
        {
            public NativeArray<bool> cullResults;    // parallel to activeChunks: true = visible
            public NativeArray<int> visibleCount;    // length-1, written by CompactVisibleChunksJob

            public void Allocate(int maxChunks)
            {
                cullResults = new NativeArray<bool>(maxChunks, Allocator.Persistent);
                visibleCount = new NativeArray<int>(1, Allocator.Persistent);
            }

            public void Dispose()
            {
                cullResults.DisposeIfCreated();
                visibleCount.DisposeIfCreated();
            }
        }

        private readonly Stack<ChunkVisibilitySlot> _visibilitySlotPool = new();
        private readonly Stack<CameraCullingContext> _deferredCameraPool = new();
        private int _visibilitySlotCapacity; // current maxChunks each slot is sized to

        private ChunkVisibilitySlot AcquireVisibilitySlot()
        {
            if (_visibilitySlotPool.Count > 0)
                return _visibilitySlotPool.Pop();
            var slot = new ChunkVisibilitySlot();
            slot.Allocate(_visibilitySlotCapacity);
            return slot;
        }

        private void ReleaseVisibilitySlot(ChunkVisibilitySlot slot)
        {
            _visibilitySlotPool.Push(slot);
        }

        private void DrainVisibilitySlotPool()
        {
            while (_visibilitySlotPool.Count > 0)
                _visibilitySlotPool.Pop().Dispose();
        }

        private void ReleaseSplitVisibilitySlots(CameraCullingContext context)
        {
            var splits = context?.splits;
            if (splits == null) return;
            foreach (var split in splits)
            {
                if (split.chunkCullJobScheduled)
                    split.chunkCullJobHandle.Complete();
                ReleaseVisibilitySlot(split.visibilitySlot);
            }
        }

        // releases all visibility slots held by pending deferred contexts
        private void DrainDeferredVisibilitySlots()
        {
            CancelPendingHZBRetest();
            foreach (var context in _deferredContexts.Values)
                ReleaseSplitVisibilitySlots(context);
        }

        private void DrainOrphanedDeferredContexts()
        {
            CancelPendingHZBRetest();
            if (_deferredContexts.Count == 0) return;
            foreach (var context in _deferredContexts.Values)
            {
                ReleaseSplitVisibilitySlots(context);
                context.splits?.Clear();
                ReleaseCameraCullingContext(context);
            }
            _deferredContexts.Clear();
        }

        // shadow active chunk list - rebuilt only when dirty
        private int[] _shadowActiveChunks;   // compacted list of enabled active chunk IDs
        private int _shadowActiveCount;
        private bool _shadowChunksDirty = true;
        private bool _shadowChunksRebuiltThisFrame; // forces shadow reset dispatch even when count=0
        private GraphicsBuffer _shadowChunkIdsBuffer; // GPU input for CullChunksShadow

        // camera HZB path: compacted CPU-visible chunk IDs uploaded before CullChunks dispatch
        private GraphicsBuffer _cpuVisibleChunkIdsBuffer;

        private void RebuildShadowActiveChunks()
        {
            int count = 0;
            for (int a = 0; a < _allocatedCount; a++)
            {
                int chunkId = _activeChunks[a];
                if (_chunkEnabled[chunkId] && _chunks[chunkId].maxShadowCascade > 0)
                    _shadowActiveChunks[count++] = chunkId;
            }
            _shadowActiveCount = count;
            _shadowChunksDirty = false;
            _shadowChunksRebuiltThisFrame = true;

            if (count > 0 && _shadowChunkIdsBuffer != null)
                _shadowChunkIdsBuffer.SetData(_shadowActiveChunks, 0, 0, count);
        }

        // per-view occlusion
#if UNITY_EDITOR
        // freeze culling: scene view reuses game camera's culling data
        private bool _frozenCullingValid;
        private ViewID _frozenReferenceCameraId;
        private ViewID _activeCullingCameraId;
        private CameraRenderData _activeCullingCameraData;
        private bool _replayingFrozenCulling;
        // persistent scene view buffer sets (not in pool, survive across frames)
        private CullingBufferSet _sceneViewCameraBufferSet;
        private readonly List<CullingBufferSet> _sceneViewShadowBufferSets = new();
        private int _sceneViewShadowCount;
        private int _sceneViewShadowReplayIndex;

        private void InvalidateFrozenCulling()
        {
            _frozenCullingValid = false;
            _frozenReferenceCameraId = default;
            _sceneViewShadowCount = 0;
            _sceneViewShadowReplayIndex = 0;
            _replayingFrozenCulling = false;
        }

        private bool IsCurrentCullingBuffer(CullingBufferSet set) =>
            set != null && set.generation == _bufferPoolGeneration &&
            set.indirectArgsBuffer != null && set.indirectArgsBuffer.IsValid() &&
            set.visibilityBuffer != null && set.visibilityBuffer.IsValid();

        private bool CanReplayFrozenCulling(ViewID referenceCameraId) =>
            _config.debugVisualizeCullingInSceneView && referenceCameraId != default &&
            referenceCameraId == _frozenReferenceCameraId && _frozenCullingValid &&
            IsCurrentCullingBuffer(_sceneViewCameraBufferSet);

        private void PublishFrozenCulling(CameraCullingContext camera)
        {
            if (camera.referenceCameraId == default || camera.referenceCameraId != _frozenReferenceCameraId ||
                camera.cameraId != camera.referenceCameraId || !_config.debugVisualizeCullingInSceneView ||
                camera.splits == null || camera.splits.Count == 0)
                return;
            _frozenCullingValid = ReferenceEquals(camera.splits[0].viewSet, _sceneViewCameraBufferSet) &&
                IsCurrentCullingBuffer(_sceneViewCameraBufferSet);
        }

        private void EnsureSceneViewCameraBufferSet()
        {
            if (_sceneViewCameraBufferSet == null)
                _sceneViewCameraBufferSet = new CullingBufferSet();
            if (_sceneViewCameraBufferSet.generation != _bufferPoolGeneration)
                UpdateBufferSet(_sceneViewCameraBufferSet, _bucketCount, _maxVisibleInstances,
                    _drawCommandCount, "SceneCamera", _buckets, _cameraIndirectArgsTemplate);
        }

        private CullingBufferSet EnsureSceneViewShadowBufferSet(int index)
        {
            while (_sceneViewShadowBufferSets.Count <= index)
                _sceneViewShadowBufferSets.Add(new CullingBufferSet());
            var set = _sceneViewShadowBufferSets[index];
            if (set.generation != _bufferPoolGeneration)
                UpdateBufferSet(set, _shadowBucketCount, _shadowMaxVisibleInstances,
                    _shadowDrawCommandCount, "SceneShadow", _shadowBuckets, _shadowIndirectArgsTemplate);
            return set;
        }
#endif

        // per-camera SRP data, populated in OnBeginCameraRendering, consumed in OnPerformCulling
        // keyed by ViewID from GPUBatcherHelpers.GetViewID(camera) (== GPUBatcherHelpers.GetViewID(cullingContext.viewID))
        private struct CameraRenderData
        {
            public float lodBias;
            public Matrix4x4 vpMatrix;       // camera-relative VP
            public Vector4 facingDir;         // invViewMatrix column 2 normalized
            public Vector4 radialDir;         // XY axes of camera frame, normalized
            public Vector4 hzbPosition;       // bridge's viewOriginWorldSpace
            public CameraHZBState hzbState;
            public ViewFadeState viewFadeState;
            public int cameraPoolSnapshot;
            public int shadowPoolSnapshot;
#if UNITY_EDITOR
            public bool isSceneView;
            public ViewID referenceCameraId;
#endif
        }
        private readonly Dictionary<ViewID, CameraRenderData> _cameraRenderData = new();

        // shadow cascade data (uploaded per-light)
        private Vector4[] _cascadePlanes = new Vector4[k_maxCascades * 6];
        private int[] _cascadePlaneCounts = new int[8]; // int4[2] on GPU
        private Vector4[] _cascadeSpheres = new Vector4[k_maxCascades];

        // light-space cascade culling data
        private const int k_maxLightFacingPlanes = 6;
        private float[] _cascadeBlendFactorValues = new float[k_maxCascades];
        private Vector4[] _cascadeBlendFactorUpload = new Vector4[2];
        private Vector4[] _lightFacingPlanes = new Vector4[k_maxLightFacingPlanes];

        // perspective receiver cull planes (light-facing + silhouette, spot/point only)
        private const int k_maxReceiverCullPlanes = 18; // 6 light-facing + 12 silhouette max
        private Vector4[] _receiverCullPlanes = new Vector4[k_maxReceiverCullPlanes];

        // compute shader thread group sizes
        private const int k_threadsChunks = 64;
        private const int k_threadsFinalize = 64;
        private const int k_threadsReset = 64;

        /// <summary>
        /// Per-split culling state - one per OnPerformCulling call for a given camera.
        /// Multiple splits occur when DrawRenderersCustomPass triggers additional culling.
        /// </summary>
        private struct DeferredCullContext
        {
            public CullingBufferSet viewSet;
            public ChunkVisibilitySlot visibilitySlot;
            public bool chunkCullJobScheduled;
            public JobHandle chunkCullJobHandle;
            public int cpuVisibleChunkCount; // stored for Phase 1 re-dispatch
            public GPUBatcherOcclusionBridge.CameraState bakedOcclusion;
            public uint bakedOcclusionGeneration;
        }

        /// <summary>
        /// Per-camera culling state captured in OnPerformCulling and consumed in ExecuteDeferredCulling.
        /// Contains shared camera parameters and a list of per-split contexts.
        /// </summary>
        private class CameraCullingContext
        {
            // Parameters of this view's native culling request.
            public Vector3 cameraPosition;
            public float cameraHalfFOV;
            public bool isOrthographic;
            public float orthoSize;
            public float perCameraLodBias;
            public Matrix4x4 viewProjMatrix;  // camera-relative VP (view translation removed)
            public Vector4 facingDir;          // camera Z axis in world space (toward viewer)
            public Vector4 radialDir;          // XY axes of camera frame, normalized
            public Vector4 hzbCameraPosition;  // bridge viewOriginWorldSpace (matches VP matrix)
            public CameraHZBState hzbState;
            public bool useHZB;
            public uint buildVersionBeforeRetest;

            // per-dispatch operational state
            public float lodBias;
            public float screenRatioScale;
            public ViewFadeState fadeState;
            public bool shouldDispatchFade;
            public bool shouldSnap;

            // per-context copy of frustum planes
            public Vector4[] frustumPlanes;     // pooled Vector4[6]

            // per-split contexts (one per OnPerformCulling call for this camera)
            public List<DeferredCullContext> splits;



            // editor-only flags
#if UNITY_EDITOR
            public ViewID cameraId;
            public ViewID referenceCameraId;
            public bool debugBypassCulling;
#endif
        }

        // per-camera deferred culling flags, keyed by camera instance ID
        // set by GPUBatcherCullingInjector in beginCameraRendering, consumed in OnPerformCullingCamera
        private readonly HashSet<ViewID> _deferredCullingCameras = new();
        private readonly Dictionary<ViewID, bool> _deferredUseHZB = new();

        /// <summary>
        /// Called by injector to enqueue deferred culling for a specific camera.
        /// Per-camera keying prevents nested Camera.Render() from consuming the outer camera's flag.
        /// </summary>
        internal void EnqueueDeferredCulling(ViewID cameraId, bool useHZB)
        {
            _deferredCullingCameras.Add(cameraId);
            _deferredUseHZB[cameraId] = useHZB;
        }

        // per-camera deferred contexts keyed by camera instance ID
        private readonly Dictionary<ViewID, CameraCullingContext> _deferredContexts = new();
        private readonly Stack<Vector4[]> _planeArrayPool = new();
        internal bool hasPendingDeferredCulling => _deferredContexts.Count > 0;

        // active camera - set when storing/retrieving from dict
        private CameraCullingContext _currentCullingContext;
        // last deferred camera ID
        private ViewID _lastDeferredCameraId;
        internal ViewID lastDeferredCameraId => _lastDeferredCameraId;

        // expose buffer refs for render graph import
        internal CullingBufferSet pendingCullingBufferSet =>
            _currentCullingContext?.splits != null && _currentCullingContext.splits.Count > 0 ? _currentCullingContext.splits[0].viewSet : null;

        // Invoked during native culling after the camera's deferred context is stored.
        internal static Action<ViewID> onDeferredCullingCached;

        #endregion

        #region GPU Culling

        // Device recreation (e.g. loading RenderDoc) clears persistent ComputeShader bindings.
        // Record inputs alongside the dispatches that consume them, once per culling pass.
        private void BindCullingInputs(CommandBuffer cmd, int chunkKernel, int instanceKernel)
        {
            cmd.SetComputeBufferParam(_cullingShader, chunkKernel, s_idChunks, _chunkBuffer);
            cmd.SetComputeBufferParam(_cullingShader, instanceKernel, s_idChunks, _chunkBuffer);
            cmd.SetComputeBufferParam(_cullingShader, instanceKernel, s_idPoolRefs, _poolRefBuffer);
            cmd.SetComputeBufferParam(_cullingShader, instanceKernel, s_idInstances, _instanceBuffer);
            cmd.SetComputeBufferParam(_cullingShader, instanceKernel, s_idSignatures, _gpuSignatureBuffer);
            cmd.SetComputeBufferParam(_cullingShader, instanceKernel, s_idProtoCrossfadeStates, _protoCrossfadeBuffer);
        }

        private void BindFadeBuffers(CommandBuffer cmd, int kernel, GraphicsBuffer fadeBuffer)
        {
            cmd.SetComputeBufferParam(_uploadShader, kernel, s_idInstances, _instanceBuffer);
            cmd.SetComputeBufferParam(_uploadShader, kernel, s_idSignatures, _gpuSignatureBuffer);
            cmd.SetComputeBufferParam(_uploadShader, kernel, s_idFadeStates, fadeBuffer);
            cmd.SetComputeBufferParam(_uploadShader, kernel, s_idAnimatedPools, _animatedPoolsBuffer);
            if (kernel == _updateFadeStatesPerPrototypeKernel)
                cmd.SetComputeBufferParam(_uploadShader, kernel, s_idProtoCrossfadeStates, _protoCrossfadeBuffer);
        }

        // dispatch compute with profiler markers
        private void CmdDispatchCull(CommandBuffer cmd, string name, int kernel, int groupsX)
        {
#if DEBUG
            cmd.BeginSample(name);
#endif
            DispatchSafe(cmd, _cullingShader, kernel, groupsX);
#if DEBUG
            cmd.EndSample(name);
#endif
        }

        // indirect dispatch with profiler markers
        private void CmdDispatchCullIndirect(CommandBuffer cmd, string name, int kernel, GraphicsBuffer argsBuffer)
        {
#if DEBUG
            cmd.BeginSample(name);
#endif
            cmd.DispatchCompute(_cullingShader, kernel, argsBuffer, 0);
#if DEBUG
            cmd.EndSample(name);
#endif
        }

        private static Vector4 ToPlaneVector(Plane plane) => new Vector4(plane.normal.x, plane.normal.y, plane.normal.z, plane.distance);

        // Both adapters populate the six scratch planes immediately before this call.
        private JobHandle ScheduleCameraCulling(in LODParameters lodParams, uint layerMask, CullingBufferSet viewSet,
            ViewID cameraId, in CameraRenderData camData)
        {
            bool isFirstSplit = !_deferredContexts.ContainsKey(cameraId);
            if (isFirstSplit)
            {
                _currentCullingContext = _deferredCameraPool.Count > 0 ? _deferredCameraPool.Pop() : new CameraCullingContext();
                _currentCullingContext.cameraPosition = lodParams.cameraPosition;
                _currentCullingContext.isOrthographic = lodParams.isOrthographic;
                _currentCullingContext.orthoSize = lodParams.orthoSize;
                float fov = lodParams.fieldOfView;
                _currentCullingContext.cameraHalfFOV = fov > 0f ? math.tan(math.radians(fov * 0.5f)) : 0.5f;
                _currentCullingContext.perCameraLodBias = camData.lodBias;
                _currentCullingContext.viewProjMatrix = camData.vpMatrix;
                _currentCullingContext.facingDir = camData.facingDir;
                _currentCullingContext.radialDir = camData.radialDir;
                _currentCullingContext.hzbCameraPosition = camData.hzbPosition;
                _currentCullingContext.hzbState = camData.hzbState;
                _currentCullingContext.useHZB = _deferredUseHZB.Remove(cameraId, out var useHZB) && useHZB;

#if UNITY_EDITOR
                _currentCullingContext.cameraId = cameraId;
                _currentCullingContext.referenceCameraId = camData.referenceCameraId;
                _currentCullingContext.debugBypassCulling = _config.debugDisableCPUChunkCulling;
#endif

                // precompute screen ratio scale
                _currentCullingContext.lodBias = QualitySettings.lodBias * _currentCullingContext.perCameraLodBias;
                if (_currentCullingContext.isOrthographic)
                    _currentCullingContext.screenRatioScale = _currentCullingContext.orthoSize > 0f ? _currentCullingContext.lodBias / (2f * _currentCullingContext.orthoSize) : 0f;
                else
                    _currentCullingContext.screenRatioScale = _currentCullingContext.cameraHalfFOV > 0f ? _currentCullingContext.lodBias / (2f * _currentCullingContext.cameraHalfFOV) : 0f;

                // resolve fade buffer
                _currentCullingContext.fadeState = camData.viewFadeState;

                // evaluate fade state mutations
                _currentCullingContext.shouldDispatchFade = false;
                _currentCullingContext.shouldSnap = false;
                if (_currentCullingContext.fadeState?.fadeStateBuffer != null && _anyPrototypeUsesAnimatedCrossfade && !_config.debugDisableCrossfade)
                {
                    bool isPerProtoMode = _config.animatedCrossfadeMode == AnimatedCrossfadeMode.PerPrototype;
                    int activeKernel = isPerProtoMode
                        ? _updateFadeStatesPerPrototypeKernel
                        : _updateFadeStatesPerInstanceKernel;

                    if (activeKernel >= 0)
                    {
                        var fadeState = camData.viewFadeState;
                        if (_renderCycleCounter != fadeState.lastFadeUpdateFrame)
                        {
                            fadeState.lastFadeUpdateFrame = _renderCycleCounter;
#if UNITY_EDITOR
                            fadeState.CalculateDeltaTime();
#endif
                            _currentCullingContext.shouldSnap = fadeState.snapRequested;
                            if (fadeState.snapRequested) fadeState.snapRequested = false;

                            if (!(isPerProtoMode && !_anyPrototypeBoundary && !_currentCullingContext.shouldSnap))
                                _currentCullingContext.shouldDispatchFade = true;
                        }
                    }
                }

                // snapshot frustum planes
                var planes = _planeArrayPool.Count > 0 ? _planeArrayPool.Pop() : new Vector4[6];
                System.Array.Copy(_cachedFrustumPlanes, planes, 6);
                _currentCullingContext.frustumPlanes = planes;

                // init splits list
                if (_currentCullingContext.splits == null)
                    _currentCullingContext.splits = new List<DeferredCullContext>(2);
                else
                    _currentCullingContext.splits.Clear();
            }
            else
            {
                // subsequent split for same camera
                _currentCullingContext = _deferredContexts[cameraId];
                System.Array.Copy(_currentCullingContext.frustumPlanes, _cachedFrustumPlanes, 6);
            }

            // per-split setup (every call)

            var visSlot = AcquireVisibilitySlot();
            var bakedOcclusion = GetBakedOcclusion(cameraId);
            var split = new DeferredCullContext
            {
                viewSet = viewSet,
                visibilitySlot = visSlot,
                bakedOcclusion = bakedOcclusion,
                bakedOcclusionGeneration = bakedOcclusion?.generation ?? 0,
            };

            // schedule CPU chunk cull job - each split has its own visibility arrays
            JobHandle chunkCullJobHandle = default;

            bool debugBypassCulling;
#if UNITY_EDITOR
            debugBypassCulling = _currentCullingContext.debugBypassCulling;
#else
            debugBypassCulling = false;
#endif
            if (!debugBypassCulling)
            {
                chunkCullJobHandle = new ChunkCullJob
                {
                    activeChunks = _activeChunks,
                    chunkEnabled = _chunkEnabled,
                    chunks = _chunks,
                    chunkLayerMask = _chunkLayerMask,
                    cullResults = visSlot.cullResults,
                    cameraPosition = _currentCullingContext.cameraPosition,
                    cullingLayerMask = layerMask,
                    plane0 = _cachedFrustumPlanes[0],
                    plane1 = _cachedFrustumPlanes[1],
                    plane2 = _cachedFrustumPlanes[2],
                    plane3 = _cachedFrustumPlanes[3],
                    plane4 = _cachedFrustumPlanes[4],
                    plane5 = _cachedFrustumPlanes[5],
                }.Schedule(_allocatedCount, 64);

                chunkCullJobHandle = new CompactVisibleChunksJob
                {
                    cullResults = visSlot.cullResults,
                    activeChunks = _activeChunks,
                    activeChunkCount = _allocatedCount,
                    visibleChunkIds = viewSet.cpuVisibleChunkIds,
                    visibleCount = visSlot.visibleCount,
                }.Schedule(chunkCullJobHandle);

                split.chunkCullJobScheduled = true;
                split.chunkCullJobHandle = chunkCullJobHandle;
            }

            _currentCullingContext.splits.Add(split);
            _deferredContexts[cameraId] = _currentCullingContext;
            _lastDeferredCameraId = cameraId;

            if (isFirstSplit)
                onDeferredCullingCached?.Invoke(cameraId);

            return chunkCullJobHandle;
        }

        internal bool CanCullDirectToVisibilityTexture => _usesVertexTextures && _cullInstancesToTextureKernel >= 0
#if UNITY_EDITOR
            && !_config.debugDrawBoundingSpheres
#endif
            ;

        internal int GetCameraInstanceCullKernel(bool directTexture) =>
            directTexture ? _cullInstancesToTextureKernel : _cullInstancesKernel;

        private void BindCameraVisibilityOutput(CommandBuffer cmd, int kernel, CullingBufferSet viewSet,
            RenderTargetIdentifier? texture, int widthShift)
        {
            if (texture.HasValue)
            {
                cmd.SetComputeIntParam(_cullingShader, s_idCullVisibilityWidthShift, widthShift);
                cmd.SetComputeTextureParam(_cullingShader, kernel, s_idCullVisibilityTexture, texture.Value);
            }
            else
                cmd.SetComputeBufferParam(_cullingShader, kernel, s_idVisibilityBuffer, viewSet.visibilityBuffer);
        }

        /// <summary>Completes CPU chunk jobs and records camera GPU culling. Retest mode first runs without occlusion.</summary>
        internal void ExecuteDeferredCulling(CommandBuffer cmd, ViewID cameraId, bool skipHZBTextureBinding = false,
            RenderTargetIdentifier? visibilityTexture = null, int visibilityWidthShift = 0)
        {
            if (!_deferredContexts.TryGetValue(cameraId, out var cam)) return;
            _deferredContexts.Remove(cameraId);

            // Keep other cameras' retests alive across interleaved camera/shadow work.
            if (_hzbRetestContexts.Remove(cameraId, out var previousRetest))
                ReleaseCameraCullingContext(previousRetest);
            _currentCullingContext = cam;
            System.Array.Copy(_currentCullingContext.frustumPlanes, _cachedFrustumPlanes, 6);

            if (_cullingShader == null || !_gpuCullingReady)
            {
                ReleaseSplitVisibilitySlots(_currentCullingContext);
                ReleaseCameraCullingContext(_currentCullingContext);
                return;
            }

            if (!_chunkSystemInitialized || _allocatedCount == 0 || _cullChunksKernel < 0)
            {
                ReleaseSplitVisibilitySlots(_currentCullingContext);
                ReleaseCameraCullingContext(_currentCullingContext);
                return;
            }

            bool hzbActive = _currentCullingContext.useHZB && isGPUOcclusionEnabled;
            int instanceKernel = GetCameraInstanceCullKernel(visibilityTexture.HasValue);
#if UNITY_EDITOR
            if (cam.hzbState != null)
                cam.hzbState.lastCull = EditorHZBCull.Frustum;
#endif

            BindCameraCullingUniforms(cmd, cam);

            // HZB keyword + uniforms
            bool enableHZBPhase0 = hzbActive && !_config.useHZBRetestPass;
            if (enableHZBPhase0)
            {
                var hzbState = _currentCullingContext.hzbState;
                bool hzbTestable = hzbState != null && hzbState.hzbValid && hzbState.prevDataValid && hzbState.hzbAtlas != null;

                if (hzbTestable)
                {
                    cmd.EnableKeyword(_cullingShader, _hzbEnabledKeyword);
#if UNITY_EDITOR
                    hzbState.lastCull = EditorHZBCull.History;
#endif

                    float cameraMotionPixels = 0f;
                    if (hzbState.topMipHeight > 0)
                    {
                        float3 prevFwd = new float3(hzbState.prevFacingDir.x, hzbState.prevFacingDir.y, hzbState.prevFacingDir.z);
                        float3 currFwd = new float3(_currentCullingContext.facingDir.x, _currentCullingContext.facingDir.y, _currentCullingContext.facingDir.z);
                        float cosAngle = math.clamp(math.dot(prevFwd, currFwd), -1f, 1f);
                        float angularDelta = math.acos(cosAngle);
                        float verticalFOV = 2f * math.atan(_currentCullingContext.cameraHalfFOV);
                        if (verticalFOV > 0f)
                            cameraMotionPixels = angularDelta * hzbState.topMipHeight / verticalFOV;
                    }
                    float hzbPixelExpansion = _config.hzbPixelExpansion + cameraMotionPixels;

                    float hzbTranslationScale = 0f;
                    if (hzbState.prevDataValid)
                    {
                        float3 prevPos = new float3(hzbState.prevCameraPosition.x, hzbState.prevCameraPosition.y, hzbState.prevCameraPosition.z);
                        float3 currPos = new float3(_currentCullingContext.hzbCameraPosition.x, _currentCullingContext.hzbCameraPosition.y, _currentCullingContext.hzbCameraPosition.z);
                        float posDelta = math.length(currPos - prevPos);
                        if (posDelta > 0.001f && _currentCullingContext.cameraHalfFOV > 0f)
                        {
                            float focalLengthPixels = hzbState.topMipHeight / (2f * _currentCullingContext.cameraHalfFOV);
                            hzbTranslationScale = posDelta * focalLengthPixels;
                        }
                    }

                    cmd.SetComputeFloatParam(_cullingShader, s_idHzbPixelExpansion, hzbPixelExpansion);
                    cmd.SetComputeFloatParam(_cullingShader, s_idHzbTranslationScale, hzbTranslationScale);
                    cmd.SetComputeMatrixParam(_cullingShader, s_idViewProjMatrix, hzbState.prevViewProjMatrix);
                    cmd.SetComputeVectorParam(_cullingShader, s_idFacingDirWorldSpace, hzbState.prevFacingDir);
                    cmd.SetComputeVectorParam(_cullingShader, s_idRadialDirWorldSpace, hzbState.prevRadialDir);
                    cmd.SetComputeVectorParam(_cullingShader, s_idHzbCameraPosition, hzbState.prevCameraPosition);
                    if (!skipHZBTextureBinding)
                    {
                        cmd.SetComputeTextureParam(_cullingShader, _cullChunksKernel, s_idHzbTexture, hzbState.hzbAtlas);
                        cmd.SetComputeTextureParam(_cullingShader, instanceKernel, s_idHzbTexture, hzbState.hzbAtlas);
                    }
                    BindHZBAtlasUniforms(cmd, _cullingShader, hzbState);
                }
                else
                {
                    cmd.DisableKeyword(_cullingShader, _hzbEnabledKeyword);
                }
            }
            else
            {
                cmd.DisableKeyword(_cullingShader, _hzbEnabledKeyword);
            }

            var fadeBuffer = _currentCullingContext.fadeState?.fadeStateBuffer;
            if (fadeBuffer == null)
            {
                ReleaseSplitVisibilitySlots(_currentCullingContext);
                ReleaseCameraCullingContext(_currentCullingContext);
                return;
            }

            // fade state dispatch (once per camera, not per split)
            if (_currentCullingContext.shouldDispatchFade && _uploadShader != null)
            {
                bool isPerProtoMode = _config.animatedCrossfadeMode == AnimatedCrossfadeMode.PerPrototype;
                int activeKernel = isPerProtoMode
                    ? _updateFadeStatesPerPrototypeKernel
                    : _updateFadeStatesPerInstanceKernel;

                cmd.SetComputeVectorParam(_uploadShader, s_idCameraPosition, _currentCullingContext.cameraPosition);
                cmd.SetComputeFloatParam(_uploadShader, s_idCameraHalfFOV, _currentCullingContext.cameraHalfFOV);
                cmd.SetComputeFloatParam(_uploadShader, s_idLodBias, _currentCullingContext.lodBias);
                cmd.SetComputeFloatParam(_uploadShader, s_idScreenRatioScale, _currentCullingContext.screenRatioScale);
                cmd.SetComputeFloatParam(_uploadShader, s_idCrossFadeWidth, _config.debugDisableCrossfade ? 0f : 1f);
                cmd.SetComputeFloatParam(_uploadShader, s_idDeltaTime, _currentCullingContext.fadeState.deltaTime * _crossfadeTimeScale);
                cmd.SetComputeIntParam(_uploadShader, s_idSkipIntermediateLODs, _config.skipIntermediateLODs ? 1 : 0);
                cmd.SetComputeIntParam(_uploadShader, s_idAnimatedCrossfadeMode, (int)_config.animatedCrossfadeMode);
                cmd.SetComputeIntParam(_uploadShader, s_idIsOrthographic, _currentCullingContext.isOrthographic ? 1 : 0);
                cmd.SetComputeFloatParam(_uploadShader, s_idOrthoSize, _currentCullingContext.orthoSize);

                int animatedPoolCount = _animatedCrossfadePools.Length;
                if (animatedPoolCount > 0 && _animatedPoolsBuffer != null)
                {
                    cmd.SetComputeIntParam(_uploadShader, s_idAnimatedPoolCount, animatedPoolCount);
                    cmd.SetComputeIntParam(_uploadShader, s_idSnapFadeStates, _currentCullingContext.shouldSnap ? 1 : 0);
                    BindFadeBuffers(cmd, activeKernel, fadeBuffer);
                    int animatedSlots = animatedPoolCount * k_poolSize;
                    int fadeGroups = UploadGroupCount(animatedSlots);
#if DEBUG
                    string fadeName = isPerProtoMode ? "FraxinusGPUBatcher.UpdateFadeStatesProto" : "FraxinusGPUBatcher.UpdateFadeStatesInst";
                    cmd.BeginSample(fadeName);
#endif
                    DispatchSafe(cmd, _uploadShader, activeKernel, fadeGroups);
#if DEBUG
                    cmd.EndSample(fadeName);
#endif
                }
                _currentCullingContext.shouldDispatchFade = false;
            }

            bool skipCullChunks = !hzbActive;

            BindCullingInputs(cmd, _cullChunksKernel, instanceKernel);

            // per-split GPU culling dispatch
            for (int s = 0; s < _currentCullingContext.splits.Count; s++)
            {
                var split = _currentCullingContext.splits[s];
                var viewSet = split.viewSet;
                var visSlot = split.visibilitySlot;
                // The job owns the visibility slot until completion, including a skipped split.
                if (split.chunkCullJobScheduled)
                    split.chunkCullJobHandle.Complete();
                if (viewSet == null || viewSet.drawBucketBuffer == null || viewSet.visibilityBuffer == null)
                {
                    ReleaseVisibilitySlot(visSlot);
                    continue;
                }

                // Populate the visible chunk list when CPU culling was bypassed.
                if (!split.chunkCullJobScheduled)
                {
                    for (int a = 0; a < _allocatedCount; a++)
                        viewSet.cpuVisibleChunkIds[a] = _activeChunks[a];
                    visSlot.visibleCount[0] = _allocatedCount;
#if DEBUG
                    statOcclusionPass = _allocatedCount;
                    statOcclusionFail = 0;
#endif
                }
#if DEBUG
                else
                {
                    int visCount = visSlot.visibleCount[0];
                    statOcclusionPass = visCount;
                    statOcclusionFail = _allocatedCount - visCount;
                }
#endif

                int cpuVisCount = visSlot.visibleCount[0];
                // CullingGroup publishes native baked occlusion after Cull returns.
                // Filter camera chunks here; shadow culling keeps its own visibility.
                if (split.chunkCullJobScheduled)
                {
                    cpuVisCount = FilterBakedOcclusion(split, cpuVisCount);
#if DEBUG
                    statOcclusionPass = cpuVisCount;
                    statOcclusionFail = _allocatedCount - cpuVisCount;
#endif
                }

                if (skipCullChunks)
                {
                    if (cpuVisCount > 0 && viewSet.visibleChunksBuffer != null)
                        cmd.SetBufferData(viewSet.visibleChunksBuffer, viewSet.cpuVisibleChunkIds, 0, 0, cpuVisCount);
                }
                else
                {
                    if (cpuVisCount > 0 && _cpuVisibleChunkIdsBuffer != null)
                        cmd.SetBufferData(_cpuVisibleChunkIdsBuffer, viewSet.cpuVisibleChunkIds, 0, 0, cpuVisCount);
                }

                // store cpuVisibleChunkCount for Phase 1 re-dispatch (first split only)
                if (s == 0)
                {
                    split.cpuVisibleChunkCount = cpuVisCount;
                    _currentCullingContext.splits[0] = split;
                }

                ReleaseVisibilitySlot(visSlot);

                // reset buckets, args, counters
                DispatchResetCullingState(cmd, viewSet.drawBucketBuffer, viewSet.indirectArgsBuffer,
                    viewSet.visibleChunkCountBuffer,
                    _bucketCount, _drawCommandCount,
                    skipCullChunks ? cpuVisCount : 0);

                // no visible chunks - reset zeroed the args, skip GPU culling
                if (cpuVisCount == 0)
                    continue;

                // bind per-split output buffers
                cmd.SetComputeBufferParam(_cullingShader, instanceKernel, s_idDrawBuckets, viewSet.drawBucketBuffer);
                BindCameraVisibilityOutput(cmd, instanceKernel, viewSet, visibilityTexture, visibilityWidthShift);
                cmd.SetComputeBufferParam(_cullingShader, instanceKernel, s_idVisibleChunks, viewSet.visibleChunksBuffer);
                cmd.SetComputeBufferParam(_cullingShader, instanceKernel, s_idFadeStates, fadeBuffer);

                if (!skipCullChunks)
                {
                    cmd.SetComputeBufferParam(_cullingShader, _cullChunksKernel, s_idVisibleChunks, viewSet.visibleChunksBuffer);
                    cmd.SetComputeBufferParam(_cullingShader, _cullChunksKernel, s_idVisibleChunkCount, viewSet.visibleChunkCountBuffer);
                    cmd.SetComputeBufferParam(_cullingShader, _cullChunksKernel, s_idCpuVisibleChunkIds, _cpuVisibleChunkIdsBuffer);
                    cmd.SetComputeIntParam(_cullingShader, s_idCpuVisibleChunkCount, cpuVisCount);

                    CmdDispatchCull(cmd, "FraxinusGPUBatcher.CullChunks", _cullChunksKernel,
                        (int)math.ceil(cpuVisCount / (float)k_threadsChunks));
                }

                CmdDispatchCullIndirect(cmd, "FraxinusGPUBatcher.CullInstances", instanceKernel, viewSet.visibleChunkCountBuffer);

                DispatchFinalizeDrawArgs(cmd, viewSet);
            }

            // signal Pass 1 is pending (if HZB active) - only for first split
            bool retestPending = hzbActive && _config.useHZBRetestPass;
            if (retestPending)
            {
                cam.buildVersionBeforeRetest = cam.hzbState?.buildVersion ?? 0;
                _hzbRetestContexts.Add(cameraId, cam);
            }

#if UNITY_EDITOR
            PublishFrozenCulling(cam);
            if (!retestPending && _currentCullingContext.splits != null && _currentCullingContext.splits.Count > 0)
            {
                RequestCameraReadback(cmd, cam.splits[0].viewSet, cameraId);
                DispatchDebugSphereCompaction(cmd, _currentCullingContext.splits[0].viewSet);
            }
#endif

            // return instance to pool if no Phase1 pending
            if (!retestPending)
                ReleaseCameraCullingContext(_currentCullingContext);
        }

        /// <summary>
        /// Re-culls the first split against the current-frame HZB after the full depth prepass.
        /// Depth priming remains valid because phase zero included every candidate in that prepass.
        /// </summary>
        internal void ExecuteDeferredCullingPhase1(CommandBuffer cmd, ViewID cameraId,
            bool skipHZBTextureBinding = false, RenderTargetIdentifier? visibilityTexture = null, int visibilityWidthShift = 0)
        {
            if (!_hzbRetestContexts.Remove(cameraId, out var retainedContext)) return;
            try
            {
                if (_cullingShader == null || !_gpuCullingReady)
                    return;

                if (!_config.useHZBRetestPass) return;

                if (retainedContext.splits == null || retainedContext.splits.Count == 0) return;
                var viewSet = retainedContext.splits[0].viewSet;
                if (viewSet == null) return;
                int instanceKernel = GetCameraInstanceCullKernel(visibilityTexture.HasValue);

                var hzbState = retainedContext.hzbState;
                // A skipped depth build leaves phase zero's frustum-visible instances available.
                if (hzbState == null || !hzbState.hzbValid || hzbState.hzbAtlas == null ||
                    hzbState.buildVersion == retainedContext.buildVersionBeforeRetest)
                    return;

                var fadeBuffer = retainedContext.fadeState?.fadeStateBuffer;
                if (fadeBuffer == null)
                    return;

                // Shadow or another camera may have changed the shader's camera uniforms.
                BindCameraCullingUniforms(cmd, retainedContext);
                BindCullingInputs(cmd, _cullChunksKernel, instanceKernel);

                // Phase 0 may have processed several splits. Restore this split's outputs
                // instead of inheriting whichever split last bound the compute shader.
                cmd.SetComputeBufferParam(_cullingShader, _cullChunksKernel, s_idVisibleChunks, viewSet.visibleChunksBuffer);
                cmd.SetComputeBufferParam(_cullingShader, _cullChunksKernel, s_idVisibleChunkCount, viewSet.visibleChunkCountBuffer);
                cmd.SetComputeBufferParam(_cullingShader, instanceKernel, s_idDrawBuckets, viewSet.drawBucketBuffer);
                BindCameraVisibilityOutput(cmd, instanceKernel, viewSet, visibilityTexture, visibilityWidthShift);
                cmd.SetComputeBufferParam(_cullingShader, instanceKernel, s_idVisibleChunks, viewSet.visibleChunksBuffer);
                cmd.SetComputeBufferParam(_cullingShader, instanceKernel, s_idFadeStates, fadeBuffer);

                // reset draw bucket counts, indirect args, and counters
                DispatchResetCullingState(cmd, viewSet.drawBucketBuffer, viewSet.indirectArgsBuffer,
                    viewSet.visibleChunkCountBuffer,
                    _bucketCount, _drawCommandCount);

                // enable HZB keyword for Phase1 + bind current-frame HZB
                cmd.EnableKeyword(_cullingShader, _hzbEnabledKeyword);
#if UNITY_EDITOR
                hzbState.lastCull = EditorHZBCull.Retest;
#endif
                cmd.SetComputeFloatParam(_cullingShader, s_idHzbPixelExpansion, 0f); // current frame, no temporal mismatch
                cmd.SetComputeFloatParam(_cullingShader, s_idHzbTranslationScale, 0f);
                cmd.SetComputeMatrixParam(_cullingShader, s_idViewProjMatrix, retainedContext.viewProjMatrix);
                cmd.SetComputeVectorParam(_cullingShader, s_idFacingDirWorldSpace, retainedContext.facingDir);
                cmd.SetComputeVectorParam(_cullingShader, s_idRadialDirWorldSpace, retainedContext.radialDir);
                cmd.SetComputeVectorParam(_cullingShader, s_idHzbCameraPosition, retainedContext.hzbCameraPosition);

                if (!skipHZBTextureBinding)
                {
                    cmd.SetComputeTextureParam(_cullingShader, _cullChunksKernel, s_idHzbTexture, hzbState.hzbAtlas);
                    cmd.SetComputeTextureParam(_cullingShader, instanceKernel, s_idHzbTexture, hzbState.hzbAtlas);
                }
                BindHZBAtlasUniforms(cmd, _cullingShader, hzbState);

                // re-bind compacted CPU-visible chunk input (different CommandBuffer from Phase 0).
                int cpuVisCount = retainedContext.splits[0].cpuVisibleChunkCount;
                if (cpuVisCount > 0 && _cpuVisibleChunkIdsBuffer != null)
                    cmd.SetBufferData(_cpuVisibleChunkIdsBuffer, viewSet.cpuVisibleChunkIds, 0, 0, cpuVisCount);
                cmd.SetComputeBufferParam(_cullingShader, _cullChunksKernel, s_idCpuVisibleChunkIds, _cpuVisibleChunkIdsBuffer);
                cmd.SetComputeIntParam(_cullingShader, s_idCpuVisibleChunkCount, cpuVisCount);

                // re-dispatch: CullChunks -> CullInstances -> FinalizeDrawArgs
#if DEBUG
                cmd.BeginSample("FraxinusGPUBatcher.CullChunks_Phase1");
#endif
                DispatchSafe(cmd, _cullingShader, _cullChunksKernel,
                    (int)math.ceil(cpuVisCount / (float)k_threadsChunks));
#if DEBUG
                cmd.EndSample("FraxinusGPUBatcher.CullChunks_Phase1");
#endif

#if DEBUG
                cmd.BeginSample("FraxinusGPUBatcher.CullInstances_Phase1");
#endif
                cmd.DispatchCompute(_cullingShader, instanceKernel, viewSet.visibleChunkCountBuffer, 0u);
#if DEBUG
                cmd.EndSample("FraxinusGPUBatcher.CullInstances_Phase1");
#endif

                DispatchFinalizeDrawArgs(cmd, viewSet);

#if UNITY_EDITOR
                DispatchDebugSphereCompaction(cmd, viewSet);
#endif
            }
            finally
            {
#if UNITY_EDITOR
                // The depth prepass used phase-zero args. Report the args that opaque draws
                // will consume, including the phase-zero fallback if the retest was skipped.
                if (retainedContext.splits != null && retainedContext.splits.Count > 0 && retainedContext.splits[0].viewSet != null)
                    RequestCameraReadback(cmd, retainedContext.splits[0].viewSet, cameraId);
#endif
                ReleaseCameraCullingContext(retainedContext);
            }
        }

        private void ReleaseCameraCullingContext(CameraCullingContext context)
        {
            if (context.frustumPlanes != null)
            {
                _planeArrayPool.Push(context.frustumPlanes);
                context.frustumPlanes = null;
            }
            _deferredCameraPool.Push(context);
        }

        private void CancelPendingHZBRetest()
        {
            foreach (var context in _hzbRetestContexts.Values)
                ReleaseCameraCullingContext(context);
            _hzbRetestContexts.Clear();
        }

        private readonly Dictionary<ViewID, CameraCullingContext> _hzbRetestContexts = new();

        private void BindCameraCullingUniforms(CommandBuffer cmd, CameraCullingContext camera)
        {
            cmd.SetComputeIntParam(_cullingShader, s_idMergeCameraFadeBuckets, usesIndirectBackend ? 1 : 0);
            cmd.SetComputeVectorArrayParam(_cullingShader, s_idFrustumPlanes, camera.frustumPlanes);
            cmd.SetComputeFloatParam(_cullingShader, s_idLodBias, camera.lodBias);
            cmd.SetComputeFloatParam(_cullingShader, s_idScreenRatioScale, camera.screenRatioScale);
            cmd.SetComputeFloatParam(_cullingShader, s_idCrossFadeWidth, _config.debugDisableCrossfade ? 0f : 1f);
            cmd.SetComputeIntParam(_cullingShader, s_idIsOrthographic, camera.isOrthographic ? 1 : 0);
            cmd.SetComputeFloatParam(_cullingShader, s_idOrthoSize, camera.orthoSize);
            cmd.SetComputeIntParam(_cullingShader, s_idAnimatedCrossfadeMode, (int)_config.animatedCrossfadeMode);
            cmd.SetComputeVectorParam(_cullingShader, s_idCameraPosition, camera.cameraPosition);
            cmd.SetComputeFloatParam(_cullingShader, s_idCameraHalfFOV, camera.cameraHalfFOV);
            cmd.SetComputeIntParam(_cullingShader, s_idBucketCount, _bucketCount);
        }

        /// <summary>
        /// Reset bucket instanceCounts, indirect args instanceCounts, and counter buffer
        /// in a single dispatch. Replaces CopyBufferx2 + ResetCounter (3 dispatches -> 1).
        /// </summary>
        private void DispatchResetCullingState(CommandBuffer cmd,
            GraphicsBuffer bucketBuffer, GraphicsBuffer argsBuffer,
            GraphicsBuffer counterBuffer,
            int bucketCount, int drawCommandCount,
            int initialVisibleCount = 0)
        {
            int k = _resetCullingStateKernel;
            cmd.SetComputeBufferParam(_cullingShader, k, s_idDrawBuckets, bucketBuffer);
            cmd.SetComputeBufferParam(_cullingShader, k, s_idIndirectArgs, argsBuffer);
            cmd.SetComputeBufferParam(_cullingShader, k, s_idCounterBuffer, counterBuffer);
            cmd.SetComputeIntParam(_cullingShader, s_idBucketCount, bucketCount);
            cmd.SetComputeIntParam(_cullingShader, s_idDrawCommandCount, drawCommandCount);
            cmd.SetComputeIntParam(_cullingShader, s_idInitialVisibleCount, initialVisibleCount);

            int groups = (int)math.ceil(math.max(bucketCount, drawCommandCount) / (float)k_threadsReset);
            groups = math.max(groups, 1);

            CmdDispatchCull(cmd, "FraxinusGPUBatcher.ResetCullingState", k, groups);
        }

        /// <summary>
        /// Dispatch FinalizeDrawArgs kernel. Used by both Pass 0 and Pass 1.
        /// </summary>
        private void DispatchFinalizeDrawArgs(CommandBuffer cmd, CullingBufferSet viewSet)
        {
            cmd.SetComputeBufferParam(_cullingShader, _finalizeDrawArgsKernel, s_idArgsToBucket, _argsToBucketBuffer);
            cmd.SetComputeBufferParam(_cullingShader, _finalizeDrawArgsKernel, s_idDrawBuckets, viewSet.drawBucketBuffer);
            cmd.SetComputeBufferParam(_cullingShader, _finalizeDrawArgsKernel, s_idIndirectArgs, viewSet.indirectArgsBuffer);

            int totalCameraCmds = _drawCommandCount;
            cmd.SetComputeIntParam(_cullingShader, s_idDrawCommandCount, totalCameraCmds);
#if ENABLE_VR_MODULE
            int instanceMultiplierShift = (UnityEngine.XR.XRSettings.enabled && !SystemInfo.supportsMultiview) ? 1 : 0;
            cmd.SetComputeIntParam(_cullingShader, s_idInstanceMultiplierShift, instanceMultiplierShift);
#endif
#if DEBUG
            cmd.BeginSample("FraxinusGPUBatcher.FinalizeDrawArgs");
#endif
            DispatchSafe(cmd, _cullingShader, _finalizeDrawArgsKernel,
                (int)math.ceil(totalCameraCmds / (float)k_threadsFinalize));
#if DEBUG
            cmd.EndSample("FraxinusGPUBatcher.FinalizeDrawArgs");
#endif
        }

        #endregion
    }
}
