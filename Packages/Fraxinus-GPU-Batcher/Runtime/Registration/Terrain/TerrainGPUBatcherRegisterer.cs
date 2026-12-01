// Copyright (c) 2026 Milk_Drinker01. All rights reserved.

using System;
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using UnityEngine;
using UnityEngine.Serialization;

namespace Fraxinus.GPUBatcher
{
    /// <summary>registers trees and details with the Fraxinus.GPUBatcher. Attach to a Terrain GameObject.</summary>
    [RequireComponent(typeof(Terrain))]
    public partial class TerrainGPUBatcherRegisterer : GPUBatcherRegisterer
    {
        #region shared fields

        [FormerlySerializedAs("disableBuiltInRendering")]
        [Header("Settings")]
        [Tooltip("Let the selected GPU Batcher backend draw this Terrain's trees and details.")]
        [SerializeField] private bool _disableBuiltInRendering = true;

        [FormerlySerializedAs("snapCrossfadeOnStart")]
        [Tooltip("Snap animated crossfade to target LOD on initialization. " +
                 "Prevents mass fade-in on scene load. Has no effect if animated crossfade is disabled on the prototypes.")]
        [SerializeField] private bool _snapCrossfadeOnStart = true;

#if DEBUG
        [FormerlySerializedAs("enableDebugLogging")]
        [SerializeField] private bool _enableDebugLogging = false;
#endif

        [FormerlySerializedAs("detailChunkSize")]
        [Header("Detail Chunks")]
        [Tooltip("World-space size of detail chunks in meters. Larger chunks = fewer draw calls but coarser culling. Will be snapped to a multiple of Unity's patch size.")]
        [SerializeField] private float _requestedDetailChunkSize = 32f;

        private Terrain _terrain;
        private TerrainData _terrainData;
        // Terrain serializes drawTreesAndFoliage even when changed by ExecuteAlways.
        // Keep the ownership bit alongside it so that loading on another device can restore it.
        [SerializeField, HideInInspector] private bool _ownsFoliageRendering;

        public bool ownsFoliageRendering => _ownsFoliageRendering;
        public static event Action<TerrainGPUBatcherRegisterer> foliageOwnershipChanged;
        [NonSerialized] private bool _preparingIndirect, _runningIndirect, _validatedIndirect;
        [NonSerialized] private int _indirectLayerMask;
        [NonSerialized] private bool _indirectTreeOrDetailCastsShadows;
        [NonSerialized] private bool _retryRegistration;
        [NonSerialized] private string _indirectFailure;
        [NonSerialized] private GPUBatcherBackendKind _lastBackend;
        private readonly Dictionary<int, int> _pendingIndirectWrites = new();
        [NonSerialized] private int[] _usedIndirectDetailLayers;
        public bool hasUnsupportedTerrainContent
        {
            get { ObserveBackend(); return !string.IsNullOrEmpty(_indirectFailure) ||
                (GPUBatcherRenderer.selectedBackend == GPUBatcherBackendKind.Indirect && GPUBatcherRenderer.indirectVertexInputFailure != null); }
        }
        public string terrainBatchingFailureReason
        {
            get
            {
                ObserveBackend();
                if (GPUBatcherRenderer.selectedBackend != GPUBatcherBackendKind.Indirect) return null;
                if (GPUBatcherRenderer.indirectVertexInputFailure != null) return GPUBatcherRenderer.indirectVertexInputFailure;
                if (!string.IsNullOrEmpty(_indirectFailure)) return _indirectFailure;
#if UNITY_EDITOR
                if (!Application.isPlaying && !CanPreviewEditorTerrain())
                    return "Terrain preview requires a loaded scene in the main editing stage.";
#endif
                if (!_disableBuiltInRendering) return "Enable built-in foliage takeover on this Terrain.";
                if (_indirectTreeOrDetailCastsShadows && GPUBatcherRenderer.IndirectViewNeedsShadowCasters)
                    return "The current render pipeline requires Terrain vegetation shadow casters.";
                if (!GPUBatcherRenderer.HasIndirectTerrainViews(_indirectLayerMask))
                    return "Terrain Indirect requires compatible views and an opaque renderer for every vegetation layer.";
                return null;
            }
        }
        public bool canUseIndirectRendering => GPUBatcherRenderer.canSubmitDraws && string.IsNullOrEmpty(terrainBatchingFailureReason);
        protected override bool CanUseSelectedBackend()
        {
#if UNITY_EDITOR
            if (!Application.isPlaying && !CanPreviewEditorTerrain()) return false;
#endif
            return canUseIndirectRendering;
        }

        private void ObserveBackend()
        {
            var selected = GPUBatcherRenderer.selectedBackend;
            if (_lastBackend == selected) return;
            _lastBackend = selected;
            _indirectFailure = null;
            _indirectLayerMask = 0;
            _indirectTreeOrDetailCastsShadows = false;
            _retryRegistration = true;
        }

        #endregion

        #region cache management

        private void RefreshTerrainDataCaches()
        {
            if (_terrain == null || _terrain.terrainData == null) return;

            var terrainData = _terrain.terrainData;

            _cachedDetailPrototypes = terrainData.detailPrototypes;
            _cachedTreeInstances = terrainData.treeInstances;
        }

        #endregion

        private static readonly HashSet<TerrainGPUBatcherRegisterer> s_activeRegisterers = new();

        // global streaming budget, shared across all terrains per frame
        private static uint s_budgetResetFrame;
        private static int s_extractBudget;
        private static int s_unloadBudget;
        private static int s_pendingJobCount; // total in-flight jobs across all terrains

        #region lifecycle

        protected override void OnEnable()
        {
#if UNITY_EDITOR
            if (!Application.isPlaying)
            {
                // Serialized components can wake before the main stage and the camera
                // renderer are ready after an assembly reload.
                AttachEditorTick();
                return;
            }
#endif
            if (!gameObject.scene.IsValid()) return;
            TrackEnabledTerrain();
            if (!canUseIndirectRendering) return;
            base.OnEnable();
        }

        private void TrackEnabledTerrain()
        {
            if (!s_activeRegisterers.Add(this)) return;
            RestoreOwnedFoliage();
            _terrain = GetComponent<Terrain>();
            _retryRegistration = true;
#if UNITY_EDITOR
            if (s_activeRegisterers.Count == 1)
                GPUBatcherTerrainDetailOverride.onAnyOverrideChanged += OnAnyDetailOverrideChanged;
#endif
        }

        protected override void OnInitialize()
        {
            ObserveBackend();
            _retryRegistration = false;
            _terrain = GetComponent<Terrain>();
            RefreshTerrainDataCaches();
            _runningIndirect = GPUBatcherRenderer.selectedBackend == GPUBatcherBackendKind.Indirect;
            if (_runningIndirect)
            {
                _preparingIndirect = true;
                SetRenderEnabled(false);
                if (!PrepareIndirectTerrain(out _indirectFailure))
                {
                    _retryRegistration = string.IsNullOrEmpty(_indirectFailure);
                    Shutdown();
                    return;
                }
            }
            InitializeTrees();
            InitializeDetails();
            if (_runningIndirect)
            {
                if (!ValidateIndirectRegistration(out _indirectFailure))
                {
                    Shutdown();
                    return;
                }
                _validatedIndirect = true;
                TryFinishIndirectTakeover();
#if UNITY_EDITOR
                if (_preparingIndirect) TrackEditorHandoff(this);
#endif
            }
            else SetFoliageTakeover(_disableBuiltInRendering);

            if (_snapCrossfadeOnStart)
                GPUBatcherSystem.RequestSnapAllViews();

#if UNITY_EDITOR
            if (!Application.isPlaying)
            {
                UnityEditor.EditorApplication.update -= EditorUpdate;
                UnityEditor.EditorApplication.update += EditorUpdate;
                UnityEditor.SceneView.duringSceneGui -= OnSceneGUI;
                UnityEditor.SceneView.duringSceneGui += OnSceneGUI;
            }
#endif
        }

        protected override void OnShutdown()
        {
#if UNITY_EDITOR
            StopTrackingEditorHandoff(this);
#endif
            SetFoliageTakeover(false);
            ShutdownDetails();

            ShutdownTrees();
            if (_runningIndirect)
            {
                _usedIndirectDetailLayers = null;
                _pendingIndirectWrites.Clear();
                _runningIndirect = _validatedIndirect = _preparingIndirect = false;
                // Reset the tracker's creation default for the next backend.
                SetRenderEnabled(true);
            }
        }

        protected override void OnDisable()
        {
            s_activeRegisterers.Remove(this);
#if UNITY_EDITOR
            if (s_activeRegisterers.Count == 0)
                GPUBatcherTerrainDetailOverride.onAnyOverrideChanged -= OnAnyDetailOverrideChanged;
            UnityEditor.EditorApplication.update -= EditorUpdate;
            UnityEditor.SceneView.duringSceneGui -= OnSceneGUI;
#endif
            base.OnDisable();
        }

        private void SetFoliageTakeover(bool requested)
        {
            if (_terrain == null) return;
            if (requested && canUseIndirectRendering)
            {
                if (!_terrain.drawTreesAndFoliage) return;
                _terrain.drawTreesAndFoliage = false;
                _ownsFoliageRendering = true;
                foliageOwnershipChanged?.Invoke(this);
            }
            else if (_ownsFoliageRendering && gameObject.scene.isLoaded)
            {
                RestoreOwnedFoliage();
            }
        }

        // A controller can disable the registerer during Awake, before OnEnable had
        // a chance to undo a serialized editor takeover. Leave author-hidden foliage alone.
        public void RestoreOwnedFoliage()
        {
            if (!_ownsFoliageRendering) return;
            if (!_terrain) _terrain = GetComponent<Terrain>();
            if (_terrain) _terrain.drawTreesAndFoliage = true;
            _ownsFoliageRendering = false;
            foliageOwnershipChanged?.Invoke(this);
        }

        #endregion

        private bool PrepareIndirectTerrain(out string reason)
        {
            reason = null;
            if (_terrain == null || !_terrain.enabled || _terrain.terrainData == null || !_terrain.drawTreesAndFoliage)
            {
                reason = "Terrain data or native foliage rendering is disabled.";
                return false;
            }
            var data = _terrain.terrainData;
            var trees = ResolveTreePrefabs();
            var details = ResolveDetailPrefabs();
            var usedTrees = new bool[trees.Length];
            foreach (var tree in _cachedTreeInstances)
            {
                if ((uint)tree.prototypeIndex >= (uint)trees.Length) { reason = "Tree instance has an invalid prototype index."; return false; }
                usedTrees[tree.prototypeIndex] = true;
            }
            _indirectLayerMask = 0;
            for (int i = 0; i < trees.Length; i++)
            {
                if (!usedTrees[i]) continue;
                if (_debugSkipTreeBRGUpload) { reason = "Terrain tree uploads are disabled."; return false; }
                var prefab = trees[i];
                if (!ValidateIndirectPrefab(prefab, out reason)) return false;
                _indirectLayerMask |= 1 << (_terrain.preserveTreePrototypeLayers ? prefab.layer : gameObject.layer);
            }
            _usedIndirectDetailLayers = data.detailResolution > 0 && details.Length != 0 && _terrain.detailObjectDistance > 0f
                ? data.GetSupportedLayers(0, 0, data.detailWidth, data.detailHeight) : Array.Empty<int>();
            foreach (int i in _usedIndirectDetailLayers)
            {
                if (_debugSkipBRGUpload) { reason = "Terrain detail uploads are disabled."; return false; }
                if ((uint)i >= (uint)details.Length || !details[i])
                {
                    reason = $"Detail layer {i} requires a supported mesh prefab.";
                    return false;
                }
                var prefab = details[i];
                if (!ValidateIndirectPrefab(prefab, out reason)) return false;
                _indirectLayerMask |= 1 << (_preservePrototypeLayers ? prefab.layer : gameObject.layer);
            }
            if (_indirectLayerMask == 0) { reason = "Terrain has no painted trees or mesh details to batch."; return false; }
            if (!GPUBatcherRenderer.HasIndirectTerrainViews(_indirectLayerMask))
            {
                return false;
            }
            return true;
        }

        private bool ValidateIndirectPrefab(GameObject prefab, out string reason)
        {
            if (prefab && !_indirectTreeOrDetailCastsShadows)
                foreach (var renderer in prefab.GetComponentsInChildren<MeshRenderer>())
                    if (renderer.enabled && renderer.shadowCastingMode != UnityEngine.Rendering.ShadowCastingMode.Off)
                    {
                        _indirectTreeOrDetailCastsShadows = true;
                        break;
                    }
            if (_indirectTreeOrDetailCastsShadows && GPUBatcherRenderer.IndirectViewNeedsShadowCasters)
            {
                reason = null; // The pipeline can change; the getter reports the current incompatibility.
                return false;
            }
            if (!GPUBatcherSystem.CanTakeIndirectTerrainPrototype(prefab, out reason))
            {
                reason = $"Terrain prototype '{(prefab ? prefab.name : "(missing)")}' is unsupported. {reason}";
                return false;
            }
            return true;
        }

        private bool ValidateIndirectRegistration(out string reason)
        {
            reason = _indirectFailure;
            if (!string.IsNullOrEmpty(reason)) return false;
            if (_totalTreeInstances != _cachedTreeInstances.Length)
            {
                reason = $"Registered {_totalTreeInstances} of {_cachedTreeInstances.Length} Terrain trees.";
                return false;
            }
            foreach (int layer in _usedIndirectDetailLayers)
            {
                if (!_detailsInitialized || _detailLayerToGlobalProto == null || _detailLayerToGlobalProto[layer] < 0)
                {
                    reason = $"Could not register the painted Terrain detail layer {layer}.";
                    return false;
                }
            }
            return true;
        }

        // Native foliage stays visible while the cold streaming ring and the tree chunks upload.
        // LateUpdate also handles a changed camera graph, added cameras, or a failed stream upload.
        private void LateUpdate()
        {
            if (!Application.isPlaying) return;
            if (!_runningIndirect)
            {
                // Backend reinitialization replays only tracked registrations. A prior
                // refusal has no tracker to replay when the camera/backend becomes viable.
                ObserveBackend();
                if (!_registered && _retryRegistration && canUseIndirectRendering) Initialize();
                return;
            }
            if (ValidateIndirectView()) TryFinishIndirectTakeover();
        }

        private bool ValidateIndirectView()
        {
#if UNITY_EDITOR
            bool viewSuspended = !Application.isPlaying && !CanPreviewEditorTerrain();
#else
            const bool viewSuspended = false;
#endif
            if (!string.IsNullOrEmpty(_indirectFailure) || !_disableBuiltInRendering || !_terrain || !_terrain.enabled ||
                viewSuspended ||
                _indirectTreeOrDetailCastsShadows && GPUBatcherRenderer.IndirectViewNeedsShadowCasters ||
                !GPUBatcherRenderer.HasIndirectTerrainViews(_indirectLayerMask))
            {
                Shutdown();
                _retryRegistration = string.IsNullOrEmpty(_indirectFailure);
                return false;
            }
            return true;
        }

        private void TryFinishIndirectTakeover()
        {
#if UNITY_EDITOR
            if (!Application.isPlaying && !CanPreviewEditorTerrain()) return;
#endif
            if (!_preparingIndirect || !_validatedIndirect || !string.IsNullOrEmpty(_indirectFailure) || _pendingIndirectWrites.Count != 0) return;
            if (_usedIndirectDetailLayers.Length != 0 && _useStreaming &&
                (_firstUpdate || _loadQueue.Count != 0 || _extractQueue.Count != 0 || _pendingJobs.Count != 0)) return;
            if (!_terrain.drawTreesAndFoliage) { _indirectFailure = "Native foliage was disabled during upload."; return; }
            SetFoliageTakeover(true);
            if (!_ownsFoliageRendering) return;
            SetRenderEnabled(true);
            _preparingIndirect = false;
#if UNITY_EDITOR
            StopTrackingEditorHandoff(this);
#endif
        }

        #region combined public API

        public void Refresh()
        {
            Shutdown();
            _indirectFailure = null;
            _indirectLayerMask = 0;
            if (isActiveAndEnabled)
                Initialize();
        }

        // trees-only refresh - avoids tearing down and rebuilding detail streaming state
        private void RefreshTrees()
        {
            if (!canUseIndirectRendering || GPUBatcherSystem == null) return;
            if (_runningIndirect) { Refresh(); return; }
            ShutdownTrees();
            RefreshTerrainDataCaches();
            InitializeTrees();
        }

        // returns null if trees aren't registered yet
        public InstanceLink[] GetTreeInstanceLinks()
        {
            if (!_treesRegistered) return null;
            var all = new List<InstanceLink>();
            foreach (var kvp in _treeChunkData)
            {
                var chunkLink = new ChunkLink(kvp.Key);
                int count = kvp.Value.instanceCount;
                for (int i = 0; i < count; i++)
                {
                    var link = GetInstanceLink(chunkLink, i);
                    if (link.isValid) all.Add(link);
                }
            }
            return all.Count > 0 ? all.ToArray() : null;
        }

        protected override void OnChunkWritten(int chunkId)
        {
            if (_runningIndirect && _pendingIndirectWrites.TryGetValue(chunkId, out int expected))
            {
                _pendingIndirectWrites.Remove(chunkId);
                if (registration.GetTotalChunkInstanceCount(new ChunkLink(chunkId)) != expected)
                    _indirectFailure = "A vegetation chunk could not be fully uploaded.";
            }
            if (!_treeChunkData.ContainsKey(chunkId)) return;
            OnTreeChunkWrittenInternal(chunkId);
        }

        #endregion

        #region static initialization

        // dispose static NativeCollections before domain reload to prevent leaks
        internal static void DisposeStaticNativeCollections()
        {
            if (s_targetChunkBits.IsCreated) s_targetChunkBits.Dispose();
            if (s_syncBoundsMinMax.IsCreated) s_syncBoundsMinMax.Dispose();
            DisposeAllJobBuffers();
        }

        // clear static caches on subsystem registration
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void RuntimeStaticInitialize()
        {
            foliageOwnershipChanged = null;
#if UNITY_EDITOR
            UnityEditor.EditorApplication.update -= PumpEditorHandoffs;
            s_preparingTerrains.Clear();
            s_handoffSnapshot.Clear();
            s_savingScenes.Clear();
            s_closingScenes.Clear();
            GPUBatcherTerrainDetailOverride.onAnyOverrideChanged -= OnAnyDetailOverrideChanged;
#endif
            s_activeRegisterers.Clear();
            s_budgetResetFrame = 0;
            s_extractBudget = 0;
            s_unloadBudget = 0;
            s_pendingJobCount = 0;
            s_treeRenderDistance = float.MaxValue;
            s_detailRenderDistance = float.MaxValue;
            DisposeStaticNativeCollections();
            s_chunkSortBuffer.Clear();
        }

#if UNITY_EDITOR
        private static void OnAnyDetailOverrideChanged()
        {
            foreach (var reg in s_activeRegisterers)
            {
                if (reg == null) continue;
                reg._rendererHashDirty = true;
                reg.CheckForDetailPrototypeChanges();
            }
        }
#endif

        #endregion
    }
}
