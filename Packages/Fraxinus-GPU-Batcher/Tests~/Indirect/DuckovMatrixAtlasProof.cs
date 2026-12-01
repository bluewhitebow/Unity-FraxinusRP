using System;
using System.Collections.Generic;
using System.Reflection;
using Fraxinus.GPUBatcher;
using FraxinusEngine.Rendering.Ultra;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

// Copy into Assets/Editor in the isolated D3D11 project and run DuckovMatrixAtlasProof.Run.
public static class DuckovMatrixAtlasProof
{
    const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static object Field(object obj, string name) => obj.GetType().GetField(name, Fields).GetValue(obj);

    public static void Run()
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var config = GPUBatcherConfig.instance;
        var saved = EditorJsonUtility.ToJson(config);
        var camera = new GameObject("Matrix atlas camera", typeof(Camera)).GetComponent<Camera>();
        camera.gameObject.AddComponent<UltraAdditionalCameraData>();
        camera.tag = "MainCamera";
        camera.transform.position = new Vector3(0, 0, -18);
        camera.allowMSAA = false;
        var target = new RenderTexture(240, 160, 24);
        target.Create();
        camera.targetTexture = target;
        try
        {
            GPUBatcherRenderer.Shutdown();
            GPUBatcherRenderer.ClearShutdownGuard();
            config.backend = GPUBatcherBackendKind.Indirect;
            config.indirectBufferMode = GPUBatcherBufferMode.Texture;
            config.initialPoolCapacity = 32;
            config.initialChunkCount = 16;
            config.useBakedOcclusionCulling = false;
            config.SetGPUOcclusionCulling(false);
            var renderer = GPUBatcherRenderer.instance;
            Need(renderer != null && GPUBatcherRenderer.activeIndirectBufferMode == GPUBatcherBufferMode.Texture, "Texture unavailable");
            var rock = AssetDatabase.LoadAssetAtPath<Material>("Assets/TerrainDemo/Materials/Rock.mat");
            var signature = new RenderSignature { asset = new PrototypeData
            {
                mesh = Resources.GetBuiltinResource<Mesh>("Cube.fbx"), materials = new[] { rock },
                lodReferenceSize = 1, lodScreenSizes = new[] { 0f },
                lodFadeTransitionWidths = new[] { 0f }, lodShadowCastingModes = new[] { ShadowCastingMode.Off },
                lodMotionVectorModes = new[] { MotionVectorGenerationMode.Camera }
            }, renderingLayerMask = 1, motionVectorMode = MotionVectorGenerationMode.Camera };
            int prototype = renderer.RegisterRenderSignature(signature);
            Need(prototype >= 0, "Prototype registration failed");
            var live = new List<int>();
            AddChunk(renderer, prototype, 257, live);

            void Render() => RenderPipeline.SubmitRenderRequest(camera,
                new RenderPipeline.StandardRequest { destination = target });
            for (int i = 0; i < 3; ++i) Render();
            var atlas = Field(renderer, "_indirectMatrixAtlas");
            Verify(renderer, atlas, live, "initial", full: true);
            ulong initialEpoch = (ulong)Field(atlas, "copiedEpoch");
            Render();
            Need((ulong)Field(atlas, "copiedEpoch") == initialEpoch, "An unchanged view dirtied the matrix atlas");

            renderer.MoveInstance(live[256], new float3(2, .25f, -1), quaternion.EulerXYZ(.4f, -.2f, .1f), new float3(.4f, 1.3f, .7f));
            renderer.FlushStagedUploads();
            Render();
            Verify(renderer, atlas, live, "single transformed instance", full: false);
            Need((ulong)Field(atlas, "copiedEpoch") > initialEpoch &&
                 (int)Field(atlas, "lastCopiedSlots") == 128 && (int)Field(atlas, "lastCopyDispatches") == 1,
                 "A single moved instance must update its one tile");

            var shift = new Vector3(100, 1, -50);
            renderer.ShiftInstances(shift);
            camera.transform.position += shift;
            Render();
            Verify(renderer, atlas, live, "floating origin", full: true);

            int previousCapacity = renderer.poolCapacity;
            AddChunk(renderer, prototype, 600, live, shift);
            Render();
            Need(renderer.poolCapacity > previousCapacity, "Fixture did not resize the matrix pool");
            Verify(renderer, atlas, live, "resized matrix pool", full: true);
            Debug.Log("MATRIX_ATLAS_PROOF_PASS");
        }
        finally
        {
            GPUBatcherRenderer.Shutdown();
            GPUBatcherRenderer.ClearShutdownGuard();
            EditorJsonUtility.FromJsonOverwrite(saved, config);
            camera.targetTexture = null;
            target.Release();
            UnityEngine.Object.DestroyImmediate(target);
        }
    }

    static void AddChunk(GPUBatcherRenderer renderer, int prototype, int count, List<int> live, Vector3 shift = default)
    {
        int chunk = renderer.AllocateChunk();
        var instances = new NativeArray<InstanceData>(count, Allocator.TempJob);
        try
        {
            for (int i = 0; i < count; ++i)
                instances[i] = new InstanceData { signatureIndex = prototype,
                    position = (float3)shift + new float3((i % 32 - 16) * .3f, (i / 32 - 8) * .3f, i * .002f),
                    rotation = quaternion.EulerXYZ(i * .013f, -.1f, .3f), scale = new float3(.11f, .22f, .08f),
                    color = new Color32(255, 255, 255, 255) };
            renderer.WriteChunk(chunk, instances, new Bounds(shift, new Vector3(15, 12, 5)), 200, 200);
        }
        finally { instances.Dispose(); }
        renderer.FlushStagedUploads();
        for (int i = 0; i < count; ++i)
        {
            int pool = renderer.GetChunkPoolIndex(chunk, i / renderer.poolSize);
            Need(pool >= 0, "Chunk pool assignment missing");
            live.Add(pool * renderer.poolSize + i % renderer.poolSize);
        }
    }

    static void Verify(GPUBatcherRenderer renderer, object atlas, List<int> live, string operation, bool full)
    {
        Need((bool)Field(atlas, "valid") && (ulong)Field(atlas, "copiedEpoch") == (ulong)Field(renderer, "_matrixAtlasEpoch"),
            operation + " has a stale atlas");
        Need((bool)Field(atlas, "lastCopyWasFull") == full, operation + " used an unexpected copy path");
        var matrixPool = (GraphicsBuffer)Field(renderer, "_matrixBuffer");
        var rt = ((RTHandle)Field(Field(atlas, "storage"), "texture")).rt;
        var source = AsyncGPUReadback.Request(matrixPool);
        var dest = AsyncGPUReadback.Request(rt, 0);
        source.WaitForCompletion();
        dest.WaitForCompletion();
        Need(!source.hasError && !dest.hasError, operation + " GPU readback failed");
        var a = source.GetData<uint>();
        var b = dest.GetData<uint>();
        foreach (int slot in live)
            for (int word = 12 * slot; word < 12 * (slot + 1); ++word)
                Need(a[word] == b[word], $"{operation} mismatched slot {slot} word {word % 12}");
        Debug.Log($"MATRIX_ATLAS {operation} liveSlots={live.Count} copiedSlots={Field(atlas, "lastCopiedSlots")} " +
            $"dispatches={Field(atlas, "lastCopyDispatches")} full={full}");
    }

    static void Need(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
