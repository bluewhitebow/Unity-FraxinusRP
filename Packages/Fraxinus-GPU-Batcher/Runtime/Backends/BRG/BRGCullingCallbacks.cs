using System;
using System.Runtime.CompilerServices;
using Unity.Collections;
using Unity.Collections.LowLevel.Unsafe;
using Unity.Jobs;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;
using Fraxinus.GPUBatcher.Rendering;
using BatchDrawCommandIndirect = Fraxinus.GPUBatcher.Rendering.BatchDrawCommandIndirect;

#if UNITY_6000_4_OR_NEWER
using ViewID = UnityEngine.EntityId;
#else
using ViewID = System.Int32;
#endif

namespace Fraxinus.GPUBatcher
{
    public partial class GPUBatcherRenderer
    {
        // Reuse per-view CPU submission data; only a native backend may allocate BRG-owned output.
        private static void EnsureIndirectSubmissionCapacity(CullingBufferSet viewSet, int cmdCount, int rangeCount)
        {
            cmdCount = math.max(1, cmdCount);
            rangeCount = math.max(1, rangeCount);
            if (!viewSet.cpuDrawCommands.IsCreated || viewSet.cpuDrawCommands.Length < cmdCount)
            {
                viewSet.cpuDrawCommands.DisposeIfCreated();
                viewSet.cpuDrawCommands = new NativeArray<BatchDrawCommandIndirect>(cmdCount, Allocator.Persistent);
            }
            if (!viewSet.cpuDrawRanges.IsCreated || viewSet.cpuDrawRanges.Length < rangeCount)
            {
                viewSet.cpuDrawRanges.DisposeIfCreated();
                viewSet.cpuDrawRanges = new NativeArray<BatchDrawRange>(rangeCount, Allocator.Persistent);
            }
        }

        /// <summary>
        /// Deferred path: extract all needed values from BatchCullingContext (ref struct),
        /// schedule frustum/distance chunk jobs, and copy template buffers. Returns job handle to Unity.
        /// Native baked occlusion is applied after the same camera Cull completes.
        /// Compute dispatches happen later in ExecuteDeferredCulling, which calls .Complete() explicitly.
        /// </summary>
        private JobHandle CacheCameraCullingContext(in BatchCullingContext cullingContext, CullingBufferSet viewSet, ViewID cameraId, in CameraRenderData camData)
        {
            int planeCount = math.min(cullingContext.cullingPlanes.Length, 6);
            for (int i = 0; i < planeCount; ++i)
                _cachedFrustumPlanes[i] = ToPlaneVector(cullingContext.cullingPlanes[i]);
            Array.Clear(_cachedFrustumPlanes, planeCount, 6 - planeCount);
            return ScheduleCameraCulling(cullingContext.lodParameters, (uint)cullingContext.cullingLayerMask,
                viewSet, cameraId, camData);
        }


        private unsafe JobHandle OnPerformCulling(
            BatchRendererGroup rendererGroup,
            BatchCullingContext cullingContext,
            BatchCullingOutput cullingOutput,
            IntPtr userContext)
        {
#if UNITY_6000_0_OR_NEWER
            cullingOutput.customCullingResult[0] = IntPtr.Zero;
#endif

            if (!_gpuCullingReady || _batchSlotHWM == 0)
                return default;

            if (cullingContext.viewType == BatchCullingViewType.Camera &&
                GPUBatcherSpeedTreeWindBridge.IsCaptureCamera(GPUBatcherHelpers.GetViewID(cullingContext.viewID)))
                return default;

            if (cullingContext.viewType == BatchCullingViewType.Camera)
            {
                return OnPerformCullingCamera(cullingContext, cullingOutput);
            }
            else if (cullingContext.viewType == BatchCullingViewType.Light)
            {
                return OnPerformCullingShadow(cullingContext, cullingOutput);
            }
#if UNITY_EDITOR
            else if (cullingContext.viewType == BatchCullingViewType.Picking
                  || cullingContext.viewType == BatchCullingViewType.SelectionOutline)
            {
                return OnPerformCullingPicking(cullingContext, cullingOutput);
            }
#endif

            // unknown view type
            return default;
        }

        private unsafe JobHandle OnPerformCullingCamera(
            BatchCullingContext cullingContext,
            BatchCullingOutput cullingOutput)
        {
            ViewID viewID = GPUBatcherHelpers.GetViewID(cullingContext.viewID);
            bool hasCamData = _cameraRenderData.TryGetValue(viewID, out var camData);
#if UNITY_EDITOR
            // Even an empty or masked view must not leave the preceding camera's
            // role/context active for the next shadow cull.
            _currentCullingContext = null;
            _activeCullingCameraId = viewID;
            _activeCullingCameraData = camData;
            _replayingFrozenCulling = false;
            bool isReferenceCamera = camData.referenceCameraId != default && camData.referenceCameraId == viewID;
            if (!_config.debugVisualizeCullingInSceneView || camData.referenceCameraId == default ||
                camData.referenceCameraId != _frozenReferenceCameraId ||
                (_sceneViewCameraBufferSet != null && _sceneViewCameraBufferSet.generation != _bufferPoolGeneration))
                InvalidateFrozenCulling();
            if (_config.debugVisualizeCullingInSceneView && isReferenceCamera)
            {
                _frozenReferenceCameraId = camData.referenceCameraId;
                _frozenCullingValid = false;
                _sceneViewShadowCount = 0;
            }
#endif
            if (!_chunkSystemInitialized || _allocatedCount == 0 ||
                !_cameraDrawCommandTemplate.IsCreated || !_cameraIndirectArgsTemplate.IsCreated ||
                _drawCommandCount == 0 || cullingContext.cullingLayerMask == 0)
                return default;

            bool isDeferred = _deferredCullingCameras.Contains(viewID);

            // look up per-camera SRP data (populated in OnBeginCameraRendering)
            // non-SRP cameras (baked occlusion viz, etc.) won't have an entry - use defaults
            if (!hasCamData)
            {
                // ensure a fade state exists for this view
                if (!_viewFadeStates.TryGetValue(viewID, out var fadeState))
                    fadeState = CreateViewFadeState(viewID);
                camData = new CameraRenderData
                {
                    lodBias = 1.0f,
                    viewFadeState = fadeState,
                };
            }

#if UNITY_EDITOR
            // frozen scene view: emit draw commands from persistent scene view buffer set
            if (camData.isSceneView && !isReferenceCamera && CanReplayFrozenCulling(camData.referenceCameraId))
            {
                _deferredCullingCameras.Remove(viewID);
                _deferredUseHZB.Remove(viewID);
                _sceneViewShadowReplayIndex = 0;
                _replayingFrozenCulling = true;
                if (_config.debugDisableRendering) return default;
                EmitCameraDrawCommands(cullingOutput, _sceneViewCameraBufferSet);
                return default;
            }
#endif

            // acquire a per-view buffer set
            CullingBufferSet viewSet;
            JobHandle dependency = default;

#if UNITY_EDITOR
            if (_config.debugVisualizeCullingInSceneView && isReferenceCamera)
            {
                EnsureSceneViewCameraBufferSet();
                viewSet = _sceneViewCameraBufferSet;
            }
            else
#endif
            {
                viewSet = AcquireCameraBufferSet();
            }

            // compute dispatch
#if DEBUG
            // debugDisableCulling: skip GPU dispatches, reuse stale data from prior frame
            if (!_config.debugDisableCulling)
#endif
            {
                if (isDeferred)
                {
                    dependency = CacheCameraCullingContext(cullingContext, viewSet, viewID, camData);
#if UNITY_6000_0_OR_NEWER
                    cullingOutput.customCullingResult[0] = GPUBatcherHelpers.ViewIDToIntPtr(viewID);
#endif
                }
                else
                {
                    // non-SRP camera: sync fallback
                    dependency = CacheCameraCullingContext(cullingContext, viewSet, viewID, camData);
                    var cmd = CommandBufferPool.Get("GPUBatcher_SyncCull");
                    ExecuteDeferredCulling(cmd, viewID); // completes jobs + releases slots internally
                    Graphics.ExecuteCommandBuffer(cmd);
                    CommandBufferPool.Release(cmd);
#if UNITY_6000_0_OR_NEWER
                    cullingOutput.customCullingResult[0] = GPUBatcherHelpers.ViewIDToIntPtr(viewID);
#endif
                }
            }

#if DEBUG
            // debugDisableRendering: culling ran but skip draw command emission
            if (_config.debugDisableRendering)
                return dependency;
#endif

            EmitCameraDrawCommands(cullingOutput, viewSet);

            return dependency;
        }

#if UNITY_EDITOR
        // handles Picking and SelectionOutline view types: two-tier CPU cull, direct draw commands
        private unsafe JobHandle OnPerformCullingPicking(
            in BatchCullingContext cullingContext, BatchCullingOutput cullingOutput)
        {
            if (pickingEntries.Count == 0 || _batchSlots == null || _protoBatchSlots == null)
                return default;

            int planeCount = math.min(cullingContext.cullingPlanes.Length, 6);
            var planes = stackalloc Vector4[6];
            for (int i = 0; i < planeCount; i++)
            {
                var p = cullingContext.cullingPlanes[i];
                planes[i] = new Vector4(p.normal.x, p.normal.y, p.normal.z, p.distance);
            }

            float3 cameraPos = cullingContext.lodParameters.cameraPosition;

            // chunk visibility cache: 0=untested, 1=visible, 2=culled
            int hwm = _chunkHighWaterMark;
            var chunkVis = hwm <= 512 ? stackalloc byte[hwm] : new byte[hwm];
            for (int i = 0; i < hwm; i++) chunkVis[i] = 0;

            // max LOD0 submeshes per prototype, sizes the draw command allocation
            int maxLod0Submeshes = 1;
            for (int p = 0; p < _protoBatchSlots.Length; p++)
            {
                var sl = _protoBatchSlots[p];
                if (sl == null) continue;
                int lod0Count = 0;
                for (int s = 0; s < sl.Count; s++)
                    if (_batchSlots[sl[s]].lodLevel == 0) lod0Count++;
                if (lod0Count > maxLod0Submeshes) maxLod0Submeshes = lod0Count;
            }

            int maxDraws = pickingEntries.Count * maxLod0Submeshes;
            var drawCommands = (BatchCullingOutputDrawCommands*)cullingOutput.drawCommands.GetUnsafePtr();

            drawCommands->drawCommands = (BatchDrawCommand*)UnsafeUtility.Malloc(
                maxDraws * UnsafeUtility.SizeOf<BatchDrawCommand>(),
                UnsafeUtility.AlignOf<BatchDrawCommand>(), Allocator.TempJob);
            drawCommands->visibleInstances = (int*)UnsafeUtility.Malloc(
                maxDraws * sizeof(int), sizeof(int), Allocator.TempJob);
            drawCommands->drawRanges = (BatchDrawRange*)UnsafeUtility.Malloc(
                UnsafeUtility.SizeOf<BatchDrawRange>(),
                UnsafeUtility.AlignOf<long>(), Allocator.TempJob);
            #if UNITY_6000_3_OR_NEWER
            drawCommands->drawCommandPickingEntityIds = (EntityId*)UnsafeUtility.Malloc(
                maxDraws * UnsafeUtility.SizeOf<EntityId>(),
                UnsafeUtility.AlignOf<EntityId>(), Allocator.TempJob);
            #else
            drawCommands->drawCommandPickingInstanceIDs = (int*)UnsafeUtility.Malloc(
                maxDraws * sizeof(int), sizeof(int), Allocator.TempJob);
        #endif

            int emitted = 0;
            bool hasSlotProto = _slotProtoIndex.IsCreated;
            foreach (var kvp in pickingEntries)
            {
                int globalSlot = kvp.Key;
                var entry = kvp.Value;

                // -1=empty, <=-2=disabled, both invisible to GPU
                if (!hasSlotProto || globalSlot < 0 || globalSlot >= _slotProtoIndex.Length) continue;
                int protoIdx = _slotProtoIndex[globalSlot];
                if (protoIdx < 0) continue;
                if (_prototypeVacant != null && protoIdx < _prototypeVacant.Length && _prototypeVacant[protoIdx])
                    continue;

                int poolIdx = globalSlot / k_poolSize;
                int chunkId = -1;
                if (_poolToChunk.IsCreated && poolIdx >= 0 && poolIdx < _poolToChunk.Length)
                    chunkId = _poolToChunk[poolIdx];

                // tier 1: chunk poolCount + AABB frustum cull
                if (chunkId >= 0 && chunkId < hwm)
                {
                    if (chunkVis[chunkId] == 0)
                        chunkVis[chunkId] = (_chunks[chunkId].poolCount > 0 && ChunkPassesFrustum(chunkId, planes, planeCount))
                            ? (byte)1 : (byte)2;
                    if (chunkVis[chunkId] == 2) continue;
                }

                // tier 2: per-instance distance + sphere frustum cull
                if (entry.transform != null)
                {
                    float3 pos = entry.transform.position;

                    if (chunkId >= 0 && chunkId < hwm)
                    {
                        float cullDistSq = _chunks[chunkId].instanceCullDistanceSq;
                        if (cullDistSq < float.MaxValue)
                        {
                            float3 toCam = pos - cameraPos;
                            if (math.dot(toCam, toCam) > cullDistSq) continue;
                        }
                    }

                    float radius = (_protoBoundsRadius.IsCreated && protoIdx < _protoBoundsRadius.Length)
                        ? _protoBoundsRadius[protoIdx] * math.cmax(math.abs((float3)entry.transform.lossyScale))
                        : 1f;
                    if (!SpherePassesFrustum(pos, radius, planes, planeCount))
                        continue;
                }

                if (protoIdx >= _protoBatchSlots.Length) continue;
                var slots = _protoBatchSlots[protoIdx];
                if (slots == null || slots.Count == 0) continue;

                // emit one draw command per LOD0 submesh
                for (int s = 0; s < slots.Count; s++)
                {
                    var batch = _batchSlots[slots[s]];
                    if (batch.lodLevel != 0) continue;

                    drawCommands->visibleInstances[emitted] = globalSlot;
                    drawCommands->drawCommands[emitted] = new BatchDrawCommand
                    {
                        batchID = batch.batchID,
                        meshID = batch.meshID,
                        materialID = batch.materialID,
                        submeshIndex = (ushort)batch.submeshIndex,
                        visibleOffset = (uint)emitted,
                        visibleCount = 1,
                        splitVisibilityMask = 0x1,
                        flags = BatchDrawCommandFlags.None,
                        sortingPosition = 0
                    };
                    #if UNITY_6000_3_OR_NEWER
                    drawCommands->drawCommandPickingEntityIds[emitted] = entry.entityId;
                    #else
                    drawCommands->drawCommandPickingInstanceIDs[emitted] = entry.entityId;
                #endif

                    emitted++;
                }
            }

            drawCommands->drawCommandCount = emitted;
#if UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER
            drawCommands->indirectDrawCommandCount = 0;
#endif
            drawCommands->visibleInstanceCount = emitted;

            drawCommands->drawRangeCount = 1;
            drawCommands->drawRanges[0] = new BatchDrawRange
            {
#if UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER
                drawCommandsType = BatchDrawCommandType.Direct,
#endif
                drawCommandsBegin = 0,
                drawCommandsCount = (uint)emitted,
                filterSettings = new BatchFilterSettings
                {
                    renderingLayerMask = 0xffffffff,
                    layer = 0,
                    motionMode = MotionVectorGenerationMode.Camera,
                    shadowCastingMode = ShadowCastingMode.Off,
                    receiveShadows = false,
                    staticShadowCaster = false,
                    allDepthSorted = false
                }
            };
#if UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER
            drawCommands->indirectDrawCommands = null;
#endif
            drawCommands->instanceSortingPositions = null;
            drawCommands->instanceSortingPositionFloatCount = 0;

            return default;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private unsafe bool ChunkPassesFrustum(int chunkId, Vector4* planes, int planeCount)
        {
            var bounds = _chunks[chunkId].bounds;
            var center = bounds.center;
            var ext = bounds.extents;

            for (int i = 0; i < planeCount; i++)
            {
                var pl = planes[i];
                float r = ext.x * math.abs(pl.x) + ext.y * math.abs(pl.y) + ext.z * math.abs(pl.z);
                float d = pl.x * center.x + pl.y * center.y + pl.z * center.z + pl.w;
                if (d + r < 0f) return false;
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static unsafe bool SpherePassesFrustum(float3 center, float radius, Vector4* planes, int planeCount)
        {
            for (int i = 0; i < planeCount; i++)
            {
                var pl = planes[i];
                float d = pl.x * center.x + pl.y * center.y + pl.z * center.z + pl.w;
                if (d + radius < 0f) return false;
            }
            return true;
        }
#endif

        private unsafe void EmitCameraDrawCommands(BatchCullingOutput cullingOutput, CullingBufferSet viewSet)
        {
#if UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER
            int totalCmdCount = _drawCommandCount;
            bool hasRanges = _cameraDrawRangeTemplate.IsCreated && _cameraDrawRangeCount > 0;
            int totalRangeCount = hasRanges ? _cameraDrawRangeCount : 1;
            EnsureIndirectSubmissionCapacity(viewSet, totalCmdCount, totalRangeCount);
            var commands = (BatchDrawCommandIndirect*)viewSet.cpuDrawCommands.GetUnsafePtr();
            var ranges = (BatchDrawRange*)viewSet.cpuDrawRanges.GetUnsafePtr();

            // Copy templates and patch per-view buffer handles before crossing the submission boundary.
            UnsafeUtility.MemCpy(commands, _cameraDrawCommandTemplate.GetUnsafeReadOnlyPtr(),
                totalCmdCount * UnsafeUtility.SizeOf<BatchDrawCommandIndirect>());
            var visHandle = viewSet.visibilityBuffer.bufferHandle;
            var argsHandle = viewSet.indirectArgsBuffer.bufferHandle;
            for (int i = 0; i < totalCmdCount; i++)
            {
                commands[i].visibleInstancesBufferHandle = visHandle;
                commands[i].indirectArgsBufferHandle = argsHandle;
            }

            if (hasRanges)
            {
                UnsafeUtility.MemCpy(ranges, _cameraDrawRangeTemplate.GetUnsafeReadOnlyPtr(),
                    _cameraDrawRangeCount * UnsafeUtility.SizeOf<BatchDrawRange>());
            }
            else
            {
                ranges[0] = DefaultDrawRange(totalCmdCount, shadow: false);
            }

            BRGIndirectSubmission.TrySubmit(in cullingOutput, new(commands, totalCmdCount), new(ranges, totalRangeCount));
#endif
        }

        private static BatchDrawRange DefaultDrawRange(int commandCount, bool shadow) => new()
        {
            drawCommandsCount = (uint)commandCount,
            filterSettings = new BatchFilterSettings
            {
                renderingLayerMask = uint.MaxValue,
                motionMode = MotionVectorGenerationMode.Camera,
                shadowCastingMode = shadow ? ShadowCastingMode.On : ShadowCastingMode.Off,
                receiveShadows = !shadow
            }
        };

        private unsafe JobHandle OnPerformCullingShadow(
            BatchCullingContext cullingContext,
            BatchCullingOutput cullingOutput)
        {
            if (!_chunkSystemInitialized || _allocatedCount == 0 ||
                !_shadowDrawCommandTemplate.IsCreated || !_shadowIndirectArgsTemplate.IsCreated ||
                _shadowDrawCommandCount == 0 || cullingContext.cullingLayerMask == 0)
                return default;

#if UNITY_EDITOR
            // frozen scene view: emit shadow draw commands from persistent scene view sets
            if (_replayingFrozenCulling)
            {
                if (_activeCullingCameraData.isSceneView &&
                    CanReplayFrozenCulling(_activeCullingCameraData.referenceCameraId) &&
                    _sceneViewShadowReplayIndex < _sceneViewShadowCount)
                {
                    var frozenShadowSet = _sceneViewShadowBufferSets[_sceneViewShadowReplayIndex++];
                    if (IsCurrentCullingBuffer(frozenShadowSet) && !_config.debugDisableRendering)
                        EmitShadowDrawCommands(cullingContext, cullingOutput, frozenShadowSet);
                }
                // No camera context was created for a replay view. Never borrow
                // a preceding camera's fade/HZB state for uncaptured shadow views.
                return default;
            }
#endif
            if (_currentCullingContext == null) return default;

            // acquire a per-view shadow buffer set
            CullingBufferSet shadowSet;
#if UNITY_EDITOR
            if (_config.debugVisualizeCullingInSceneView && _activeCullingCameraData.referenceCameraId != default &&
                _activeCullingCameraId == _activeCullingCameraData.referenceCameraId &&
                _currentCullingContext.cameraId == _activeCullingCameraId)
                shadowSet = EnsureSceneViewShadowBufferSet(_sceneViewShadowCount++);
            else
#endif
                shadowSet = AcquireShadowBufferSet();

#if DEBUG
            // debugDisableCulling: skip GPU dispatches, reuse stale data from prior frame
            if (!_config.debugDisableCulling)
#endif
            {
                // on skip, zero the pooled args so the unconditional emit doesn't draw a prior render's shadow counts
                if (!RunShadowCulling(cullingContext, shadowSet)
                    && shadowSet.indirectArgsBuffer != null
                    && _shadowIndirectArgsTemplate.IsCreated && _shadowIndirectArgsTemplate.Length > 0)
                    shadowSet.indirectArgsBuffer.SetData(_shadowIndirectArgsTemplate, 0, 0,
                        math.min(_shadowIndirectArgsTemplate.Length, shadowSet.indirectArgsBuffer.count));
            }

#if DEBUG
            // debugDisableRendering: culling ran but skip draw command emission
            if (_config.debugDisableRendering)
                return default;
#endif

            EmitShadowDrawCommands(cullingContext, cullingOutput, shadowSet);
            return default;
        }

        private unsafe void EmitShadowDrawCommands(
            BatchCullingContext cullingContext,
            BatchCullingOutput cullingOutput,
            CullingBufferSet shadowSet)
        {
#if UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER
            int totalCmdCount = _shadowDrawCommandCount;

            // determine cascade count for this light
            int cascadeCount = math.max(1, math.min(cullingContext.cullingSplits.Length, _shadowSplitCapacity));

            // per-proto cascade limits are directional-only; point/spot faces ignore them
            bool applyProtoCascadeLimit = true;
            if (cullingContext.cullingSplits.Length > 0)
            {
                var m0 = cullingContext.cullingSplits[0].cullingMatrix;
                applyProtoCascadeLimit = m0[15] == 1f && m0[11] == 0f && m0[7] == 0f && m0[3] == 0f;
            }

            bool hasRanges = _shadowDrawRangeTemplate.IsCreated && _shadowDrawRangeCount > 0;
            int maxRanges = hasRanges ? _shadowDrawRangeCount : 1;
            EnsureIndirectSubmissionCapacity(shadowSet, totalCmdCount, maxRanges);
            var ranges = (BatchDrawRange*)shadowSet.cpuDrawRanges.GetUnsafePtr();
            int emittedRangeCount = 0;
            int cmdIdx = 0;

            // combined camera+light layer mask
            ulong cullingLayerMask = cullingContext.cullingLayerMask;

            // per-view buffer handles
            var visHandle = shadowSet.visibilityBuffer.bufferHandle;
            var argsHandle = shadowSet.indirectArgsBuffer.bufferHandle;
            var templatePtr = (BatchDrawCommandIndirect*)_shadowDrawCommandTemplate.GetUnsafeReadOnlyPtr();
            var filterPtr = (ShadowCommandFilterInfo*)_shadowCommandFilterInfo.GetUnsafeReadOnlyPtr();
            var outPtr = (BatchDrawCommandIndirect*)shadowSet.cpuDrawCommands.GetUnsafePtr();

            for (int r = 0; r < maxRanges; r++)
            {
                // Without layer-sorted templates, process all commands as one unfiltered range.
                var range = hasRanges ? _shadowDrawRangeTemplate[r] : DefaultDrawRange(totalCmdCount, shadow: true);
                if (hasRanges && (cullingLayerMask & (1UL << range.filterSettings.layer)) == 0)
                    continue;

                int rangeBegin = cmdIdx;
                int srcBegin = (int)range.drawCommandsBegin;
                int srcEnd = srcBegin + (int)range.drawCommandsCount;
                for (int i = srcBegin; i < srcEnd; i++)
                {
                    var filter = filterPtr[i];

                    int cascadeLimit = applyProtoCascadeLimit ? math.min(cascadeCount, filter.protoMaxCascades) : cascadeCount;
                    if (filter.cascadeIndex >= cascadeLimit)
                        continue;

                    outPtr[cmdIdx] = templatePtr[i];
                    outPtr[cmdIdx].splitVisibilityMask = (ushort)(1 << filter.cascadeIndex);
                    outPtr[cmdIdx].visibleInstancesBufferHandle = visHandle;
                    outPtr[cmdIdx].indirectArgsBufferHandle = argsHandle;
                    cmdIdx++;
                }

                if (cmdIdx == rangeBegin) continue;
                range.drawCommandsBegin = (uint)rangeBegin;
                range.drawCommandsCount = (uint)(cmdIdx - rangeBegin);
                ranges[emittedRangeCount++] = range;
            }

            // BRG receives one empty range when every command was filtered out.
            if (emittedRangeCount == 0)
            {
                ranges[0] = DefaultDrawRange(0, shadow: true);
                emittedRangeCount = 1;
            }
            BRGIndirectSubmission.TrySubmit(in cullingOutput, new(outPtr, cmdIdx), new(ranges, emittedRangeCount));
#endif
        }

    }
}
