using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Fraxinus.GPUBatcher;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;
using Object = UnityEngine.Object;

// Copy into Assets/Editor in a disposable Duckov project. Run without -quit.
[InitializeOnLoad]
public static class DuckovTerrainIndirectSwitch
{
    const string ScenePath = "Assets/TerrainDemo/Terrain Demo.unity";
    const string Key = "Duckov.TerrainIndirectSwitch.";
    const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
    static RenderTexture target;

    static DuckovTerrainIndirectSwitch() { EditorApplication.update += Tick; }

    public static void Run()
    {
        SessionState.SetInt(Key + "original", (int)GPUBatcherConfig.instance.backend);
        SelectBackend(GPUBatcherBackendKind.BRG);
        EditorSceneManager.OpenScene(ScenePath, OpenSceneMode.Single);
        SessionState.SetString(Key + "deadline", DateTime.UtcNow.AddMinutes(3).Ticks.ToString());
        SessionState.SetInt(Key + "stage", 1);
        EditorApplication.EnterPlaymode();
    }

    static void SelectBackend(GPUBatcherBackendKind backend)
    {
        var settings = new SerializedObject(GPUBatcherConfig.instance);
        settings.FindProperty("backend").enumValueIndex = (int)backend;
        settings.ApplyModifiedPropertiesWithoutUndo();
    }

    static void Tick()
    {
        int stage = SessionState.GetInt(Key + "stage", 0);
        if (stage == 0) return;
        try
        {
            if (DateTime.UtcNow.Ticks > long.Parse(SessionState.GetString(Key + "deadline", "0")))
                throw new TimeoutException("Timed out at Terrain switch stage " + stage);
            if (!Application.isPlaying || Time.frameCount < 3 || !Camera.main) return;
            var renderer = GPUBatcherRenderer.hasInstance ? GPUBatcherRenderer.instance : null;
            var backend = stage % 2 == 1 ? GPUBatcherBackendKind.BRG : GPUBatcherBackendKind.Indirect;
            if (renderer == null || !renderer.isInitialized || GPUBatcherRenderer.selectedBackend != backend) return;
            var camera = Camera.main;
            if (!target)
            {
                target = new RenderTexture(480, 300, 24, RenderTextureFormat.ARGB32);
                target.Create();
                camera.targetTexture = target;
            }
            var tiles = Object.FindObjectsOfType<TerrainGPUBatcherRegisterer>(true)
                .Where(tile => tile.gameObject.scene.path == ScenePath).ToArray();
            var rejected = tiles.FirstOrDefault(tile => tile.hasUnsupportedTerrainContent);
            if (rejected) throw new Exception(rejected.terrainBatchingFailureReason);
            bool ready = tiles.Length == 9 && tiles.All(tile => tile.registration.isRegistered &&
                tile.ownsFoliageRendering && !tile.GetComponent<Terrain>().drawTreesAndFoliage &&
                tile.treeInstanceCount == 10000 && tile.isDetailsRegistered);
            if (!ready)
            {
                if (!EditorApplication.isPaused) Render(camera);
                return;
            }

            bool hasBRG = Member(renderer, "_brg") != null;
            if (hasBRG != (backend == GPUBatcherBackendKind.BRG))
                throw new Exception("Unexpected BatchRendererGroup allocation for " + backend);
            Render(camera);
            if (backend == GPUBatcherBackendKind.Indirect && !HasVisibleTreeLodsAndDetails(renderer)) return;
            Debug.Log($"TERRAIN_SWITCH stage={stage}, backend={backend}, paused={EditorApplication.isPaused}, tiles={tiles.Length}, trees={tiles.Sum(tile => tile.treeInstanceCount)}");
            if (stage == 4)
            {
                if (!EditorApplication.isPaused) throw new Exception("Paused handoff resumed Play mode.");
                Finish(0, "PASS nine tiles completed BRG, Indirect, BRG and paused Indirect.");
                return;
            }
            if (stage == 3) EditorApplication.isPaused = true;
            SessionState.SetInt(Key + "stage", stage + 1);
            SelectBackend(backend == GPUBatcherBackendKind.BRG ? GPUBatcherBackendKind.Indirect : GPUBatcherBackendKind.BRG);
        }
        catch (Exception error) { Finish(1, error.ToString()); }
    }

    static void Render(Camera camera) =>
        RenderPipeline.SubmitRenderRequest(camera, new RenderPipeline.StandardRequest { destination = target });

    static object Member(object obj, string name) => obj.GetType().GetField(name, Fields).GetValue(obj);

    // Read back only in the test, after a render request. Use the exact offset and material
    // recorded by the raster pass for this frame instead of counting reserved command slots.
    static bool HasVisibleTreeLodsAndDetails(GPUBatcherRenderer renderer)
    {
        var frames = (IDictionary)Member(renderer, "_indirectFrames");
        var lods = new HashSet<int>();
        bool rock = false;
        foreach (DictionaryEntry entry in frames)
        {
            var draws = (IList)Member(entry.Value, "draws");
            if (draws.Count == 0) continue;
            var args = (GraphicsBuffer)Member(entry.Key, "indirectArgsBuffer");
            var words = new uint[args.count];
            args.GetData(words);
            foreach (var draw in draws)
            {
                int index = (int)Member(draw, "argsOffsetBytes") / sizeof(uint);
                if (words[index] == 0 || words[index + 1] == 0) continue;
                string material = ((Material)Member(draw, "material")).name;
                if (material.StartsWith("Rock", StringComparison.Ordinal)) rock = true;
                for (int lod = 0; lod < 3; lod++)
                    if (material.Contains("Tree LOD " + lod)) lods.Add(lod);
            }
        }
        return rock && lods.Count >= 2;
    }

    static void Finish(int code, string message)
    {
        SessionState.SetInt(Key + "stage", 0);
        EditorApplication.isPaused = false;
        SelectBackend((GPUBatcherBackendKind)SessionState.GetInt(Key + "original", 0));
        if (target)
        {
            if (Camera.main) Camera.main.targetTexture = null;
            target.Release();
            Object.DestroyImmediate(target);
        }
        if (code == 0) Debug.Log("TERRAIN_SWITCH " + message);
        else Debug.LogError("TERRAIN_SWITCH " + message);
        EditorApplication.Exit(code);
    }
}
