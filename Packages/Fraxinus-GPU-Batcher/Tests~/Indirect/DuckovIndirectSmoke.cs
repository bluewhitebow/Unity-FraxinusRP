using System;
using System.Collections;
using System.IO;
using System.Reflection;
using Fraxinus.GPUBatcher;
using FraxinusEngine.Rendering.Ultra;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

public static class DuckovIndirectSmoke
{
    const int Size = 256;
    const BindingFlags Fields = BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Instance;
    static readonly string Folder = Path.GetFullPath("SmokeResults");
    static readonly Vector3[] Centers = {
        new Vector3(-1.6f,-1.1f,0), new Vector3(1.55f,-0.95f,0),
        new Vector3(-1.3f,1.35f,0), new Vector3(1.4f,1.15f,0),
        new Vector3(18,0,0), new Vector3(22,0,0)
    };

    public static void Run()
    {
        Directory.CreateDirectory(Folder);
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var config = GPUBatcherConfig.instance;
        var originalBackend = config.backend;
        RenderTexture target = null;
        try
        {
            GPUBatcherRenderer.Shutdown();
            GPUBatcherRenderer.ClearShutdownGuard();
            var camera = new GameObject("Indirect Smoke Camera", typeof(Camera)).GetComponent<Camera>();
            camera.tag = "MainCamera";
            camera.transform.position = new Vector3(0,0,-9);
            camera.orthographic = true;
            camera.orthographicSize = 3.4f;
            camera.nearClipPlane = .1f;
            camera.farClipPlane = 30;
            camera.clearFlags = CameraClearFlags.SolidColor;
            camera.backgroundColor = new Color(.05f,.03f,.15f,1);
            camera.allowHDR = camera.allowMSAA = false;
            camera.cullingMask = 1;
            camera.gameObject.AddComponent<UltraAdditionalCameraData>();
            target = new RenderTexture(Size,Size,24,RenderTextureFormat.ARGB32);
            target.Create();
            camera.targetTexture = target;
            var light = new GameObject("Smoke Sun",typeof(Light)).GetComponent<Light>();
            light.type = LightType.Directional;
            light.intensity = 1.5f;
            light.transform.rotation = Quaternion.Euler(24,18,0);
            RenderSettings.sun = light;
            RenderSettings.ambientMode = AmbientMode.Flat;
            RenderSettings.ambientLight = Color.gray;
            RenderSettings.fog = false;
            var rock = AssetDatabase.LoadAssetAtPath<Material>("Assets/TerrainDemo/Materials/Rock.mat");
            var mesh = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
            if (!rock || !mesh) throw new InvalidOperationException("Rock or cube missing");
            config.initialPoolCapacity = 16;
            config.initialChunkCount = 16;
            config.useBakedOcclusionCulling = false;
            config.SetGPUOcclusionCulling(false);
            config.enableDebugLogging = true;
            Render(camera, target);
            var empty = Capture(target,"empty");
            var brg = RunBackend(GPUBatcherBackendKind.BRG, config, camera, target, mesh, rock);
            var indirect = RunBackend(GPUBatcherBackendKind.Indirect, config, camera, target, mesh, rock);
            int bp=0, ip=0, overlap=0, union=0, magenta=0, colorMismatches=0;
            int[] brgAt = new int[4], indirectAt = new int[4];
            for(int y=0; y<Size; ++y) for(int x=0; x<Size; ++x)
            {
                int i=y*Size+x;
                bool b = Delta(brg[i],empty[i])>20, v = Delta(indirect[i],empty[i])>20;
                if(b) bp++; if(v) ip++; if(v&&b) overlap++; if(v||b) union++;
                if(v && b && Delta(brg[i],indirect[i])>2) colorMismatches++;
                if(indirect[i].r>180 && indirect[i].g<50 && indirect[i].b>180) magenta++;
                int quadrant=(x<Size/2?0:1)+(y<Size/2?0:2);
                if(b) brgAt[quadrant]++; if(v) indirectAt[quadrant]++;
            }
            float iou=(float)overlap/Mathf.Max(1,union);
            string summary=$"device={SystemInfo.graphicsDeviceType}, BRG pixels={bp}, Indirect pixels={ip}, silhouetteIoU={iou:F4}, magenta={magenta}, colorMismatchPixels={colorMismatches}, BRG quadrants={string.Join(",",brgAt)}, Indirect quadrants={string.Join(",",indirectAt)}";
            File.WriteAllText(Path.Combine(Folder,"results.txt"),summary);
            Debug.Log("INDIRECT_SMOKE "+summary);
            for(int i=0;i<4;++i)
                if(brgAt[i]<100 || indirectAt[i]<100) throw new Exception("Missing geometry in quadrant "+i);
            if(iou<.90f || magenta>10 || union>Size*Size*.4f)
                throw new Exception("Silhouette or shader error: "+summary);
            if(colorMismatches > Mathf.Max(1, overlap / 100))
                throw new Exception("GBuffer lighting differs from BRG: "+summary);
            Debug.Log("INDIRECT_SMOKE_PASS");
        }
        catch(Exception ex) { Debug.LogError("INDIRECT_SMOKE_FAIL "+ex); throw; }
        finally
        {
            GPUBatcherRenderer.Shutdown();
            GPUBatcherRenderer.ClearShutdownGuard();
            config.backend = originalBackend;
            if(target) { target.Release(); UnityEngine.Object.DestroyImmediate(target); }
        }
    }

    static Color32[] RunBackend(GPUBatcherBackendKind backend, GPUBatcherConfig config, Camera camera, RenderTexture target, Mesh mesh, Material rock)
    {
        GPUBatcherRenderer.Shutdown();
        GPUBatcherRenderer.ClearShutdownGuard();
        config.backend=backend;
        var renderer=GPUBatcherRenderer.instance;
        if(renderer==null || !renderer.isInitialized || GPUBatcherRenderer.selectedBackend!=backend)
            throw new InvalidOperationException("Backend initialization failed: "+backend);
        var signature=new RenderSignature {asset=new PrototypeData {
            mesh=mesh, materials=new[]{rock}, lodReferenceSize=1, lodScreenSizes=new[]{0.001f},
            lodFadeTransitionWidths=new[]{0f}, lodShadowCastingModes=new[]{ShadowCastingMode.Off},
            lodMotionVectorModes=new[]{MotionVectorGenerationMode.Camera}
        }, renderingLayerMask=1, motionVectorMode=MotionVectorGenerationMode.Camera};
        int proto=renderer.RegisterRenderSignature(signature);
        if(proto<0) throw new InvalidOperationException("Rejected prototype: "+backend);
        int chunk=renderer.AllocateChunk();
        var items=new NativeArray<InstanceData>(Centers.Length,Allocator.TempJob);
        try {
            for(int i=0;i<items.Length;++i) items[i]=new InstanceData {
                position=(float3)Centers[i], rotation=quaternion.identity,
                scale=new float3(.9f+0.08f*i, .8f+0.07f*i, .7f), signatureIndex=proto, color=new Color32(255,255,255,255)
            };
            renderer.WriteChunk(chunk,items,new Bounds(new Vector3(10,0,0),new Vector3(29,5,3)),1000,1000);
        } finally { items.Dispose(); }
        for(int frame=0;frame<3;frame++) Render(camera,target);
        var image=Capture(target,backend.ToString());
        // Test-only readback: this sync point follows the rendered target and is never used by the backend.
        var type = typeof(GPUBatcherRenderer);
        bool hasBRG = type.GetField("_brg",Fields).GetValue(renderer) != null;
        if(hasBRG != (backend == GPUBatcherBackendKind.BRG))
            throw new Exception($"Incorrect BRG ownership for {backend}, hasBRG={hasBRG}");
        var pool = (IList)type.GetField("_cameraBufferPool",Fields).GetValue(renderer);
        if(pool.Count == 0) throw new Exception("No camera buffers for "+backend);
        object view=pool[0];
        var args=(GraphicsBuffer)view.GetType().GetField("indirectArgsBuffer",Fields).GetValue(view);
        var words=new uint[args.count];
        args.GetData(words);
        var ranges=(Array)type.GetField("_camRanges",Fields).GetValue(renderer);
        var count=(int)type.GetField("_camRangeCount",Fields).GetValue(renderer);
        int draws=0;
        uint visible=0;
        for(int j=0;j<count;++j)
        {
            object range = ranges.GetValue(j);
            var rt=range.GetType();
            int first=(int)rt.GetField("begin",Fields).GetValue(range);
            int used=(int)rt.GetField("count",Fields).GetValue(range);
            for(int k=first;k<first+used;++k)
            {
                if(words[k*5] == 0) throw new Exception("Missing indexCount for active draw");
                visible += words[k*5+1];
                ++draws;
            }
        }
        string counts=$"backend={backend}, nativeBRG={hasBRG}, activeCommands={draws}, GPUVisible={visible}/{Centers.Length}";
        File.WriteAllText(Path.Combine(Folder,backend+"-counts.txt"),counts);
        Debug.Log("INDIRECT_SMOKE_ARGS "+counts);
        if(visible != 4 || draws != 1) throw new Exception("Active draw argument mismatch: "+counts);
        return image;
    }

    static void Render(Camera camera, RenderTexture target)
    {
        var request=new RenderPipeline.StandardRequest {destination=target};
        RenderPipeline.SubmitRenderRequest(camera,request);
    }

    static Color32[] Capture(RenderTexture target,string name)
    {
        var previous=RenderTexture.active;
        var tex=new Texture2D(Size,Size,TextureFormat.RGBA32,false);
        try
        {
            RenderTexture.active=target;
            tex.ReadPixels(new Rect(0,0,Size,Size),0,0); tex.Apply();
            File.WriteAllBytes(Path.Combine(Folder,name+".png"),tex.EncodeToPNG());
            return tex.GetPixels32();
        }
        finally { RenderTexture.active=previous; UnityEngine.Object.DestroyImmediate(tex); }
    }

    static int Delta(Color32 a,Color32 b) => Mathf.Max(Mathf.Abs(a.r-b.r),Mathf.Max(Mathf.Abs(a.g-b.g),Mathf.Abs(a.b-b.b)));
}
