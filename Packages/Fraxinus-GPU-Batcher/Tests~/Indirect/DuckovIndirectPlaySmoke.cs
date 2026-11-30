using System;
using System.IO;
using Fraxinus.GPUBatcher;
using FraxinusEngine.Rendering.Ultra;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

[InitializeOnLoad]
public static class DuckovIndirectPlaySmoke
{
    const string Key = "Duckov.Indirect.PlaySmoke.";
    static GPUBatcherGameObjectGroup owned, mixed, untouched;
    static MeshRenderer rock, mixedRock, unsupportedRock, optOutRock;
    static Terrain terrain;
    static TerrainGPUBatcherRegisterer terrainRegisterer;
    static int stageFrame;

    static DuckovIndirectPlaySmoke() { EditorApplication.update += Tick; }

    public static void Run()
    {
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        SessionState.SetString(Key + "deadline", DateTime.UtcNow.AddMinutes(3).Ticks.ToString());
        SessionState.SetInt(Key + "stage", 1);
        EditorApplication.EnterPlaymode();
    }

    static void Tick()
    {
        int stage = SessionState.GetInt(Key + "stage", 0);
        if (stage == 0) return;
        try
        {
            if (DateTime.UtcNow.Ticks > long.Parse(SessionState.GetString(Key + "deadline", "0")))
                throw new TimeoutException("Timed out waiting for stage "+stage);
            if (!EditorApplication.isPlaying || !Application.isPlaying) return;
            switch (stage)
            {
                case 1:
                    Setup();
                    Advance(2);
                    break;
                case 2:
                    if (!rock.forceRenderingOff || !rock.GetComponent<GPUBatcherGameObjectLink>().instanceLink.isValid) return;
                    CheckSources();
                    owned.enabled = false;
                    Assert(!rock.forceRenderingOff && !rock.GetComponent<GPUBatcherGameObjectLink>().instanceLink.isValid, "disable must return the rock to its scene renderer");
                    owned.enabled = true;
                    Advance(3);
                    break;
                case 3:
                    if (!rock.forceRenderingOff) return;
                    new GameObject("Second active game camera").AddComponent<Camera>();
                    Advance(4);
                    break;
                case 4:
                    if (stageFrame == Time.frameCount || rock.forceRenderingOff) return;
                    CheckSources();
                    Assert(!rock.GetComponent<GPUBatcherGameObjectLink>().instanceLink.isValid, "layer/camera fallback must unregister");
                    Finish(0, "PASS opted-in Rock acquired, released on disable, acquired again and released with second camera; mixed group, opt-out and Terrain retained sources");
                    break;
            }
        }
        catch (Exception ex) { Finish(1, "FAIL " + ex); }
    }

    static void Setup()
    {
        var config = GPUBatcherConfig.instance;
        GPUBatcherRenderer.Shutdown();
        GPUBatcherRenderer.ClearShutdownGuard();
        config.backend = GPUBatcherBackendKind.Indirect;
        config.initialPoolCapacity = 16;
        config.initialChunkCount = 16;
        config.useBakedOcclusionCulling = false;
        config.SetGPUOcclusionCulling(false);
        var camera = new GameObject("Single Game Camera").AddComponent<Camera>();
        camera.tag = "MainCamera";
        camera.cullingMask = 1;
        camera.transform.position = new Vector3(0,0,-12);
        camera.gameObject.AddComponent<UltraAdditionalCameraData>();
        Assert(Camera.allCamerasCount == 1 && Camera.main == camera, "expected exactly one main camera");
        Assert(GPUBatcherRenderer.canSubmitDraws && GPUBatcherRenderer.selectedBackend == GPUBatcherBackendKind.Indirect, "indirect capability unavailable");

        var td = new TerrainData { heightmapResolution = 33, size = new Vector3(32,2,32) };
        var terrainObject = Terrain.CreateTerrainGameObject(td);
        terrainObject.transform.position = Vector3.one * 300;
        terrain = terrainObject.GetComponent<Terrain>();
        terrain.drawTreesAndFoliage = true;
        terrainRegisterer = terrainObject.AddComponent<TerrainGPUBatcherRegisterer>();

        var prefab = AssetDatabase.LoadAssetAtPath<GameObject>("Assets/TerrainDemo/Prefabs/Rock.prefab");
        Assert(prefab && prefab.GetComponent<MeshRenderer>(), "Rock prefab missing");
        untouched = Group("Default opt-out", false);
        optOutRock = Source(untouched, prefab, "Default Rock", 5);
        untouched.ConvertChildren();
        mixed = Group("Mixed opt-in", true);
        mixedRock = Source(mixed, prefab, "Valid Rock", -3);
        unsupportedRock = Source(mixed, prefab, "Invalid shadow casting Rock", -1);
        unsupportedRock.shadowCastingMode = ShadowCastingMode.On;
        mixed.ConvertChildren();
        owned = Group("Opt-in Rock", true);
        rock = Source(owned, prefab, "Owned Rock", 1);
        owned.ConvertChildren();
        Assert(owned.isConverted && owned.instanceCount == 1 && mixed.instanceCount == 2, "normal conversion did not build the expected groups");
        CheckSources();
    }

    static GPUBatcherGameObjectGroup Group(string name, bool optIn)
    {
        var group = new GameObject(name).AddComponent<GPUBatcherGameObjectGroup>();
        group.allowIndirectRendering = optIn;
        return group;
    }

    static MeshRenderer Source(GPUBatcherGameObjectGroup group, GameObject prefab, string name, float x)
    {
        var go = UnityEngine.Object.Instantiate(prefab, group.transform);
        go.name = name;
        go.transform.position = new Vector3(x,0,0);
        var mr = go.GetComponent<MeshRenderer>();
        mr.lightProbeUsage = LightProbeUsage.Off;
        mr.reflectionProbeUsage = ReflectionProbeUsage.Off;
        mr.motionVectorGenerationMode = MotionVectorGenerationMode.Camera;
        return mr;
    }

    static void CheckSources()
    {
        Assert(terrain.drawTreesAndFoliage && !terrainRegisterer.canUseIndirectRendering, "native terrain foliage lost ownership");
        foreach (var renderer in new[]{mixedRock, unsupportedRock, optOutRock})
        {
            var link = renderer.GetComponent<GPUBatcherGameObjectLink>();
            Assert(renderer.enabled && !renderer.forceRenderingOff && link && !link.instanceLink.isValid, "source ownership lost: "+renderer.name);
        }
    }

    static void Assert(bool ok, string message) { if (!ok) throw new InvalidOperationException(message); }
    static void Advance(int stage)
    {
        stageFrame = Time.frameCount;
        SessionState.SetInt(Key + "stage",stage);
        Debug.Log("INDIRECT_PLAY stage "+stage);
    }
    static void Finish(int exitCode, string message)
    {
        SessionState.EraseInt(Key + "stage");
        string folder = Path.GetFullPath("SmokeResults");
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder,"play-results.txt"),message);
        if (exitCode == 0) Debug.Log("INDIRECT_PLAY_"+message); else Debug.LogError("INDIRECT_PLAY_"+message);
        EditorApplication.Exit(exitCode);
    }
}
