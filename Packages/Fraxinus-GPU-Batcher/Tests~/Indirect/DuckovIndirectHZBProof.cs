using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using Fraxinus.GPUBatcher;
using FraxinusEngine.Rendering.Ultra;
using Unity.Collections;
using Unity.Mathematics;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.Rendering;

// Run in a disposable project with the Terrain Demo and a graphics device.
[InitializeOnLoad]
public static class DuckovIndirectHZBProof
{
    const string Session = "Duckov.Indirect.HZBProof.";
    const string ProbeName = "HZB Known Probes";
    const int Front = 4, Behind = 12, Total = Front + Behind;
    const int Width = 480, Height = 320;
    const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
    static readonly string Results = Path.GetFullPath("SmokeResults/IndirectHZB");
    static GPUBatcherRenderer renderer;
    static Camera camera;
    static RenderTexture target;
    static MeshRenderer wall;
    static object capturedFrame;
    static int warmup;
    static readonly int[] probeSlots = new int[Total];

    static DuckovIndirectHZBProof() => EditorApplication.update += Tick;

    public static void Run() => Start(GPUBatcherBufferMode.Auto);
    public static void RunTexture() => Start(GPUBatcherBufferMode.Texture);

    static void Start(GPUBatcherBufferMode mode)
    {
        var config = GPUBatcherConfig.instance;
        config.backend = GPUBatcherBackendKind.Indirect;
        config.indirectBufferMode = mode;
        config.useBakedOcclusionCulling = false;
        config.SetGPUOcclusionCulling(false);
        config.useHZBRetestPass = false;
        EditorUtility.SetDirty(config);
        AssetDatabase.SaveAssetIfDirty(config);
        EditorSceneManager.OpenScene("Assets/TerrainDemo/Terrain Demo.unity", OpenSceneMode.Single);
        Directory.CreateDirectory(Results);
        File.WriteAllText(Path.Combine(Results, "results.txt"), "");
        SessionState.SetString(Session + "deadline", DateTime.UtcNow.AddMinutes(5).Ticks.ToString());
        SessionState.SetInt(Session + "stage", 1);
        EditorApplication.EnterPlaymode();
    }

    static void Tick()
    {
        int stage = SessionState.GetInt(Session + "stage", 0);
        if (stage == 0) return;
        try
        {
            Check(DateTime.UtcNow.Ticks < long.Parse(SessionState.GetString(Session + "deadline", "0")), "Timed out at stage " + stage);
            if (!Application.isPlaying || Time.frameCount < 3) return;
            if (stage == 1)
            {
                if (!camera)
                {
                    camera = Camera.main;
                    camera.transform.SetPositionAndRotation(new Vector3(488, 16, -180), Quaternion.identity);
                    camera.fieldOfView = 54;
                    camera.nearClipPlane = .3f;
                    camera.farClipPlane = 350;
                    target = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32);
                    target.Create();
                    camera.targetTexture = target;
                    wall = GameObject.Find("HZB Test Wall").GetComponent<MeshRenderer>();
                    Check(wall.enabled, "Expected the real demo's enabled occluder");
                }
                RequestFrame();
                var tiles = UnityEngine.Object.FindObjectsOfType<TerrainGPUBatcherRegisterer>();
                if (tiles.Length != 9 || tiles.Any(t => !t.ownsFoliageRendering)) return;
                Check(GPUBatcherRenderer.activeBackend == GPUBatcherBackendKind.Indirect, "Expected Indirect");
                renderer = GPUBatcherRenderer.instance;
                RegisterProbes();
                SessionState.SetInt(Session + "stage", 2);
                return;
            }
            if (stage == 2)
            {
                if (Render("warmup").probes != Total && ++warmup < 25) return;
                TestMode(false);
                TestViewIsolation();
                TestMode(true);
                Finish(0, "HZB_PROOF_PASS");
            }
        }
        catch (Exception ex) { Finish(7, "HZB_PROOF_FAIL " + ex); }
    }

    static void RegisterProbes()
    {
        var rock = AssetDatabase.LoadAssetAtPath<Material>("Assets/TerrainDemo/Materials/Rock.mat");
        var material = new Material(rock) { name = ProbeName };
        material.SetColor("_BaseColor", Color.cyan);
        var signature = new RenderSignature
        {
            asset = new PrototypeData
            {
                mesh = Resources.GetBuiltinResource<Mesh>("Cube.fbx"), materials = new[] { material },
                lodReferenceSize = 1, lodScreenSizes = new[] { 0f }, lodFadeTransitionWidths = new[] { 0f },
                lodShadowCastingModes = new[] { ShadowCastingMode.Off }, lodMotionVectorModes = new[] { MotionVectorGenerationMode.Camera }
            },
            renderingLayerMask = 1, motionVectorMode = MotionVectorGenerationMode.Camera
        };
        int proto = renderer.RegisterRenderSignature(signature);
        Check(proto >= 0, "Probe signature rejected");
        var instances = new NativeArray<InstanceData>(Total, Allocator.TempJob);
        try
        {
            for (int i = 0; i < Total; i++)
            {
                var position = i < Behind
                    ? new float3(488 + (i % 4 - 1.5f) * 6, 11 + i / 4 * 2, -117)
                    : new float3(488 + (i - Behind - 1.5f) * 2.2f, 17, -165);
                instances[i] = new InstanceData { signatureIndex = proto, position = position, rotation = quaternion.identity,
                    scale = new float3(1), color = new Color32(255, 255, 255, 255) };
            }
            int chunk = renderer.AllocateChunk();
            renderer.WriteChunk(chunk, instances, new Bounds(new Vector3(488, 14, -141), new Vector3(25, 13, 54)), 500, 500);
            var poolRefs = (NativeArray<int>)Field(renderer, "_chunkPools");
            int refsPerChunk = (int)Field(renderer, "_maxPoolRefsPerChunk");
            int poolSize = (int)typeof(GPUBatcherRenderer).GetField("k_poolSize",
                BindingFlags.Static | BindingFlags.NonPublic).GetRawConstantValue();
            for (int i = 0; i < Total; ++i)
                probeSlots[i] = poolRefs[chunk * refsPerChunk + i / poolSize] * poolSize + i % poolSize;
        }
        finally { instances.Dispose(); }
    }

    static void TestMode(bool retest)
    {
        string mode = retest ? "retest" : "history";
        var config = GPUBatcherConfig.instance;
        config.SetGPUOcclusionCulling(false);
        config.useHZBRetestPass = retest;
        wall.enabled = true;
        var baseline = Render(mode + "-off");
        Check(baseline.probes == Total && baseline.atlasWidth == 0, mode + " frustum baseline");
        config.SetGPUOcclusionCulling(true);
        var first = Render(mode + "-first");
        Expect(first, retest ? Front : Total, retest ? "Retest" : "Frustum");
        var steady = Render(mode + "-steady");
        string cull = retest ? "Retest" : "History";
        Expect(steady, Front, cull);
        Check(steady.allDraws < baseline.allDraws, mode + " should reduce the visible Terrain instance count");

        wall.enabled = false;
        Expect(Render(mode + "-removed"), retest ? Total : Front, cull);
        Expect(Render(mode + "-removed-next"), Total, cull);
        wall.enabled = true;
        Expect(Render(mode + "-returned"), retest ? Front : Total, cull);
        Expect(Render(mode + "-returned-next"), Front, cull);

        config.SetGPUOcclusionCulling(false);
        var disabled = Render(mode + "-disabled");
        Check(disabled.probes == Total && disabled.atlasWidth == 0, mode + " disable reset");
    }

    static void TestViewIsolation()
    {
        var config = GPUBatcherConfig.instance;
        config.useHZBRetestPass = false;
        config.SetGPUOcclusionCulling(true);
        var main = camera;
        var secondObject = new GameObject("HZB second view");
        secondObject.SetActive(false);
        secondObject.tag = "MainCamera";
        var second = secondObject.AddComponent<Camera>();
        second.CopyFrom(main);
        second.transform.SetPositionAndRotation(main.transform.position, main.transform.rotation);
        secondObject.AddComponent<UltraAdditionalCameraData>();
        try
        {
            Expect(Render("viewA-first"), Total, "Frustum");
            Expect(Render("viewA-warm"), Front, "History");
            var firstAtlas = renderer.GetCameraHZBAtlas(main);
            main.enabled = false;
            secondObject.SetActive(true);
            camera = second;
            Expect(Render("viewB-first"), Total, "Frustum");
            Check(renderer.GetCameraHZBAtlas(second) != firstAtlas, "Distinct cameras must own distinct HZB atlases");
            Expect(Render("viewB-warm"), Front, "History");
            secondObject.SetActive(false);
            main.enabled = true;
            camera = main;
            Expect(Render("viewA-resumed"), Front, "History");
        }
        finally
        {
            secondObject.SetActive(false);
            main.enabled = true;
            camera = main;
            UnityEngine.Object.Destroy(secondObject);
            config.SetGPUOcclusionCulling(false);
        }
    }

    struct Sample
    {
        public int probes, atlasWidth;
        public long allDraws;
        public uint builds;
        public string cull;
    }

    static void Expect(Sample sample, int expected, string mode) =>
        Check(sample.probes == expected && sample.atlasWidth > 0 && sample.builds == 1 && sample.cull == mode,
            $"Expected {expected} visible controls, one new atlas build and {mode} culling");

    static object Field(object obj, string member) => obj.GetType().GetField(member, Fields).GetValue(obj);

    static object StateForCamera()
    {
#if UNITY_6000_4_OR_NEWER
        var key = EntityId.FromULong(unchecked((uint)EntityId.ToULong(camera.GetEntityId())));
#else
        var key = camera.GetInstanceID();
#endif
        return ((IDictionary)Field(renderer, "_cameraHZBStates"))[key];
    }

    static uint BuildVersion(object state) => state == null ? 0 : (uint)Field(state, "buildVersion");

    // Called after the renderer captures this exact camera and before endCameraRendering
    // releases its frame mapping. The test reads this view's borrowed GPU buffer immediately
    // after the synchronous render request, before any other view can reuse it.
    static void CaptureView(Camera rendered, in ScriptableCullingParameters parameters)
    {
        if (rendered == camera)
            capturedFrame = ((IDictionary)Field(renderer, "_indirectViews"))[rendered];
    }

    static void RequestFrame() =>
        RenderPipeline.SubmitRenderRequest(camera, new RenderPipeline.StandardRequest { destination = target });

    static Sample Render(string label)
    {
        uint before = BuildVersion(StateForCamera());
        capturedFrame = null;
        UltraRenderPipeline.afterCameraCulling += CaptureView;
        try { RequestFrame(); }
        finally { UltraRenderPipeline.afterCameraCulling -= CaptureView; }

        Check(capturedFrame != null && (bool)Field(capturedFrame, "cullRecorded"), label + " missing camera draw packet");
        var view = Field(capturedFrame, "view");
        var args = (GraphicsBuffer)Field(view, "indirectArgsBuffer");
        var words = new uint[args.count];
        args.GetData(words);
        var draws = (IList)Field(capturedFrame, "draws");
        if (GPUBatcherRenderer.activeIndirectBufferMode == GPUBatcherBufferMode.Texture)
            CheckVisibleTexture(draws, words, (bool)Field(capturedFrame, "directVisibility") ? null :
                (GraphicsBuffer)Field(view, "visibilityBuffer"), label);
        var state = StateForCamera();
        var atlas = renderer.GetCameraHZBAtlas(camera);
        var sample = new Sample { atlasWidth = atlas ? atlas.width : 0, builds = BuildVersion(state) - before,
            cull = state == null ? "Off" : Field(state, "lastCull").ToString() };
        foreach (var draw in draws)
        {
            int word = (int)Field(draw, "argsOffsetBytes") / sizeof(uint);
            if (words[word] == 0) continue;
            uint count = words[word + 1];
            sample.allDraws += count;
            if (((Material)Field(draw, "material")).name.StartsWith(ProbeName, StringComparison.Ordinal))
                sample.probes += (int)count;
        }
        string result = $"{label} probes={sample.probes}/{Total} stages={sample.cull} GPUInstances={sample.allDraws} " +
            $"atlasWidth={sample.atlasWidth} builds={sample.builds}";
        File.AppendAllText(Path.Combine(Results, "results.txt"), result + Environment.NewLine);
        Debug.Log("HZB_PROOF_VIEW " + result);
        return sample;
    }

    // A retest can update the argument counts while raster still sees stale visibility texels.
    static void CheckVisibleTexture(IList draws, uint[] words, GraphicsBuffer source, string label)
    {
        var block = (MaterialPropertyBlock)Field(draws[0], "properties");
        var read = AsyncGPUReadback.Request(block.GetTexture("_FraxinusIndirectVisibilityAtlas"), 0);
        read.WaitForCompletion();
        Check(!read.hasError, label + " failed to read visibility texture");
        var texels = read.GetData<uint>();
        uint[] visible = source != null ? new uint[source.count] : null;
        if (visible != null) source.GetData(visible);
        foreach (var draw in draws)
        {
            int first = (int)Field(draw, "visibleBase");
            int count = (int)words[(int)Field(draw, "argsOffsetBytes") / sizeof(uint) + 1];
            bool probes = ((Material)Field(draw, "material")).name.StartsWith(ProbeName, StringComparison.Ordinal);
            int mask = 0;
            for (int i = first; i < first + count; ++i)
            {
                if (visible != null && visible[i] != texels[i]) throw new InvalidOperationException(label + " mismatched visibility texel " + i);
                if (!probes) continue;
                int index = Array.IndexOf(probeSlots, (int)(texels[i] & 0x00ffffffu));
                Check(index >= 0 && (mask & (1 << index)) == 0, label + " invalid or duplicate probe in the raster texture");
                mask |= 1 << index;
            }
            if (probes && (count == Total || count == Front))
                Check(mask == (count == Total ? (1 << Total) - 1 : ((1 << Front) - 1) << Behind),
                    label + " texture contains the wrong probes after culling");
        }
    }

    static void Check(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }

    static void Finish(int code, string message)
    {
        SessionState.SetInt(Session + "stage", 0);
        Debug.Log(message);
        EditorApplication.Exit(code);
    }
}
