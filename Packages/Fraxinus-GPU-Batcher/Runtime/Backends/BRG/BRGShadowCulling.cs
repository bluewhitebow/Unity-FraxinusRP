using System;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Rendering;

namespace Fraxinus.GPUBatcher
{
    public partial class GPUBatcherRenderer
    {
        // returns true only if shadow culling actually ran (filled the indirect args); false on any skip
        private bool RunShadowCulling(BatchCullingContext cullingContext, CullingBufferSet shadowSet)
        {
#if DEBUG
            using var _sc = s_markerShadowCulling.Auto();
#endif
            if (_cullingShader == null || !_gpuCullingReady)
                return false;

            // determine cascade count and extract planes
            int cascadeCount = cullingContext.cullingSplits.Length;

            // ortho culling matrix = directional; spot/point are perspective
            bool isOrthoLight = false;
            if (cascadeCount > 0)
            {
                var m0 = cullingContext.cullingSplits[0].cullingMatrix;
                isOrthoLight = m0[15] == 1f && m0[11] == 0f && m0[7] == 0f && m0[3] == 0f;
            }
            int receiverCullPlaneCount = 0;

            // light-space cascade culling data (ReceiverSphereCuller port)
            float3x3 worldToLightRotation = float3x3.identity;
            int lfPlaneCount = 0;

            if (cascadeCount == 0)
            {
                // spot/point light - no explicit splits, use cullingPlanes directly
                cascadeCount = 1;
                _cascadePlaneCounts[0] = math.min(cullingContext.cullingPlanes.Length, 6);

                for (int p = 0; p < _cascadePlaneCounts[0]; p++)
                {
                    var plane = cullingContext.cullingPlanes[p];
                    _cascadePlanes[p] = new Vector4(plane.normal.x, plane.normal.y, plane.normal.z, plane.distance);
                }

                // no culling sphere for non-cascade lights
                _cascadeSpheres[0] = Vector4.zero;
                _cascadeBlendFactorValues[0] = 0f;

                // zero out unused cascade plane counts and spheres
                for (int c = 1; c < k_maxCascades; c++)
                {
                    _cascadePlaneCounts[c] = 0;
                    _cascadeSpheres[c] = Vector4.zero;
                    _cascadeBlendFactorValues[c] = 0f;
                }

                // no receiver planes for ReceiverSphereCuller (no cascades) - GPU falls through with all cascades visible
                lfPlaneCount = 0;
            }
            else
            {
                // directional light with cascades
                if (cascadeCount > _shadowSplitCapacity)
                    _pendingShadowSplitWiden = true;
                cascadeCount = math.min(cascadeCount, _shadowSplitCapacity);

                // light transform - worldToLightRotation for light-space capsule test
                // cullingContext.localToWorldMatrix is the light's local-to-world transform
                float4x4 ltw = (float4x4)cullingContext.localToWorldMatrix;
                float3x3 lightToWorldRotation = new float3x3(ltw.c0.xyz, ltw.c1.xyz, ltw.c2.xyz);
                worldToLightRotation = math.transpose(lightToWorldRotation);

                for (int c = 0; c < cascadeCount; c++)
                {
                    var split = cullingContext.cullingSplits[c];
                    _cascadePlaneCounts[c] = math.min(split.cullingPlaneCount, 6);

                    for (int p = 0; p < _cascadePlaneCounts[c]; p++)
                    {
                        var plane = cullingContext.cullingPlanes[split.cullingPlaneOffset + p];
                        _cascadePlanes[c * 6 + p] = new Vector4(plane.normal.x, plane.normal.y, plane.normal.z, plane.distance);
                    }

                    // transform cascade sphere center to light space (ReceiverSphereCuller.Create port)
                    float3 centerWS = (float3)split.sphereCenter;
                    float3 centerLS = math.mul(worldToLightRotation, centerWS);
                    _cascadeSpheres[c] = new Vector4(centerLS.x, centerLS.y, centerLS.z, split.sphereRadius);
                    _cascadeBlendFactorValues[c] = split.cascadeBlendCullingFactor;
                }

                // zero out unused cascade plane counts and spheres
                for (int c = cascadeCount; c < k_maxCascades; c++)
                {
                    _cascadePlaneCounts[c] = 0;
                    _cascadeSpheres[c] = Vector4.zero;
                    _cascadeBlendFactorValues[c] = 0f;
                }

                // extract light-facing receiver planes (ReceiverPlanes.Create port)
                // only valid when multiple splits with valid spheres
                bool allSpheresValid = cascadeCount > 1;
                for (int c = 0; c < cascadeCount && allSpheresValid; c++)
                {
                    if (!(cullingContext.cullingSplits[c].sphereRadius > 0f))
                        allSpheresValid = false;
                }

                if (allSpheresValid)
                {
                    float3 lightDir = -ltw.c2.xyz; // negative Z axis of light = light direction
                    int receiverPlaneCount = cullingContext.receiverPlaneCount;
                    int receiverPlaneOffset = cullingContext.receiverPlaneOffset;
                    for (int i = 0; i < receiverPlaneCount && lfPlaneCount < k_maxLightFacingPlanes; i++)
                    {
                        var plane = cullingContext.cullingPlanes[receiverPlaneOffset + i];
                        if (Vector3.Dot(plane.normal, (Vector3)lightDir) >= 0f)
                        {
                            _lightFacingPlanes[lfPlaneCount] = new Vector4(
                                plane.normal.x, plane.normal.y, plane.normal.z, plane.distance);
                            lfPlaneCount++;
                        }
                    }
                }
                else if (isOrthoLight)
                {
                    // no valid spheres (single cascade): cull casters against receiver planes instead
                    float3 lightDir = -ltw.c2.xyz;
                    int rcvCount = cullingContext.receiverPlaneCount;
                    int rcvOffset = cullingContext.receiverPlaneOffset;
                    int planeSignBits = 0;

                    // pass 1: keep light-facing receiver planes
                    for (int i = 0; i < rcvCount; i++)
                    {
                        var plane = cullingContext.cullingPlanes[rcvOffset + i];
                        if (Vector3.Dot(plane.normal, (Vector3)lightDir) < 0f)
                        {
                            planeSignBits |= (1 << i);
                        }
                        else if (receiverCullPlaneCount < k_maxReceiverCullPlanes)
                        {
                            _receiverCullPlanes[receiverCullPlaneCount++] = new Vector4(
                                plane.normal.x, plane.normal.y, plane.normal.z, plane.distance);
                        }
                    }

                    // pass 2: silhouette edge planes, ortho variant (normal perpendicular to light dir)
                    if (rcvCount == 6)
                    {
                        for (int i = 0; i < rcvCount; i++)
                        {
                            for (int j = i + 1; j < rcvCount; j++)
                            {
                                if ((i / 2) == (j / 2)) continue; // same frustum axis pair
                                if ((((planeSignBits >> i) ^ (planeSignBits >> j)) & 1) == 0) continue; // same sign

                                var (idxA, idxB) = (((planeSignBits >> i) & 1) == 0) ? (i, j) : (j, i);
                                var pA = cullingContext.cullingPlanes[rcvOffset + idxA];
                                var pB = cullingContext.cullingPlanes[rcvOffset + idxB];

                                float4 eqA = new float4(pA.normal, pA.distance);
                                float4 eqB = new float4(pB.normal, pB.distance);

                                // Plucker line of plane intersection: m = d1*n2 - d2*n1, t = cross(n1, n2)
                                float3 m = eqA.w * eqB.xyz - eqB.w * eqA.xyz;
                                float3 t = math.cross(eqA.xyz, eqB.xyz);

                                // plane containing line with normal perpendicular to light dir
                                float3 normal = math.cross(t, lightDir);
                                float dist = -math.dot(m, lightDir);

                                float len = math.length(normal);
                                if (len > 1e-6f && receiverCullPlaneCount < k_maxReceiverCullPlanes)
                                {
                                    float invLen = 1f / len;
                                    _receiverCullPlanes[receiverCullPlaneCount++] = new Vector4(
                                        normal.x * invLen, normal.y * invLen, normal.z * invLen, dist * invLen);
                                }
                            }
                        }
                    }
                }
            }

            // extract perspective receiver cull planes for spot/point lights (ReceiverPlanes.Create port)
            // these tighten shadow frustum by rejecting casters whose shadows can't reach the camera
            if (!isOrthoLight)
            {
                int rcvCount = cullingContext.receiverPlaneCount;
                int rcvOffset = cullingContext.receiverPlaneOffset;

                if (rcvCount > 0)
                {
                    float3 lightPos = ((float4x4)cullingContext.localToWorldMatrix).c3.xyz;
                    int planeSignBits = 0;

                    // pass 1: classify receiver planes by light position (perspective test)
                    for (int i = 0; i < rcvCount; i++)
                    {
                        var plane = cullingContext.cullingPlanes[rcvOffset + i];
                        float distance = plane.GetDistanceToPoint((Vector3)lightPos);
                        if (distance < 0f)
                        {
                            planeSignBits |= (1 << i);
                        }
                        else if (receiverCullPlaneCount < k_maxReceiverCullPlanes)
                        {
                            _receiverCullPlanes[receiverCullPlaneCount++] = new Vector4(
                                plane.normal.x, plane.normal.y, plane.normal.z, plane.distance);
                        }
                    }

                    // pass 2: silhouette edge planes (only when 6 receiver planes = full frustum)
                    // pairs of frustum planes with opposing light-facing signs form silhouette edges
                    if (rcvCount == 6)
                    {
                        for (int i = 0; i < rcvCount; i++)
                        {
                            for (int j = i + 1; j < rcvCount; j++)
                            {
                                if ((i / 2) == (j / 2)) continue; // same frustum axis pair
                                if ((((planeSignBits >> i) ^ (planeSignBits >> j)) & 1) == 0) continue; // same sign

                                // consistent ordering: non-sign-bit (light-facing) plane first
                                var (idxA, idxB) = (((planeSignBits >> i) & 1) == 0) ? (i, j) : (j, i);
                                var pA = cullingContext.cullingPlanes[rcvOffset + idxA];
                                var pB = cullingContext.cullingPlanes[rcvOffset + idxB];

                                float4 eqA = new float4(pA.normal, pA.distance);
                                float4 eqB = new float4(pB.normal, pB.distance);

                                // Pl眉cker line of plane intersection: m = d1*n2 - d2*n1, t = cross(n1, n2)
                                float3 m = eqA.w * eqB.xyz - eqB.w * eqA.xyz;
                                float3 t = math.cross(eqA.xyz, eqB.xyz);

                                // plane containing line and point (perspective): n = m + cross(t, p), d = -dot(m, p)
                                float3 normal = m + math.cross(t, lightPos);
                                float dist = -math.dot(m, lightPos);

                                float len = math.length(normal);
                                if (len > 1e-6f && receiverCullPlaneCount < k_maxReceiverCullPlanes)
                                {
                                    float invLen = 1f / len;
                                    _receiverCullPlanes[receiverCullPlaneCount++] = new Vector4(
                                        normal.x * invLen, normal.y * invLen, normal.z * invLen, dist * invLen);
                                }
                            }
                        }
                    }
                }
            }

            // shadow LOD parameters from culling context (per-view, not Camera.main)
            var shadowLodParams = cullingContext.lodParameters;
            Vector3 shadowCameraPosition = shadowLodParams.cameraPosition;
            float shadowFov = shadowLodParams.fieldOfView;
            float shadowCameraHalfFOV = shadowFov > 0f ? math.tan(math.radians(shadowFov * 0.5f)) : 0.5f;
            bool shadowIsOrthographic = shadowLodParams.isOrthographic;
            float shadowOrthoSize = shadowLodParams.orthoSize;

            float shadowLodBias = _currentCullingContext.perCameraLodBias;

            // shadows always cull normally - frozen culling only affects camera visibility

            // shadow chunk culling

            if (_chunkSystemInitialized && _allocatedCount > 0 && _cullChunksShadowKernel >= 0 &&
                shadowSet.drawBucketBuffer != null && shadowSet.visibilityBuffer != null)
            {
                GraphicsBuffer shadowFade = _currentCullingContext?.fadeState?.fadeStateBuffer;
                if (shadowFade == null || !shadowFade.IsValid()) return false;

                if (_shadowActiveCount == 0 && !_shadowChunksRebuiltThisFrame) return false;

                // batch shadow culling dispatches into one CommandBuffer (DX12 UAV barriers)
                _cullingCmd.Clear();
                BindCullingInputs(_cullingCmd, _cullChunksShadowKernel, _cullInstancesShadowKernel);

                // dispatch pending fade state update before shadow culling - shadows run synchronously
                // but the deferred camera path hasn't executed yet, so _FadeStates are stale
                if (_currentCullingContext.shouldDispatchFade && _uploadShader != null)
                {
                    bool isPerProtoMode = _config.animatedCrossfadeMode == AnimatedCrossfadeMode.PerPrototype;
                    int activeKernel = isPerProtoMode
                        ? _updateFadeStatesPerPrototypeKernel
                        : _updateFadeStatesPerInstanceKernel;

                    if (activeKernel >= 0)
                    {
                        _cullingCmd.SetComputeVectorParam(_uploadShader, s_idCameraPosition, _currentCullingContext.cameraPosition);
                        _cullingCmd.SetComputeFloatParam(_uploadShader, s_idCameraHalfFOV, _currentCullingContext.cameraHalfFOV);
                        _cullingCmd.SetComputeFloatParam(_uploadShader, s_idScreenRatioScale, _currentCullingContext.screenRatioScale);
                        _cullingCmd.SetComputeFloatParam(_uploadShader, s_idLodBias, _currentCullingContext.lodBias);
                        _cullingCmd.SetComputeFloatParam(_uploadShader, s_idDeltaTime, _currentCullingContext.fadeState.deltaTime * _crossfadeTimeScale);
                        _cullingCmd.SetComputeIntParam(_uploadShader, s_idSkipIntermediateLODs, _config.skipIntermediateLODs ? 1 : 0);
                        _cullingCmd.SetComputeIntParam(_uploadShader, s_idAnimatedCrossfadeMode, (int)_config.animatedCrossfadeMode);
                        _cullingCmd.SetComputeIntParam(_uploadShader, s_idIsOrthographic, _currentCullingContext.isOrthographic ? 1 : 0);
                        _cullingCmd.SetComputeFloatParam(_uploadShader, s_idOrthoSize, _currentCullingContext.orthoSize);

                        int animatedPoolCount = _animatedCrossfadePools.Length;
                        if (animatedPoolCount > 0 && _animatedPoolsBuffer != null)
                        {
                            _cullingCmd.SetComputeIntParam(_uploadShader, s_idAnimatedPoolCount, animatedPoolCount);
                            _cullingCmd.SetComputeIntParam(_uploadShader, s_idSnapFadeStates, _currentCullingContext.shouldSnap ? 1 : 0);
                            BindFadeBuffers(_cullingCmd, activeKernel, shadowFade);
                            int animatedSlots = animatedPoolCount * k_poolSize;
                            int fadeGroups = UploadGroupCount(animatedSlots);
                            CmdDispatchUpload(_cullingCmd, isPerProtoMode ? "FraxinusGPUBatcher.UpdateFadeStatesProto" : "FraxinusGPUBatcher.UpdateFadeStatesInst",
                                activeKernel, fadeGroups);
                        }

                        _currentCullingContext.shouldDispatchFade = false;
                    }
                }

                // common shadow uniforms
                _cullingCmd.SetComputeIntParam(_cullingShader, s_idCascadeCount, cascadeCount);
                _cullingCmd.SetComputeIntParam(_cullingShader, s_idApplyCascadeLimits, isOrthoLight ? 1 : 0);

                // shadow caster occlusion vs the owning camera's prev-frame HZB (directional only)
                var shadowHzbState = (_config.shadowCasterOcclusion && isOrthoLight && isGPUOcclusionEnabled &&
                    _currentCullingContext != null && _currentCullingContext.useHZB)
                    ? _currentCullingContext.hzbState : null;
                bool shadowHZBTestable = shadowHzbState != null && shadowHzbState.hzbValid &&
                    shadowHzbState.prevDataValid && shadowHzbState.hzbAtlas != null;
#if UNITY_EDITOR
                if (_config.debugVisualizeCullingInSceneView)
                    shadowHZBTestable = false;
#endif
                if (shadowHZBTestable)
                {
                    _cullingCmd.EnableKeyword(_cullingShader, _hzbEnabledKeyword);

                    float cameraMotionPixels = 0f;
                    if (shadowHzbState.topMipHeight > 0)
                    {
                        float3 prevFwd = new float3(shadowHzbState.prevFacingDir.x, shadowHzbState.prevFacingDir.y, shadowHzbState.prevFacingDir.z);
                        float3 currFwd = new float3(_currentCullingContext.facingDir.x, _currentCullingContext.facingDir.y, _currentCullingContext.facingDir.z);
                        float cosAngle = math.clamp(math.dot(prevFwd, currFwd), -1f, 1f);
                        float verticalFOV = 2f * math.atan(_currentCullingContext.cameraHalfFOV);
                        if (verticalFOV > 0f)
                            cameraMotionPixels = math.acos(cosAngle) * shadowHzbState.topMipHeight / verticalFOV;
                    }

                    float hzbTranslationScale = 0f;
                    float3 prevPos = new float3(shadowHzbState.prevCameraPosition.x, shadowHzbState.prevCameraPosition.y, shadowHzbState.prevCameraPosition.z);
                    float3 currPos = new float3(_currentCullingContext.hzbCameraPosition.x, _currentCullingContext.hzbCameraPosition.y, _currentCullingContext.hzbCameraPosition.z);
                    float posDelta = math.length(currPos - prevPos);
                    if (posDelta > 0.001f && _currentCullingContext.cameraHalfFOV > 0f)
                        hzbTranslationScale = posDelta * shadowHzbState.topMipHeight / (2f * _currentCullingContext.cameraHalfFOV);

                    _cullingCmd.SetComputeFloatParam(_cullingShader, s_idHzbPixelExpansion, _config.hzbPixelExpansion + cameraMotionPixels);
                    _cullingCmd.SetComputeFloatParam(_cullingShader, s_idHzbTranslationScale, hzbTranslationScale);
                    _cullingCmd.SetComputeMatrixParam(_cullingShader, s_idViewProjMatrix, shadowHzbState.prevViewProjMatrix);
                    _cullingCmd.SetComputeVectorParam(_cullingShader, s_idFacingDirWorldSpace, shadowHzbState.prevFacingDir);
                    _cullingCmd.SetComputeVectorParam(_cullingShader, s_idRadialDirWorldSpace, shadowHzbState.prevRadialDir);
                    _cullingCmd.SetComputeVectorParam(_cullingShader, s_idHzbCameraPosition, shadowHzbState.prevCameraPosition);
                    _cullingCmd.SetComputeTextureParam(_cullingShader, _cullChunksShadowKernel, s_idHzbTexture, shadowHzbState.hzbAtlas);
                    _cullingCmd.SetComputeTextureParam(_cullingShader, _cullInstancesShadowKernel, s_idHzbTexture, shadowHzbState.hzbAtlas);
                    BindHZBAtlasUniforms(_cullingCmd, _cullingShader, shadowHzbState);
                }
                else
                {
                    _cullingCmd.DisableKeyword(_cullingShader, _hzbEnabledKeyword);
                }
                _cullingCmd.SetComputeIntParams(_cullingShader, s_idCascadePlaneCounts, _cascadePlaneCounts);
                _cullingCmd.SetComputeVectorArrayParam(_cullingShader, s_idCascadePlanes, _cascadePlanes);
                _cullingCmd.SetComputeVectorArrayParam(_cullingShader, s_idCascadeSpheres, _cascadeSpheres);

                // light-space cascade culling uniforms (ReceiverSphereCuller port)
                // Unity Matrix4x4 column-major maps 1:1 to HLSL
                Matrix4x4 wlrMat = Matrix4x4.identity;
                wlrMat.SetColumn(0, new Vector4(worldToLightRotation.c0.x, worldToLightRotation.c0.y, worldToLightRotation.c0.z, 0));
                wlrMat.SetColumn(1, new Vector4(worldToLightRotation.c1.x, worldToLightRotation.c1.y, worldToLightRotation.c1.z, 0));
                wlrMat.SetColumn(2, new Vector4(worldToLightRotation.c2.x, worldToLightRotation.c2.y, worldToLightRotation.c2.z, 0));
                _cullingCmd.SetComputeMatrixParam(_cullingShader, s_idWorldToLightRotation, wlrMat);
                _cascadeBlendFactorUpload[0] = new Vector4(
                    _cascadeBlendFactorValues[0], _cascadeBlendFactorValues[1],
                    _cascadeBlendFactorValues[2], _cascadeBlendFactorValues[3]);
                _cascadeBlendFactorUpload[1] = new Vector4(
                    _cascadeBlendFactorValues[4], _cascadeBlendFactorValues[5], 0f, 0f);
                _cullingCmd.SetComputeVectorArrayParam(_cullingShader, s_idCascadeBlendFactors, _cascadeBlendFactorUpload);
                _cullingCmd.SetComputeVectorArrayParam(_cullingShader, s_idLightFacingPlanes, _lightFacingPlanes);
                _cullingCmd.SetComputeIntParam(_cullingShader, s_idLightFacingPlaneCount, lfPlaneCount);

                // perspective receiver cull planes (spot/point shadow tightening)
                _cullingCmd.SetComputeVectorArrayParam(_cullingShader, s_idReceiverCullPlanes, _receiverCullPlanes);
                _cullingCmd.SetComputeIntParam(_cullingShader, s_idReceiverCullPlaneCount, receiverCullPlaneCount);

                float shadowLodBiasValue = QualitySettings.lodBias * shadowLodBias;
                float shadowScreenRatioScale;
                if (shadowIsOrthographic)
                    shadowScreenRatioScale = shadowOrthoSize > 0f ? shadowLodBiasValue / (2f * shadowOrthoSize) : 0f;
                else
                    shadowScreenRatioScale = shadowCameraHalfFOV > 0f ? shadowLodBiasValue / (2f * shadowCameraHalfFOV) : 0f;

                _cullingCmd.SetComputeVectorParam(_cullingShader, s_idCameraPosition, shadowCameraPosition);
                _cullingCmd.SetComputeFloatParam(_cullingShader, s_idCameraHalfFOV, shadowCameraHalfFOV);
                _cullingCmd.SetComputeFloatParam(_cullingShader, s_idLodBias, shadowLodBiasValue);
                _cullingCmd.SetComputeFloatParam(_cullingShader, s_idScreenRatioScale, shadowScreenRatioScale);
                _cullingCmd.SetComputeFloatParam(_cullingShader, s_idCrossFadeWidth, _config.debugDisableCrossfade ? 0f : 1f);
                _cullingCmd.SetComputeIntParam(_cullingShader, s_idIsOrthographic, shadowIsOrthographic ? 1 : 0);
                _cullingCmd.SetComputeFloatParam(_cullingShader, s_idOrthoSize, shadowOrthoSize);
                _cullingCmd.SetComputeIntParam(_cullingShader, s_idAnimatedCrossfadeMode, (int)_config.animatedCrossfadeMode);

                // per-view shadow buffer binds
                _cullingCmd.SetComputeBufferParam(_cullingShader, _cullChunksShadowKernel, s_idVisibleShadowChunks, shadowSet.visibleChunksBuffer);
                _cullingCmd.SetComputeBufferParam(_cullingShader, _cullChunksShadowKernel, s_idVisibleShadowChunkCount, shadowSet.visibleChunkCountBuffer);
                _cullingCmd.SetComputeBufferParam(_cullingShader, _cullInstancesShadowKernel, s_idShadowDrawBuckets, shadowSet.drawBucketBuffer);
                _cullingCmd.SetComputeBufferParam(_cullingShader, _cullInstancesShadowKernel, s_idShadowVisibilityBuffer, shadowSet.visibilityBuffer);
                _cullingCmd.SetComputeBufferParam(_cullingShader, _cullInstancesShadowKernel, s_idVisibleShadowChunks, shadowSet.visibleChunksBuffer);
                _cullingCmd.SetComputeBufferParam(_cullingShader, _cullInstancesShadowKernel, s_idFadeStates, shadowFade);
                _cullingCmd.SetComputeBufferParam(_cullingShader, _finalizeShadowDrawArgsKernel, s_idShadowArgsToBucket, _shadowArgsToBucketBuffer);
                _cullingCmd.SetComputeBufferParam(_cullingShader, _finalizeShadowDrawArgsKernel, s_idShadowDrawBuckets, shadowSet.drawBucketBuffer);
                _cullingCmd.SetComputeBufferParam(_cullingShader, _finalizeShadowDrawArgsKernel, s_idShadowIndirectArgs, shadowSet.indirectArgsBuffer);

                // reset shadow buckets, args, counters in one dispatch
                DispatchResetCullingState(_cullingCmd, shadowSet.drawBucketBuffer, shadowSet.indirectArgsBuffer,
                    shadowSet.visibleChunkCountBuffer,
                    _shadowBucketCount, _shadowDrawCommandCount);

                _cullingCmd.SetComputeIntParam(_cullingShader, s_idShadowChunkCount, _shadowActiveCount);
                _cullingCmd.SetComputeIntParam(_cullingShader, s_idCullingLayerMask, (int)(uint)cullingContext.cullingLayerMask);
                _cullingCmd.SetComputeBufferParam(_cullingShader, _cullChunksShadowKernel, s_idShadowChunkIds, _shadowChunkIdsBuffer);

                CmdDispatchCull(_cullingCmd, "FraxinusGPUBatcher.CullChunksShadow", _cullChunksShadowKernel, (int)math.ceil(_shadowActiveCount / (float)k_threadsChunks));
                CmdDispatchCullIndirect(_cullingCmd, "FraxinusGPUBatcher.CullInstancesShadow", _cullInstancesShadowKernel, shadowSet.visibleChunkCountBuffer);

                // finalize shadow draw args
                int totalShadowCmds = _shadowDrawCommandCount;
                _cullingCmd.SetComputeIntParam(_cullingShader, s_idShadowDrawCommandCount, totalShadowCmds);
                CmdDispatchCull(_cullingCmd, "FraxinusGPUBatcher.FinalizeShadowDrawArgs", _finalizeShadowDrawArgsKernel, (int)math.ceil(totalShadowCmds / (float)k_threadsFinalize));

#if UNITY_EDITOR
                RequestShadowReadback(_cullingCmd, shadowSet, GPUBatcherHelpers.GetViewID(cullingContext.viewID));
#endif

                // execute all batched shadow culling dispatches
                Graphics.ExecuteCommandBuffer(_cullingCmd);
                return true;
            }
            return false;
        }

    }
}
