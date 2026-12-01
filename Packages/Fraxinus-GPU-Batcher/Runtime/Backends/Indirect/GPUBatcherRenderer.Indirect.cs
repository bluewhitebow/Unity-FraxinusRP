using System.Collections.Generic;
using UnityEngine;
using UnityEngine.Rendering;
using Fraxinus.GPUBatcher.Backends.Indirect;
#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
using FraxinusEngine.Rendering.Ultra;
using UnityEngine.Rendering.RenderGraphModule;
#endif

namespace Fraxinus.GPUBatcher
{
    public partial class GPUBatcherRenderer
    {
        internal static GPUBatcherRenderer activeIndirectRenderer =>
            s_instance is { _initialized: true, _disposed: false } && s_instance.usesIndirectBackend ? s_instance : null;

        internal static bool HasIndirectSourceCamera(int requiredLayerMask) =>
            indirectVertexInputFailure == null && Application.isPlaying && Camera.allCamerasCount == 1 &&
            IndirectViewAdapter.SupportsCamera(Camera.main, requiredLayerMask);

        internal static bool HasIndirectTerrainViews(int requiredLayerMask)
        {
            if (indirectVertexInputFailure != null) return false;
#if UNITY_EDITOR
            if (!Application.isPlaying)
                return IndirectViewAdapter.SupportsEditorTerrainViews(requiredLayerMask);
#endif
            return HasIndirectSourceCamera(requiredLayerMask);
        }

        // Live sources keep their own renderer unless every feature needed by this experiment is present.
        internal bool CanTakeIndirectSource(GameObject source)
        {
            if (!source || !source.TryGetComponent<MeshRenderer>(out var renderer) ||
                !source.TryGetComponent<MeshFilter>(out var filter) || !filter.sharedMesh ||
                source.GetComponentInChildren<LODGroup>(true) || !renderer.enabled || renderer.forceRenderingOff ||
                renderer.HasPropertyBlock() || renderer.isPartOfStaticBatch ||
                (renderer.lightmapIndex >= 0 && renderer.lightmapIndex < 0xfffe) ||
                (renderer.realtimeLightmapIndex >= 0 && renderer.realtimeLightmapIndex < 0xfffe) ||
                renderer.shadowCastingMode != ShadowCastingMode.Off || renderer.renderingLayerMask != 1 ||
                source.transform.localToWorldMatrix.determinant <= 0 || !HasIndirectSourceCamera(1 << source.layer))
                return false;
            var materials = renderer.sharedMaterials;
            if (materials.Length != filter.sharedMesh.subMeshCount) return false;
            for (int i = 0; i < materials.Length; ++i)
                if (filter.sharedMesh.GetTopology(i) != MeshTopology.Triangles ||
                    !IndirectMaterialBinding.CanAdapt(materials[i], out _, _usesUniformPages, _usesVertexTextures)) return false;
            return true;
        }

        private Dictionary<Material, IndirectMaterialBinding> _indirectMaterials = new();

        // Call on the main thread between camera renders. Existing instance registrations,
        // the matrix pool and per-view culling history survive a change of vertex input.
        public static bool TrySetIndirectBufferMode(GPUBatcherBufferMode mode, out string reason)
        {
            reason = null;
            var config = GPUBatcherConfig.instance;
            if (config == null || config.backend != GPUBatcherBackendKind.Indirect)
            {
                reason = "Select the Indirect backend first.";
                return false;
            }
            if (!SupportsIndirectDevice() || !ResolveOnDevice(mode, out var resolved))
            {
                reason = $"The {mode} vertex buffer mode is unavailable on {SystemInfo.graphicsDeviceType}.";
                return false;
            }

            var renderer = activeIndirectRenderer;
            if (renderer != null && activeIndirectBufferMode != resolved &&
                !renderer.TryChangeVertexBindings(resolved, out reason))
                return false;

            config.indirectBufferMode = mode;
            return true;
        }

        private bool TryChangeVertexBindings(GPUBatcherBufferMode resolved, out string reason)
        {
            reason = null;
#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
            if (_indirectViews.Count != 0)
            {
                reason = "A camera render is in progress.";
                return false;
            }
            var next = new Dictionary<Material, IndirectMaterialBinding>(_indirectMaterials.Count);
            foreach (var source in _indirectMaterials.Keys)
            {
                if (!source) continue;
                if (!IndirectMaterialBinding.TryCreate(source, out var binding, out reason,
                    resolved == GPUBatcherBufferMode.UBO, resolved == GPUBatcherBufferMode.Texture))
                {
                    foreach (var prepared in next.Values) prepared.Dispose();
                    return false;
                }
                next.Add(source, binding);
            }

            DisposeIndirectFrames();
            foreach (var previous in _indirectMaterials.Values) previous.Dispose();
            _indirectMaterials = next;
            _vertexMode = resolved;
            _indirectVertexInputFailure = null;
            lastGameIndirectDraws = 0;
#if UNITY_EDITOR
            lastSceneIndirectDraws = 0;
#endif
            return true;
#else
            reason = "Indirect rendering is unavailable.";
            return false;
#endif
        }

        // Native Terrain owns foliage as a whole. Validate the actual prefab before its LODs are
        // flattened into combined meshes, while per-renderer properties can still be inspected.
        internal bool CanTakeIndirectTerrainPrototype(GameObject prefab, out string reason)
        {
            reason = "Terrain indirect supports static mesh prefabs and a single root LODGroup.";
            if (!prefab || prefab.GetComponentInChildren<Tree>(true) || prefab.GetComponentInChildren<SkinnedMeshRenderer>(true) ||
                prefab.GetComponentInChildren<BillboardRenderer>(true)) return false;
            var groups = prefab.GetComponentsInChildren<LODGroup>(true);
            if (groups.Length > 1 || groups.Length == 1 && groups[0].gameObject != prefab) return false;
            var renderers = prefab.GetComponentsInChildren<MeshRenderer>();
            if (renderers.Length == 0) return false;
            if (groups.Length == 0)
            {
                // Single-mesh terrain prototypes have no mesh-combine step for child transforms.
                if (renderers.Length != 1 || !IsApproxIdentity(GPUBatcherHelpers.LocalMatrixRelativeTo(renderers[0].transform, prefab.transform)))
                    return false;
                return CanTakeTerrainRenderer(renderers[0], out reason);
            }

            var group = groups[0];
            if (!group.enabled || group.fadeMode == LODFadeMode.SpeedTree) return false;
            var lods = group.GetLODs();
            if (lods.Length == 0 || lods.Length > 8) return false;
            var claimed = new HashSet<MeshRenderer>();
            foreach (var lod in lods)
            {
                reason = "A terrain LOD must consist of compatible mesh renderers with matching visibility.";
                if (lod.renderers == null || lod.renderers.Length == 0) continue;
                bool? shadowsOnly = null;
                foreach (var renderer in lod.renderers)
                {
                    if (!(renderer is MeshRenderer mr) || !CanTakeTerrainRenderer(mr, out reason)) return false;
                    // ExtractLODRenderers combines submeshes into one mesh and one casting mode per LOD.
                    bool hidden = mr.shadowCastingMode == ShadowCastingMode.ShadowsOnly;
                    if (shadowsOnly.HasValue && shadowsOnly.Value != hidden)
                    {
                        reason = "A combined LOD mixes visible and shadows-only meshes.";
                        return false;
                    }
                    if (!_config.combineMultiMeshLODs && (lod.renderers.Length != 1 ||
                        !IsApproxIdentity(GPUBatcherHelpers.LocalMatrixRelativeTo(mr.transform, prefab.transform))))
                    {
                        reason = "This terrain LOD requires Combine Multi Mesh LODs.";
                        return false;
                    }
                    shadowsOnly = hidden;
                    claimed.Add(mr);
                }
            }
            foreach (var renderer in renderers)
                if (renderer.enabled && !claimed.Contains(renderer))
                {
                    reason = "The tree has a visible mesh outside its root LOD group.";
                    return false;
                }
            reason = null;
            return true;
        }

        private static bool CanTakeTerrainRenderer(MeshRenderer renderer, out string reason)
        {
            reason = "Terrain indirect requires a visible static triangle mesh, default rendering layer and positive scale.";
            if (!renderer.enabled || renderer.forceRenderingOff || renderer.HasPropertyBlock() || renderer.isPartOfStaticBatch ||
                renderer.renderingLayerMask != 1 || !(renderer.transform.localToWorldMatrix.determinant > 0) ||
                (renderer.lightmapIndex >= 0 && renderer.lightmapIndex < 0xfffe) ||
                (renderer.realtimeLightmapIndex >= 0 && renderer.realtimeLightmapIndex < 0xfffe) ||
                !renderer.TryGetComponent<MeshFilter>(out var filter)) return false;
            if (!AllowsIndirectCastingMode(renderer.shadowCastingMode, out reason)) return false;
            return CanAdaptIndirectMesh(filter.sharedMesh, renderer.sharedMaterials, out reason);
        }

        // No shadow atlas draw is issued by this backend. An asset-wide guarantee is independent of
        // visible lights, transient camera state and the order in which sources register during Awake.
        internal static bool IndirectViewNeedsShadowCasters
        {
            get
            {
#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
                if (GraphicsSettings.currentRenderPipeline is UltraRenderPipelineAsset asset)
                    return asset.shadowDistance > 0f && (asset.supportsMainLightShadows || asset.supportsAdditionalLightShadows);
#endif
                return true;
            }
        }

        private static bool AllowsIndirectCastingMode(ShadowCastingMode mode, out string reason)
        {
            reason = null;
            if (mode == ShadowCastingMode.Off || !IndirectViewNeedsShadowCasters) return true;
            reason = "The active pipeline requires a shadow caster pass for this prototype.";
            return false;
        }

        private static bool CanAdaptIndirectMesh(Mesh mesh, Material[] materials, out string reason)
        {
            reason = "Each triangle submesh requires one compatible material.";
            if (!mesh || materials == null || materials.Length == 0 || materials.Length != mesh.subMeshCount) return false;
            for (int i = 0; i < materials.Length; ++i)
            {
                if (mesh.GetTopology(i) != MeshTopology.Triangles) return false;
                if (!IndirectMaterialBinding.CanAdapt(materials[i], out var materialReason, usesUniformPages,
                    activeIndirectBufferMode == GPUBatcherBufferMode.Texture))
                {
                    reason = materialReason;
                    return false;
                }
            }
            reason = null;
            return true;
        }

        internal static bool CanAdaptIndirectSignature(RenderSignature signature, out string reason)
        {
            reason = "Terrain indirect supports up to eight opaque mesh LODs using hard or dithered transitions.";
            if (signature?.asset == null || signature.lodCount > 8 || signature.speedTreeRendererID != default ||
                signature.fadeMode == LODFadeMode.SpeedTree || signature.enableDistanceDensity || signature.renderingLayerMask != 1)
                return false;
            if (!AllowsIndirectCastingMode(signature.GetShadowCastingMode(), out reason)) return false;
            for (int lod = 0; lod < signature.lodCount; ++lod)
            {
                var mesh = signature.GetLODMeshRaw(lod);
                // Empty lower LODs produce zero camera commands. Never substitute LOD0.
                if (!mesh && lod > 0) continue;
                if (!CanAdaptIndirectMesh(mesh, signature.GetLODMaterialsRaw(lod), out reason)) return false;
            }
            reason = null;
            return true;
        }

        private bool PrepareIndirectPrototype(RenderSignature signature, out string reason)
        {
            if (!CanAdaptIndirectSignature(signature, out reason)) return false;
            for (int lod = 0; lod < signature.lodCount; ++lod)
            {
                if (!signature.GetLODMeshRaw(lod)) continue;
                foreach (var source in signature.GetLODMaterialsRaw(lod))
                {
                    if (_indirectMaterials.ContainsKey(source)) continue;
                    if (!IndirectMaterialBinding.TryCreate(source, out var binding, out reason, _usesUniformPages, _usesVertexTextures)) return false;
                    _indirectMaterials.Add(source, binding);
                }
            }
            return true;
        }

        private void ReleaseIndirectView(Camera camera)
        {
#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
            if (!usesIndirectBackend) return;
            var cameraId = GPUBatcherHelpers.GetViewID(camera);
            _indirectViews.Remove(camera);
            _deferredUseHZB.Remove(cameraId);
            if (_deferredContexts.Remove(cameraId, out var skipped))
            {
                ReleaseSplitVisibilitySlots(skipped);
                ReleaseCameraCullingContext(skipped);
            }
            if (_hzbRetestContexts.Remove(cameraId, out var unusedRetest))
                ReleaseCameraCullingContext(unusedRetest);
#endif
        }

        private void InitializeIndirectViews()
        {
#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
            UltraRenderPipeline.afterCameraCulling += CaptureIndirectView;
            OpaqueRasterExtensions.prepare += PrepareIndirectRaster;
#endif
        }

        private void CleanupIndirectViews()
        {
#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
            UltraRenderPipeline.afterCameraCulling -= CaptureIndirectView;
            OpaqueRasterExtensions.prepare -= PrepareIndirectRaster;
            _indirectViews.Clear();
            DisposeIndirectFrames();
#endif
            foreach (var binding in _indirectMaterials.Values) binding.Dispose();
            _indirectMaterials.Clear();
        }

#if FRAXINUS_RP && (UNITY_6000_0_OR_NEWER || TUANJIE_1_8_OR_NEWER)
        private IndirectVertexTextures.MatrixAtlas _indirectMatrixAtlas;
        private void DisposeIndirectFrames()
        {
            foreach (var frame in _indirectFrames.Values)
            {
                frame.pages?.Dispose();
                frame.textures?.Dispose();
            }
            _indirectFrames.Clear();
            _indirectMatrixAtlas?.Dispose();
            _indirectMatrixAtlas = null;
        }

        internal struct IndirectDraw
        {
            internal Mesh mesh;
            internal Material material;
            internal IndirectMaterialBinding binding;
            internal int submesh, argsOffsetBytes, layer;
            internal int visibleBase, visibleCapacity;
            internal bool crossFade;
            internal uint renderingLayerMask;
            internal MaterialPropertyBlock properties;
        }

        // A frame owns its property blocks until its view finishes executing. The buffers'
        // contents can change every cull without changing any of these material bindings.
        private struct DrawPropertyKey
        {
            internal int visibleBase;
            internal uint renderingLayers;
            internal bool crossFade;

            internal bool Matches(IndirectCameraBatch batch) =>
                visibleBase == batch.visibleBase && renderingLayers == batch.renderingLayerMask && crossFade == batch.crossFade;
        }

        private sealed class IndirectFrame
        {
            internal readonly List<IndirectDraw> draws = new();
            internal readonly List<MaterialPropertyBlock> blocks = new();
            internal readonly List<DrawPropertyKey> propertyKeys = new();
            internal GraphicsBuffer boundMatrices, boundVisibility;
            internal Texture boundMatrixAtlas, boundVisibilityAtlas;
            internal int boundCount;
            internal SphericalHarmonicsL2 boundAmbient;
            internal CullingBufferSet view;
            internal IndirectUniformPages pages;
            internal IndirectVertexTextures textures;
            internal BufferHandle args, visibility, matrices;
            internal ScriptableRenderPassNode colorProducer;
            internal int capturedLayerMask;
            internal bool cullRecorded, depthRecorded, colorRecorded;
            internal bool directVisibility;
            // Prepass and color pass must retain independent state until the graph executes.
            internal readonly Backends.Indirect.IndirectRasterPacket depthPacket = new();
            internal readonly Backends.Indirect.IndirectRasterPacket colorPacket = new();
        }

        private readonly Dictionary<Camera, IndirectFrame> _indirectViews = new();
        // Each acquired buffer set is exclusively owned until its camera finishes executing the graph.
        private readonly Dictionary<CullingBufferSet, IndirectFrame> _indirectFrames = new();

        private void CaptureIndirectView(Camera camera, in ScriptableCullingParameters parameters)
        {
            if (camera && camera.cameraType == CameraType.Game) lastGameIndirectDraws = 0;
#if UNITY_EDITOR
            if (camera && camera.cameraType == CameraType.SceneView) lastSceneIndirectDraws = 0;
#endif
            if (_indirectVertexInputFailure != null || !_gpuCullingReady || _allocatedCount == 0 || _camCmdCount == 0 || !_cameraIndirectArgsTemplate.IsCreated ||
                !IndirectViewAdapter.IsSupportedView(camera) ||
                !(GraphicsSettings.currentRenderPipeline is UltraRenderPipelineAsset asset)) return;
            var renderer = camera.cameraType != CameraType.SceneView && camera.TryGetComponent<UltraAdditionalCameraData>(out var extra)
                ? extra.scriptableRenderer : asset.scriptableRenderer;
            if (!IndirectViewAdapter.TryGetOpaqueRoute(renderer ?? asset.scriptableRenderer, out var producer, out int layers)) return;
            var id = GPUBatcherHelpers.GetViewID(camera);
            if (!_cameraRenderData.TryGetValue(id, out var data)) return;
            var mask = parameters.cullingMask & (uint)layers;
            if (mask == 0) return;
            var view = AcquireCameraBufferSet();
            if (!_indirectFrames.TryGetValue(view, out var frame))
                _indirectFrames.Add(view, frame = new IndirectFrame());
            frame.draws.Clear();
            if (_usesVertexTextures)
            {
                _indirectMatrixAtlas ??= new IndirectVertexTextures.MatrixAtlas();
                frame.textures ??= new IndirectVertexTextures();
                if (!frame.textures.Prepare(_indirectMatrixAtlas, _matrixBuffer, _poolCapacity * k_poolSize,
                        view.visibilityBuffer.count, out var reason))
                {
                    _indirectVertexInputFailure = reason ?? "Could not prepare vertex texture data.";
                    Debug.LogWarning("Fraxinus GPU Batcher: " + _indirectVertexInputFailure);
                    return;
                }
            }
            int planes = Mathf.Min(6, parameters.cullingPlaneCount);
            for (int i = 0; i < planes; ++i) _cachedFrustumPlanes[i] = ToPlaneVector(parameters.GetCullingPlane(i));
            System.Array.Clear(_cachedFrustumPlanes, planes, 6 - planes);
            ScheduleCameraCulling(parameters.lodParameters, mask, view, id, data);
            var viewBounds = _usesUniformPages ? GetUniformPagePrototypeBounds(id, view) : null;
            bool inputsChanged = false;
            if (!_usesUniformPages)
            {
                var matrixAtlas = frame.textures?.matrixTexture;
                var visibleAtlas = frame.textures?.visibilityTexture;
                var ambient = RenderSettings.ambientProbe;
                inputsChanged = !ReferenceEquals(matrixAtlas, frame.boundMatrixAtlas) ||
                    !ReferenceEquals(visibleAtlas, frame.boundVisibilityAtlas) ||
                    !ReferenceEquals(_matrixBuffer, frame.boundMatrices) ||
                    !ReferenceEquals(view.visibilityBuffer, frame.boundVisibility) ||
                    !frame.boundAmbient.Equals(ambient);
                frame.boundMatrices = _matrixBuffer;
                frame.boundVisibility = view.visibilityBuffer;
                frame.boundMatrixAtlas = matrixAtlas;
                frame.boundVisibilityAtlas = visibleAtlas;
                frame.boundAmbient = ambient;
            }
            for (int i = 0; i < _camCmdCount; ++i)
            {
                if (!TryGetIndirectCameraBatch(i, out var batch) || (mask & (1u << batch.layer)) == 0 ||
                    !_indirectMaterials.TryGetValue(batch.material, out var material)) continue;
                if (viewBounds != null)
                {
                    batch.visibleCapacity = System.Math.Min(batch.visibleCapacity,
                        GetUniformLodBound(viewBounds, batch.signatureIndex, batch.lodLevel));
                }
                MaterialPropertyBlock block = null;
                if (!_usesUniformPages)
                {
                    int drawIndex = frame.draws.Count;
                    if (drawIndex == frame.blocks.Count)
                    {
                        frame.blocks.Add(new MaterialPropertyBlock());
                        frame.propertyKeys.Add(default);
                    }
                    block = frame.blocks[drawIndex];
                    if (inputsChanged || drawIndex >= frame.boundCount || !frame.propertyKeys[drawIndex].Matches(batch))
                    {
                        if (_usesVertexTextures)
                            frame.textures.SetDrawProperties(block, batch.visibleBase, batch.crossFade, batch.renderingLayerMask);
                        else
                            IndirectMaterialBinding.SetDrawProperties(block, _matrixBuffer,
                                view.visibilityBuffer, batch.visibleBase, batch.crossFade, batch.renderingLayerMask);
                        frame.propertyKeys[drawIndex] = new DrawPropertyKey
                        {
                            visibleBase = batch.visibleBase, crossFade = batch.crossFade, renderingLayers = batch.renderingLayerMask
                        };
                    }
                }
                frame.draws.Add(new IndirectDraw
                {
                    mesh = batch.mesh, submesh = batch.submeshIndex, material = material.material,
                    binding = material, properties = block, argsOffsetBytes = batch.argsByteOffset, layer = batch.layer,
                    visibleBase = batch.visibleBase, visibleCapacity = batch.visibleCapacity,
                    crossFade = batch.crossFade, renderingLayerMask = batch.renderingLayerMask
                });
            }
            frame.boundCount = frame.draws.Count;
            if (frame.draws.Count == 0)
            {
                ReleaseIndirectView(camera);
                return;
            }
            if (_usesUniformPages)
            {
                frame.pages ??= new IndirectUniformPages();
                if (!frame.pages.Prepare(frame.draws, out var reason))
                {
                    _indirectVertexInputFailure = reason ?? "Uniform page preparation failed.";
                    Debug.LogWarning("Fraxinus GPU Batcher: " + _indirectVertexInputFailure);
                    ReleaseIndirectView(camera);
                    return;
                }
                if (frame.pages.draws.Count == 0)
                {
                    ReleaseIndirectView(camera);
                    return;
                }
            }
            frame.view = view;
            frame.args = frame.visibility = frame.matrices = default;
            frame.cullRecorded = frame.depthRecorded = frame.colorRecorded = false;
            frame.directVisibility = false;
            frame.colorProducer = producer;
            frame.capturedLayerMask = (int)mask;
            _indirectViews[camera] = frame;
        }

        internal bool TryRecordIndirectCull(RenderGraph graph, Camera camera, TextureHandle atlas = default)
        {
            if (!_indirectViews.TryGetValue(camera, out var frame) || frame.cullRecorded) return false;
            var id = GPUBatcherHelpers.GetViewID(camera);
            if (!HasPendingCullingForCamera(id)) return false;
            frame.args = graph.ImportBuffer(frame.view.indirectArgsBuffer);
            frame.directVisibility = frame.textures != null && CanCullDirectToVisibilityTexture && GetPendingCullingSplitCount(id) == 1;
            frame.visibility = frame.directVisibility ? default : graph.ImportBuffer(frame.view.visibilityBuffer);
            frame.matrices = graph.ImportBuffer(_matrixBuffer);
            GPUBatcherRenderGraphPasses.RecordDeferredCullingPass(graph, this, "FraxinusGPUBatcher.IndirectCull",
                id, atlas.IsValid(), frame.args, frame.visibility, atlas,
                frame.directVisibility ? frame.textures.ImportVisibility(graph) : default,
                frame.directVisibility ? frame.textures.visibilityWidthShift : 0);
            frame.cullRecorded = true;
            return true;
        }

        internal void SetIndirectHZBRequest(int cameraId, bool useHZB) => _deferredUseHZB[cameraId] = useHZB;

        internal void InvalidateVertexInputs(Camera camera)
        {
            if (!_indirectViews.TryGetValue(camera, out var frame)) return;
            frame.pages?.InvalidateGather();
            frame.textures?.InvalidateVisibility();
        }

        internal void GetIndirectCullHandles(Camera camera, out BufferHandle args, out BufferHandle visibility,
            out TextureHandle visibilityAtlas, out int widthShift)
        {
            args = visibility = default;
            visibilityAtlas = default;
            widthShift = 0;
            if (!_indirectViews.TryGetValue(camera, out var frame) || !frame.cullRecorded) return;
            args = frame.args;
            visibility = frame.visibility;
            if (frame.directVisibility)
            {
                visibilityAtlas = frame.textures.visibilityHandle;
                widthShift = frame.textures.visibilityWidthShift;
            }
        }

        private IOpaqueRasterExtension PrepareIndirectRaster(RenderGraph graph, ContextContainer context,
            ScriptableRenderPassNode producer, OpaqueRasterPath path, int layerMask, bool depthPrimed)
        {
            var camera = context.Get<CameraData>().camera;
            if (!_indirectViews.TryGetValue(camera, out var frame)) return null;
            bool prepass = path == OpaqueRasterPath.DepthOnly || path == OpaqueRasterPath.DepthNormals;
            if (prepass ? (frame.depthRecorded || !(producer is RenderDrivenPass))
                        : (frame.colorRecorded || frame.colorProducer != producer)) return null;
            if (!frame.cullRecorded)
            {
                // Some custom graphs have an opaque draw without the early GPU culling injection.
                DisableCameraHZB(GPUBatcherHelpers.GetViewID(camera));
                if (!TryRecordIndirectCull(graph, camera)) return null;
            }
            var packet = prepass ? frame.depthPacket : frame.colorPacket;
            var pages = frame.pages;
            pages?.RecordGather(graph, frame.args, frame.visibility, frame.matrices);
            frame.textures?.RecordCopy(graph, frame.matrices, frame.visibility, _matrixAtlasEpoch, frame.directVisibility);
            packet.Prepare(camera, path, layerMask, depthPrimed && frame.depthRecorded, pages == null ? frame.draws : pages.draws,
                pages == null ? frame.args : pages.args, frame.visibility, frame.matrices, pages, frame.textures);
            if (prepass) frame.depthRecorded = (layerMask & frame.capturedLayerMask) == frame.capturedLayerMask;
            else frame.colorRecorded = true;
            return packet;
        }
#endif
    }
}
