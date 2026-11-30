// Copyright (c) 2026 Milk_Drinker01. All rights reserved.
// Editor-only partial: OnValidate, settings hash, editor update loop, undo/redo.

#if UNITY_EDITOR
using System.Collections.Generic;
using Unity.Collections;
using Unity.Mathematics;
using Unity.Jobs;
using UnityEngine;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine.SceneManagement;

namespace Fraxinus.GPUBatcher
{
    public partial class TerrainGPUBatcherRegisterer
    {
        #region OnValidate

        // cached previous values for change detection
        private int _prevSettingsHash = int.MinValue;
        private bool _refreshScheduled;

        private int ComputeSettingsHash()
        {
            var h = new System.HashCode();
            h.Add(_treeChunkSize);
            h.Add(_requestedDetailChunkSize);
            h.Add(_useUnityTransforms);
            h.Add(_useStreaming);
            h.Add(_preservePrototypeLayers);
            h.Add(_snapCrossfadeOnStart);
            var config = GPUBatcherConfig.instance;
            if (config != null)
            {
                h.Add(config.terrainMaxUploadsPerFrame);
                h.Add(config.terrainMaxUnloadsPerFrame);
                h.Add(config.terrainMaxConcurrentJobs);
            }
            return h.ToHashCode();
        }

        private void OnValidate()
        {
            if (_treeChunkSize < 1f) _treeChunkSize = 1f;

            // don't refresh if not initialized yet
            if (!_registered) return;
            if (!_runningIndirect) SetFoliageTakeover(_disableBuiltInRendering && isActiveAndEnabled);

            // check if any setting that affects registration changed
            int currentHash = ComputeSettingsHash();
            if (currentHash != _prevSettingsHash && _prevSettingsHash != int.MinValue)
            {
                _prevSettingsHash = currentHash;

                // batch changes with delayCall (OnValidate fires per-field)
                if (!_refreshScheduled)
                {
                    _refreshScheduled = true;
                    UnityEditor.EditorApplication.delayCall += () =>
                    {
                        _refreshScheduled = false;
                        if (this != null && enabled)
                        {
#if DEBUG
                            if (_enableDebugLogging)
                                Debug.Log("TerrainGPUBatcherRegisterer: Settings changed, refreshing...");
#endif
                            Refresh();
                        }
                    };
                }
            }
            else
            {
                _prevSettingsHash = currentHash;
            }
        }

        #endregion

        #region OnTerrainChanged

        private TerrainChangedFlags _pendingTerrainFlags;

        // called by Unity when terrain data changes - just accumulates flags,
        // processed once per editor frame in EditorUpdate
        private void OnTerrainChanged(TerrainChangedFlags flags)
        {
            if (!_registered) return;
            _pendingTerrainFlags |= flags;
        }

        private void ProcessPendingTerrainChanges()
        {
            if (this == null || !enabled || !_registered || !canUseIndirectRendering) return;

            var flags = _pendingTerrainFlags;
            _pendingTerrainFlags = 0;

            if ((flags & TerrainChangedFlags.FlushEverythingImmediately) != 0)
            {
                RefreshTerrainDataCaches();
                Refresh();
                return;
            }

            if ((flags & TerrainChangedFlags.TreeInstances) != 0)
                CheckForTreeChanges();

            if ((flags & TerrainChangedFlags.RemoveDirtyDetailsImmediately) != 0)
            {
                CheckForDetailPrototypeChanges();

                // while painting, the custom painting path handles detail layer changes
                // while NOT painting, scan all loaded patches (catches procedural tools, scripts, etc.)
                bool isActuallyPainting = _wasPainting
                    && UnityEditor.Selection.activeGameObject == _terrain.gameObject;
                if (!isActuallyPainting)
                    ScanAllLoadedPatches();
            }

            // heightmap/holes edits invalidate cached NativeArrays used by detail extraction
            if ((flags & TerrainChangedFlags.Heightmap) != 0 && _detailsInitialized)
            {
                RefreshCachedHeightmap();
                ForceReloadAllLoadedChunks();
            }

            if ((flags & TerrainChangedFlags.Holes) != 0 && _detailsInitialized)
            {
                RefreshCachedHoles();
                ForceReloadAllLoadedChunks();
            }
        }

        #endregion

        #region Editor Update Loop

        private static readonly HashSet<TerrainGPUBatcherRegisterer> s_preparingTerrains = new();
        private static readonly List<TerrainGPUBatcherRegisterer> s_handoffSnapshot = new();
        private static readonly HashSet<int> s_savingScenes = new();
        private static readonly HashSet<int> s_closingScenes = new();
        private static bool s_exitingEditor;
        private static bool s_recoverLoadedTerrains;

        private bool IsMainStageTerrain() => !EditorUtility.IsPersistent(this) &&
            !EditorSceneManager.IsPreviewSceneObject(gameObject) &&
            StageUtility.GetStageHandle(gameObject) == StageUtility.GetMainStageHandle();

        private bool CanPreviewEditorTerrain()
        {
            var scene = gameObject.scene;
            return !s_exitingEditor && !EditorApplication.isPlayingOrWillChangePlaymode &&
                scene.IsValid() && scene.isLoaded && IsMainStageTerrain() &&
                StageUtility.GetCurrentStageHandle() == StageUtility.GetMainStageHandle() &&
                !SceneVisibilityManager.instance.IsHidden(scene) && !SceneVisibilityManager.instance.IsHidden(gameObject) &&
                !s_savingScenes.Contains(scene.handle) && !s_closingScenes.Contains(scene.handle);
        }

        private static void TrackEditorHandoff(TerrainGPUBatcherRegisterer terrain)
        {
            if (s_preparingTerrains.Add(terrain) && s_preparingTerrains.Count == 1)
                EditorApplication.update += PumpEditorHandoffs;
        }

        private static void StopTrackingEditorHandoff(TerrainGPUBatcherRegisterer terrain)
        {
            if (s_preparingTerrains.Remove(terrain) && s_preparingTerrains.Count == 0)
                EditorApplication.update -= PumpEditorHandoffs;
        }

        // A stationary Scene view or paused Game view may produce no player frames.
        // Drive only the work needed for outstanding foliage ownership transitions.
        private static void PumpEditorHandoffs()
        {
            if (Application.isPlaying ? !EditorApplication.isPaused : s_exitingEditor || EditorApplication.isPlayingOrWillChangePlaymode) return;
            s_handoffSnapshot.Clear();
            s_handoffSnapshot.AddRange(s_preparingTerrains);
            var camera = Camera.main;
            var positions = new NativeList<float3>(1, Allocator.Temp);
            try
            {
                if (camera) positions.Add(camera.transform.position);
                if (!Application.isPlaying)
                {
                    foreach (SceneView view in SceneView.sceneViews)
                        if (view && Backends.Indirect.IndirectViewAdapter.IsMainStageSceneView(view.camera))
                            positions.Add(view.camera.transform.position);
                }
                ResetStreamingBudget();
                GPUBatcherRenderer system = null;
                foreach (var terrain in s_handoffSnapshot)
                {
                    if (!terrain || !terrain._preparingIndirect) continue;
                    if (!terrain.ValidateIndirectView()) continue;
                    system = terrain.GPUBatcherSystem;
                    if (!terrain._useStreaming || !terrain._detailsInitialized ||
                        terrain._usedIndirectDetailLayers.Length == 0 || positions.Length == 0) continue;
                    terrain.UpdateTargetChunks(positions);
                    terrain.ProcessPatchQueues(resetFrameBudget: false);
                    terrain._firstUpdate = false;
                }
                JobHandle.ScheduleBatchedJobs();
                // Commit staged tree/detail writes. This can deliver final chunk-written notifications.
                system?.FlushStagedUploads();
                foreach (var terrain in s_handoffSnapshot)
                    if (terrain && terrain._preparingIndirect && terrain.ValidateIndirectView()) terrain.TryFinishIndirectTakeover();
                if (s_preparingTerrains.Count == 0)
                {
                    if (!Application.isPlaying) EditorApplication.QueuePlayerLoopUpdate();
                    UnityEditorInternal.InternalEditorUtility.RepaintAllViews();
                }
            }
            finally
            {
                positions.Dispose();
                s_handoffSnapshot.Clear();
            }
        }

        private void AttachEditorTick()
        {
            EditorApplication.update -= EditorUpdate;
            EditorApplication.update += EditorUpdate;
        }

        private void EditorUpdate()
        {
            if (!this || !isActiveAndEnabled || Application.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode ||
                EditorApplication.isCompiling || EditorApplication.isUpdating || s_exitingEditor) return;
            if (!s_activeRegisterers.Contains(this))
            {
                if (!gameObject.scene.isLoaded || !IsMainStageTerrain()) return;
                TrackEnabledTerrain();
            }
            ObserveBackend();
            if (GPUBatcherRenderer.selectedBackend == GPUBatcherBackendKind.Indirect)
            {
                if (!CanPreviewEditorTerrain())
                {
                    if (_runningIndirect) { Shutdown(); _retryRegistration = true; }
                    return;
                }
                if (!_registered && _retryRegistration && canUseIndirectRendering) Initialize();
                if (!_runningIndirect || !ValidateIndirectView()) return;
            }
            else if (!_registered && _retryRegistration && CanPreviewEditorTerrain() && canUseIndirectRendering)
                Initialize();
            if (!_registered) return;

            if (GPUBatcherSystem != null && GPUBatcherConfig.instance.debugDisableCulling)
                return;

            if (_pendingTerrainFlags != 0)
                ProcessPendingTerrainChanges();

            UpdatePaintingState();
            DoDetailEditorUpdate();
        }

        #endregion

        #region Public Accessors (for custom inspector)

        public bool isTreesRegistered => _treesRegistered;
        public bool isDetailsRegistered => GPUBatcherSystem != null && _detailsInitialized;
        public int treeChunkCount => _treeChunkData.Count;
        public int treeInstanceCount => _totalTreeInstances;
        public float treeCullDistance => _terrain != null ? _terrain.treeDistance : 0f;

        #endregion

        #region Static Editor Initialization

        [UnityEditor.InitializeOnLoadMethod]
        private static void EditorStaticInitialize()
        {
            ScheduleLoadedTerrainRecovery();
            UnityEditor.Undo.undoRedoPerformed -= OnGlobalUndoRedo;
            UnityEditor.Undo.undoRedoPerformed += OnGlobalUndoRedo;
            EditorSceneManager.sceneSaving += OnPreviewSceneSaving;
            EditorSceneManager.sceneSaved += OnPreviewSceneSaved;
            EditorSceneManager.sceneClosing += OnPreviewSceneClosing;
            EditorSceneManager.sceneClosed += OnPreviewSceneClosed;
            AssemblyReloadEvents.beforeAssemblyReload += EndEditorPreviews;
            EditorApplication.quitting += EndEditorPreviews;
            EditorApplication.playModeStateChanged += OnPreviewModeChanged;
            PrefabStage.prefabStageOpened += OnPreviewPrefabStageOpened;
        }

        private static void ScheduleLoadedTerrainRecovery()
        {
            s_recoverLoadedTerrains = true;
            EditorApplication.update -= RecoverLoadedTerrains;
            EditorApplication.update += RecoverLoadedTerrains;
        }

        // An existing open scene can survive a domain reload without a usable
        // scene/stage in its first OnEnable. Rediscover enabled sources on a normal
        // editor tick and let each source retry view readiness independently.
        internal static void RecoverLoadedTerrains()
        {
            if (!s_recoverLoadedTerrains || EditorApplication.isCompiling || EditorApplication.isUpdating) return;
            EditorApplication.update -= RecoverLoadedTerrains;
            s_recoverLoadedTerrains = false;
            if (Application.isPlaying || EditorApplication.isPlayingOrWillChangePlaymode || s_exitingEditor) return;
            // Native Terrain's active list is already indexed. Each domain reload or
            // return to Edit mode needs only one scan; enabled components then own their ticks.
            foreach (var terrain in Terrain.activeTerrains)
            {
                if (!terrain || !terrain.TryGetComponent<TerrainGPUBatcherRegisterer>(out var reg) ||
                    !reg.isActiveAndEnabled || reg._registered || !reg.CanPreviewEditorTerrain()) continue;
                reg.AttachEditorTick();
                reg.EditorUpdate();
            }
        }

        private static void OnPreviewPrefabStageOpened(PrefabStage stage)
        {
            if (Application.isPlaying) return;
            foreach (var reg in s_activeRegisterers)
                if (reg && reg._runningIndirect) { reg.Shutdown(); reg._retryRegistration = true; }
        }

        private static void EndEditorPreviews()
        {
            s_exitingEditor = true;
            foreach (var reg in s_activeRegisterers)
                if (reg && !Application.IsPlaying(reg.gameObject)) { reg.Shutdown(); reg.RestoreOwnedFoliage(); }
        }

        private static void OnPreviewModeChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode) EndEditorPreviews();
            else if (state == PlayModeStateChange.EnteredEditMode)
            {
                s_exitingEditor = false;
                ScheduleLoadedTerrainRecovery();
                foreach (var reg in s_activeRegisterers)
                    if (reg) reg._retryRegistration = true;
            }
        }

        // Terrain serializes drawTreesAndFoliage. Suspend both submissions during
        // the save and release only values actually owned by this registerer.
        private static void SuspendScenePreview(Scene scene)
        {
            foreach (var reg in s_activeRegisterers)
            {
                if (!reg || Application.IsPlaying(reg.gameObject) || reg.gameObject.scene != scene) continue;
                reg.Shutdown();
                reg.RestoreOwnedFoliage();
                reg._retryRegistration = true;
            }
        }
        private static void OnPreviewSceneSaving(Scene scene, string path)
        {
            if (Application.isPlaying) return;
            s_savingScenes.Add(scene.handle);
            SuspendScenePreview(scene);
        }
        private static void OnPreviewSceneSaved(Scene scene) => s_savingScenes.Remove(scene.handle);
        private static void OnPreviewSceneClosing(Scene scene, bool removing)
        {
            if (Application.isPlaying) return;
            s_closingScenes.Add(scene.handle);
            SuspendScenePreview(scene);
        }
        private static void OnPreviewSceneClosed(Scene scene)
        {
            s_savingScenes.Remove(scene.handle);
            s_closingScenes.Remove(scene.handle);
        }

        private static void OnGlobalUndoRedo()
        {
            foreach (var registerer in s_activeRegisterers)
            {
                if (registerer != null && registerer.enabled && registerer._registered && registerer.canUseIndirectRendering)
                {
                    registerer.CheckForTreeChanges();
                    registerer.CheckForDetailPrototypeChanges();
                    registerer.ScanAllLoadedPatches();
                }
            }
        }

        #endregion
    }
}
#endif
