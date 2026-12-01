using System;
using System.Collections;
using System.Collections.Generic;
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
using Object = UnityEngine.Object;

// Run with the Terrain Demo's pipeline in an isolated Editor project on D3D11.
public static class DuckovUniformPageProof
{
    const int Width = 680, Height = 480;
    const int SmallPage = 240, LargePage = 992;
    static int columns = 17, rows = 16, expectedPageSize = SmallPage;
    const BindingFlags Fields = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
    static readonly string Folder = Path.GetFullPath("SmokeResults/UniformPages");
    static GPUBatcherRenderer renderer;
    static Camera camera;
    static RenderTexture target;
    static Material rock, secondMaterial;
    static Mesh cube;
    static MeshRenderer wall;
    static object captured;

    public static void Run()
    {
        Check(SystemInfo.graphicsDeviceType == GraphicsDeviceType.Direct3D11, "This comparison uses D3D11.");
        Check(GPUBatcherRenderer.SupportsIndirectBufferMode(GPUBatcherBufferMode.Auto) &&
              GPUBatcherRenderer.SupportsIndirectBufferMode(GPUBatcherBufferMode.SSBO) &&
              GPUBatcherRenderer.SupportsIndirectBufferMode(GPUBatcherBufferMode.UBO), "Expected both paths on D3D11");
        TestCapabilitySelection();
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "results.txt"), "");
        EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);
        var config = GPUBatcherConfig.instance;
        string previousConfig = EditorJsonUtility.ToJson(config);
        var smallOverride = typeof(GPUBatcherRenderer).Assembly.GetType("Fraxinus.GPUBatcher.IndirectMaterialBinding")
            .GetProperty("ForceSmallUniformPagesForTests", BindingFlags.Static | BindingFlags.NonPublic);
        Check(smallOverride != null, "Missing small uniform page test option");
        bool previousOverride = (bool)smallOverride.GetValue(null);
        try
        {
            GPUBatcherRenderer.Shutdown();
            smallOverride.SetValue(null, true);
            GPUBatcherRenderer.ClearShutdownGuard();
            config.initialPoolCapacity = 256; // Enough 16-slot pools for the large-page boundary cases.
            config.initialChunkCount = 16;
            config.useBakedOcclusionCulling = false;
            config.SetGPUOcclusionCulling(false);
            SetupScene();
            foreach (int count in new[] { SmallPage - 1, SmallPage, SmallPage + 1, 257 })
            {
                Color32[] reference = RunCount(config, count, false);
                Color32[] paged = RunCount(config, count, true);
                Compare(reference, paged, count + "-visible");
                if (count == 257)
                {
                    TestLayoutReservations();
                    TestDepthAndHZB(config);
                    TestHotSwitch(config, reference);
                }
            }
            TestSubmeshes(config);
            TestMixedLODFades(config);
            TestHardLodBounds(config);
            GPUBatcherRenderer.Shutdown();
            smallOverride.SetValue(null, false);
            GPUBatcherRenderer.ClearShutdownGuard();
            expectedPageSize = LargePage;
            columns = 46;
            rows = 44;
            camera.transform.position = new Vector3(0, 0, -56);
            foreach (int count in new[] { LargePage - 1, LargePage, LargePage + 1, 2 * LargePage + 1 })
            {
                var reference = RunCount(config, count, false);
                var largePages = RunCount(config, count, true);
                Compare(reference, largePages, count + "-visible-large");
            }
            Debug.Log("UNIFORM_PAGE_PROOF_PASS");
        }
        finally
        {
            GPUBatcherRenderer.Shutdown();
            smallOverride.SetValue(null, previousOverride);
            expectedPageSize = SmallPage;
            columns = 17;
            rows = 16;
            GPUBatcherRenderer.ClearShutdownGuard();
            EditorJsonUtility.FromJsonOverwrite(previousConfig, config);
            if (camera) camera.targetTexture = null;
            if (target) { target.Release(); Object.DestroyImmediate(target); }
        }
    }

    static void SetupScene()
    {
        camera = new GameObject("Uniform page camera", typeof(Camera)).GetComponent<Camera>();
        camera.tag = "MainCamera";
        camera.transform.position = new Vector3(0, 0, -22);
        camera.fieldOfView = 50;
        camera.aspect = (float)Width / Height;
        camera.nearClipPlane = .2f; camera.farClipPlane = 100;
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = new Color(.012f, .045f, .10f);
        camera.allowHDR = camera.allowMSAA = false;
        camera.cullingMask = 1;
        camera.gameObject.AddComponent<UltraAdditionalCameraData>();
        target = new RenderTexture(Width, Height, 24, RenderTextureFormat.ARGB32);
        target.Create(); camera.targetTexture = target;
        var sun = new GameObject("Page proof sun", typeof(Light)).GetComponent<Light>();
        sun.type = LightType.Directional; sun.intensity = 1.25f;
        sun.transform.rotation = Quaternion.Euler(23, 14, 0);
        RenderSettings.sun = sun; RenderSettings.ambientMode = AmbientMode.Flat;
        RenderSettings.ambientLight = Color.gray; RenderSettings.fog = false;
        var original = AssetDatabase.LoadAssetAtPath<Material>("Assets/TerrainDemo/Materials/Rock.mat");
        Check(original, "Required Rock material missing");
        rock = new Material(original) { name = "Uniform page cubes" };
        rock.SetColor("_BaseColor", new Color(.82f, .39f, .07f));
        cube = Resources.GetBuiltinResource<Mesh>("Cube.fbx");
        var occluder = GameObject.CreatePrimitive(PrimitiveType.Cube);
        occluder.name = "Page proof native wall";
        occluder.transform.position = new Vector3(-5, 0, -3);
        occluder.transform.localScale = new Vector3(9f, 18f, .5f);
        wall = occluder.GetComponent<MeshRenderer>();
        var blue = new Material(original) { name = "Page proof wall" };
        blue.SetColor("_BaseColor", Color.blue); wall.sharedMaterial = blue;
        wall.shadowCastingMode = ShadowCastingMode.Off;
        wall.enabled = false;
        Request();
    }

    // 37 is coprime to both grid sizes. Successive GPU pool slots land on distant cells.
    // Distinct widths and heights reveal substitution of another visible slot's transform.
    static Vector3 Center(int i)
    {
        int cell = (37 * i + 7) % (rows * columns);
        return new Vector3((cell % columns - (columns - 1) * .5f) * 1.16f,
            (cell / columns - (rows - 1) * .5f) * 1.05f, 0);
    }

    static Color32[] RunCount(GPUBatcherConfig config, int count, bool pages)
    {
        GPUBatcherRenderer.Shutdown(); GPUBatcherRenderer.ClearShutdownGuard();
        config.indirectBufferMode = pages ? GPUBatcherBufferMode.UBO : GPUBatcherBufferMode.SSBO;
        config.backend = GPUBatcherBackendKind.Indirect;
        renderer = GPUBatcherRenderer.instance;
        Check(renderer != null && renderer.isInitialized, "Indirect initialization");
        Check(GPUBatcherRenderer.activeIndirectBufferMode == config.indirectBufferMode, "Unexpected active mode");
        var signature = new RenderSignature { asset = new PrototypeData {
            mesh = cube, materials = secondMaterial ? new[] { rock, secondMaterial } : new[] { rock }, lodReferenceSize = 1,
            lodScreenSizes = new[] { 0f }, lodFadeTransitionWidths = new[] { 0f },
            lodShadowCastingModes = new[] { ShadowCastingMode.Off },
            lodMotionVectorModes = new[] { MotionVectorGenerationMode.Camera }
        }, renderingLayerMask = 1, motionVectorMode = MotionVectorGenerationMode.Camera };
        int proto = renderer.RegisterRenderSignature(signature);
        Check(proto >= 0, "Cube registration");
        var items = new NativeArray<InstanceData>(count, Allocator.TempJob);
        try
        {
            for (int i = 0; i < items.Length; i++)
                items[i] = new InstanceData {
                    position = (float3)Center(i), signatureIndex = proto,
                    rotation = quaternion.RotateZ((i % 5 - 2) * .11f),
                    scale = new float3(.38f + .07f * (i % 6), .36f + .07f * ((i / 6) % 6), .56f),
                    color = new Color32(255, 255, 255, 255)
                };
            var bounds = new Bounds(Vector3.zero, new Vector3(columns * 1.16f + 2, rows * 1.05f + 2, 2));
            renderer.WriteChunk(renderer.AllocateChunk(), items, bounds, 100, 100);
            if (count == LargePage + 1)
            {
                // The same prototype has another full chunk behind the camera. This view needs only two pages.
                var offset = new Vector3(0, 0, -75);
                for (int i = 0; i < items.Length; ++i)
                {
                    var item = items[i];
                    item.position += (float3)offset;
                    items[i] = item;
                }
                bounds.center += offset;
                renderer.WriteChunk(renderer.AllocateChunk(), items, bounds, 100, 100);
            }
        }
        finally { items.Dispose(); }
        string label = (pages ? "ubo-" : "ssbo-") + count + (secondMaterial ? "-submeshes" : "");
        for (int i = 0; i < 3; i++) Request();
        var image = Capture(label);
        if (pages) CheckArgs(label, count, true);
        CheckGrid(image, count);
        return image;
    }

    static void TestDepthAndHZB(GPUBatcherConfig config)
    {
        wall.enabled = true;
        config.SetGPUOcclusionCulling(false);
        var frustum = Capture("wall-off");
        CheckArgs("wall-off", 257, true);
        config.useHZBRetestPass = true;
        config.SetGPUOcclusionCulling(true);
        var retest = Capture("wall-retest");
        int visible = CheckArgs("wall-retest", 257, false);
        Check(visible > 0 && visible < 245, "Current depth retest must reduce paged args at the wall");
        Compare(frustum, retest, "occluded scene");
        wall.enabled = false;
        Capture("wall-removed");
        CheckArgs("retest-recovery", 257, true);
        config.SetGPUOcclusionCulling(false);
    }

    static void TestHotSwitch(GPUBatcherConfig config, Color32[] reference)
    {
        // All captures below use the 257 instances registered by RunCount.
        foreach (var requested in new[] { GPUBatcherBufferMode.Auto, GPUBatcherBufferMode.Texture,
                     GPUBatcherBufferMode.UBO, GPUBatcherBufferMode.SSBO })
        {
            Check(GPUBatcherRenderer.TrySetIndirectBufferMode(requested, out var reason), reason);
            var expected = requested == GPUBatcherBufferMode.Auto ? GPUBatcherBufferMode.SSBO : requested;
            string label = "hot-" + requested;
            Check(config.indirectBufferMode == requested && GPUBatcherRenderer.activeIndirectBufferMode == expected,
                label + " active mode");
            var image = Capture(label);
            CheckGrid(image, 257);
            Compare(reference, image, label);
            if (expected == GPUBatcherBufferMode.UBO) CheckArgs(label, 257, true);
            else Check(GPUBatcherRenderer.lastGameColorDraws == 1, label + " split one logical draw");
            Debug.Log(label + " preserved all 257 instances with active " + expected);
        }
        var invalid = (GPUBatcherBufferMode)999;
        Check(!GPUBatcherRenderer.SupportsIndirectBufferMode(invalid) &&
              !GPUBatcherRenderer.TrySetIndirectBufferMode(invalid, out var failure) && !string.IsNullOrEmpty(failure),
              "Unknown mode must be rejected");
        Check(config.indirectBufferMode == GPUBatcherBufferMode.SSBO &&
              GPUBatcherRenderer.activeIndirectBufferMode == GPUBatcherBufferMode.SSBO, "Rejected mode changed live state");
    }

    // Use explicit screen heights so the two stable cases and one complementary
    // transition are present together, independent of frame time or camera motion.
    static void TestMixedLODFades(GPUBatcherConfig config)
    {
        var low = new Material(rock) { name = "Fade fixture coarse LOD" };
        low.SetColor("_BaseColor", Color.red);
        float bias = QualitySettings.lodBias;
        bool disableFade = config.debugDisableCrossfade;
        try
        {
            QualitySettings.lodBias = 1;
            config.debugDisableCrossfade = false;
            config.SetGPUOcclusionCulling(false);
            var signature = new RenderSignature
            {
                asset = new PrototypeData
                {
                    lodMeshes = new[] { cube, cube }, lodMaterials = new[] { new[] { rock }, new[] { low } },
                    lodReferenceSize = 1, lodScreenSizes = new[] { .1f, .03f }, lodFadeTransitionWidths = new[] { .5f, 0f },
                    fadeMode = LODFadeMode.CrossFade, lodShadowCastingModes = new[] { ShadowCastingMode.Off, ShadowCastingMode.Off },
                    lodMotionVectorModes = new[] { MotionVectorGenerationMode.Camera, MotionVectorGenerationMode.Camera }
                },
                renderingLayerMask = 1, motionVectorMode = MotionVectorGenerationMode.Camera
            };
            GPUBatcherRenderer.Shutdown();
            GPUBatcherRenderer.ClearShutdownGuard();
            config.indirectBufferMode = GPUBatcherBufferMode.SSBO;
            renderer = GPUBatcherRenderer.instance;
            int prototype = renderer.RegisterRenderSignature(signature);
            Check(prototype >= 0, "Fade fixture rejected");
            var items = new NativeArray<InstanceData>(3, Allocator.TempJob);
            try
            {
                // For FOV=50 and bias=1, ratio is 1.072/distance: fine, transition, coarse.
                float[] distances = { 5f, 8.6f, 18f };
                for (int i = 0; i < items.Length; i++)
                {
                    float distance = distances[i];
                    var dir = new Vector3((i - 1) * .25f, 0, 1).normalized;
                    items[i] = new InstanceData { signatureIndex = prototype, position = camera.transform.position + dir * distance,
                        rotation = quaternion.identity, scale = new float3(1), color = new Color32(255, 255, 255, 255) };
                }
                renderer.WriteChunk(renderer.AllocateChunk(), items, new Bounds(camera.transform.position + Vector3.forward * 12, Vector3.one * 60), 100, 100);
            }
            finally { items.Dispose(); }
            for (int i = 0; i < 3; i++) Request();
            Color32[] reference = null;
            Dictionary<(string, int), int> referenceFades = null;
            foreach (var mode in new[] { GPUBatcherBufferMode.SSBO, GPUBatcherBufferMode.Texture, GPUBatcherBufferMode.UBO })
            {
                if (GPUBatcherRenderer.activeIndirectBufferMode != mode)
                    Check(GPUBatcherRenderer.TrySetIndirectBufferMode(mode, out var reason), reason);
                string label = "mixed-fade-" + mode;
                var image = Capture(label);
                Check(GPUBatcherRenderer.lastGameColorDraws == 2, label + " should submit one draw for each LOD");
                var fades = ReadLODFades(mode);
                var signedPair = fades.Where(e => e.Value != 127).ToArray();
                Check(fades.Count == 4 && signedPair.Length == 2 && signedPair[0].Value != 0 &&
                      signedPair[0].Value == -signedPair[1].Value && signedPair[0].Key.Item2 == signedPair[1].Key.Item2,
                      label + " must contain two +127 sentinels and opposite fades for a single transitioning slot");
                if (reference == null) { reference = image; referenceFades = fades; }
                else
                {
                    Check(fades.All(e => referenceFades.TryGetValue(e.Key, out int expected) && expected == e.Value),
                        label + " produced different signed fades");
                    Compare(reference, image, label);
                }
            }
        }
        finally
        {
            GPUBatcherRenderer.Shutdown();
            GPUBatcherRenderer.ClearShutdownGuard();
            QualitySettings.lodBias = bias;
            config.debugDisableCrossfade = disableFade;
            Object.DestroyImmediate(low);
        }
    }

    static Dictionary<(string, int), int> ReadLODFades(GPUBatcherBufferMode mode)
    {
        var view = Field(captured, "view");
        var buffer = (GraphicsBuffer)Field(view, "visibilityBuffer");
        var args = (GraphicsBuffer)Field(view, "indirectArgsBuffer");
        uint[] packed;
        if (mode == GPUBatcherBufferMode.Texture)
        {
            var atlas = Field(Field(captured, "textures"), "_visibilityAtlas");
            var rt = ((RTHandle)Field(atlas, "texture")).rt;
            var request = AsyncGPUReadback.Request(rt, 0);
            request.WaitForCompletion();
            Check(!request.hasError, "Visibility texture readback failed");
            packed = request.GetData<uint>().ToArray();
        }
        else
        {
            packed = new uint[buffer.count];
            buffer.GetData(packed);
        }
        var words = new uint[args.count]; args.GetData(words);
        var result = new Dictionary<(string, int), int>();
        foreach (var draw in (IList)Field(captured, "draws"))
        {
            string material = ((Material)Field(draw, "material")).name;
            int offset = (int)Field(draw, "visibleBase");
            int command = (int)Field(draw, "argsOffsetBytes") / 4;
            for (int i = 0; i < words[command + 1]; i++)
            {
                uint entry = packed[offset + i];
                result.Add((material, (int)(entry & 0xffffff)), (int)entry >> 24);
            }
        }
        return result;
    }

    static void TestCapabilitySelection()
    {
        var resolver = typeof(GPUBatcherRenderer).GetMethod("TryResolveIndirectBufferMode",
            BindingFlags.NonPublic | BindingFlags.Static);
        Check(resolver != null, "Buffer selection method missing");
        void Resolve(GPUBatcherBufferMode requested, int vertexInputs, bool uniformSupported,
            bool supported, GPUBatcherBufferMode expected = GPUBatcherBufferMode.Auto, bool texturesSupported = true)
        {
            object[] inputs = { requested, true, vertexInputs, uniformSupported, texturesSupported, default(GPUBatcherBufferMode) };
            bool actual = (bool)resolver.Invoke(null, inputs);
            Check(actual == supported && (!supported || (GPUBatcherBufferMode)inputs[5] == expected),
                $"Capability selection failed for {requested}, vertex inputs={vertexInputs}, UBO={uniformSupported}, texture={texturesSupported}");
        }
        Resolve(GPUBatcherBufferMode.Auto, 0, true, true, GPUBatcherBufferMode.Texture);
        Resolve(GPUBatcherBufferMode.Auto, 2, true, true, GPUBatcherBufferMode.SSBO);
        Resolve(GPUBatcherBufferMode.SSBO, 1, true, false);
        Resolve(GPUBatcherBufferMode.UBO, 2, false, false);
        Resolve(GPUBatcherBufferMode.Auto, 0, false, true, GPUBatcherBufferMode.Texture);
        Resolve(GPUBatcherBufferMode.Auto, 0, true, false, texturesSupported: false);
        Resolve(GPUBatcherBufferMode.UBO, 0, true, true, GPUBatcherBufferMode.UBO, texturesSupported: false);
        Resolve(GPUBatcherBufferMode.Auto, 2, false, true, GPUBatcherBufferMode.SSBO, texturesSupported: false);
    }

    static void TestSubmeshes(GPUBatcherConfig config)
    {
        var originalMesh = cube;
        var mesh = new Mesh { name = "Two coloured halves" };
        mesh.vertices = new[] { new Vector3(-.5f,-.5f), new Vector3(-.5f,.5f), new Vector3(0,-.5f),
            new Vector3(0,.5f), new Vector3(.5f,-.5f), new Vector3(.5f,.5f) };
        mesh.subMeshCount = 2;
        mesh.SetTriangles(new[] { 0, 1, 2, 2, 1, 3 }, 0);
        mesh.SetTriangles(new[] { 2, 3, 4, 4, 3, 5, 5, 5, 5 }, 1);
        mesh.RecalculateBounds();
        mesh.RecalculateNormals();
        secondMaterial = new Material(rock) { name = "Uniform page cyan half" };
        secondMaterial.SetColor("_BaseColor", new Color(.03f, .9f, .83f));
        cube = mesh;
        try
        {
            var reference = RunCount(config, 257, false);
            var paged = RunCount(config, 257, true);
            Compare(reference, paged, "shared page, distinct submesh args");
            Check(paged.Count(c => c.g > c.r + 25 && c.b > c.r + 20) > 500 &&
                  paged.Count(c => c.r > c.b + 25) > 500, "Both submesh materials must appear");
        }
        finally { cube = originalMesh; secondMaterial = null; }
    }

    static void CaptureView(Camera view, in ScriptableCullingParameters unused)
    {
        if (view == camera)
            captured = ((IDictionary)Field(renderer, "_indirectViews"))[view];
    }

    static void Request() => RenderPipeline.SubmitRenderRequest(camera, new RenderPipeline.StandardRequest { destination = target });

    static Color32[] Capture(string label)
    {
        captured = null;
        UltraRenderPipeline.afterCameraCulling += CaptureView;
        try { Request(); } finally { UltraRenderPipeline.afterCameraCulling -= CaptureView; }
        Check(captured != null, label + " produced no camera packet");
        var prev = RenderTexture.active;
        var texture = new Texture2D(Width, Height, TextureFormat.RGBA32, false);
        try
        {
            RenderTexture.active = target;
            texture.ReadPixels(new Rect(0, 0, Width, Height), 0, 0); texture.Apply();
            File.WriteAllBytes(Path.Combine(Folder, label + ".png"), texture.EncodeToPNG());
            return texture.GetPixels32();
        }
        finally { RenderTexture.active = prev; Object.DestroyImmediate(texture); }
    }

    static object Field(object instance, string name) => instance.GetType().GetField(name, Fields).GetValue(instance);

    static void TestHardLodBounds(GPUBatcherConfig config)
    {
        var pose = camera.transform.position;
        float bias = QualitySettings.lodBias;
        bool ortho = camera.orthographic;
        float orthoSize = camera.orthographicSize;
        try
        {
            QualitySettings.lodBias = 1;
            GPUBatcherRenderer.Shutdown();
            GPUBatcherRenderer.ClearShutdownGuard();
            config.backend = GPUBatcherBackendKind.Indirect;
            config.indirectBufferMode = GPUBatcherBufferMode.UBO;
            renderer = GPUBatcherRenderer.instance;
            int prototype = renderer.RegisterRenderSignature(new RenderSignature { asset = new PrototypeData
            {
                lodMeshes = new[] { cube, cube }, lodMaterials = new[] { new[] { rock }, new[] { rock } },
                lodReferenceSize = 1, lodScreenSizes = new[] { .1f, 0f }, lodFadeTransitionWidths = new[] { 0f, 0f },
                lodShadowCastingModes = new[] { ShadowCastingMode.Off, ShadowCastingMode.Off },
                lodMotionVectorModes = new[] { MotionVectorGenerationMode.Camera, MotionVectorGenerationMode.Camera }
            }, renderingLayerMask = 1, motionVectorMode = MotionVectorGenerationMode.Camera });
            int chunk = renderer.AllocateChunk();
            int count = SmallPage + 1;
            using var storage = new NativeArray<InstanceData>(count, Allocator.TempJob);
            var items = storage;
            for (int i = 0; i < count; ++i)
                items[i] = new InstanceData { signatureIndex = prototype, position = new float3((i % 16 - 8) * .01f, (i / 16 - 8) * .01f, 0),
                    scale = new float3(1), rotation = quaternion.identity };
            void Write() => renderer.WriteChunk(chunk, items, new Bounds(Vector3.zero, Vector3.one));
            void Verify(string name, int draws, int fine)
            {
                renderer.FlushStagedUploads(); // Manual render requests share one Editor frame.
                Capture("hard-lod-" + name);
                var sources = (IList)Field(captured, "draws");
                var viewArgs = (GraphicsBuffer)Field(Field(captured, "view"), "indirectArgsBuffer");
                var words = new uint[viewArgs.count * viewArgs.stride / sizeof(uint)];
                viewArgs.GetData(words);
                var counts = new List<int>();
                foreach (var draw in sources)
                {
                    int index = (int)Field(draw, "argsOffsetBytes") / sizeof(uint);
                    int emitted = (int)words[index + 1];
                    Check(emitted <= (int)Field(draw, "visibleCapacity"), name + " excludes a GPU-emitted LOD");
                    counts.Add(emitted);
                }
                Check(counts.SequenceEqual(new[] { fine, count - fine }), name + " source counts=" + string.Join(",", counts));
                Check(GPUBatcherRenderer.lastGameColorDraws == draws, name + " unexpected submitted pages=" + GPUBatcherRenderer.lastGameColorDraws);
                Check(CheckArgs(name, count, false) == count, name + " lost submitted instances");
                File.AppendAllText(Path.Combine(Folder, "results.txt"), $"{name} draws={draws} fine={fine} coarse={count - fine}\n");
            }
            camera.transform.position = Vector3.back * 5;
            Write();
            for (int i = 0; i < 3; ++i) Request();
            Verify("hard-near", 2, count);
            camera.transform.position = Vector3.back * 24;
            Verify("hard-far", 2, 0);
            camera.orthographic = true;
            camera.orthographicSize = 2;
            Verify("hard-ortho-near", 2, count);
            camera.orthographicSize = 12;
            Verify("hard-ortho-far", 2, 0);
            camera.orthographic = false;
            renderer.SetInstanceScale(renderer.GetChunkPoolIndex(chunk, 0) * renderer.poolSize, new float3(5));
            Verify("hard-scale-patch", 4, 1);
            Write();
            Verify("hard-rewrite", 2, 0);
            renderer.ShiftInstances(Vector3.right);
            Verify("hard-origin", 4, 0);
        }
        finally
        {
            camera.transform.position = pose;
            camera.orthographic = ortho;
            camera.orthographicSize = orthoSize;
            QualitySettings.lodBias = bias;
        }
    }

    static void TestLayoutReservations()
    {
        var livePages = Field(captured, "pages");
        var type = livePages.GetType();
        using var pages = (IDisposable)Activator.CreateInstance(type, true);
        var prepare = type.GetMethod("Prepare", Fields);
        var revision = type.GetProperty("layoutRevision", Fields);
        var draws = type.GetProperty("draws", Fields);
        var liveSources = (IList)Field(captured, "draws");
        var source = (IList)Activator.CreateInstance(liveSources.GetType());
        var testDraw = liveSources[0]; // A boxed value copy of the first source command.
        var capacity = testDraw.GetType().GetField("visibleCapacity", Fields);
        var offset = testDraw.GetType().GetField("argsOffsetBytes", Fields);
        source.Add(testDraw);
        int PrepareCount(int instances)
        {
            capacity.SetValue(testDraw, instances);
            source[0] = testDraw;
            var parameters = new object[] { source, null };
            Check((bool)prepare.Invoke(pages, parameters), "Reservation failed: " + parameters[1]);
            return (int)revision.GetValue(pages);
        }

        int third = expectedPageSize * 2 + 1, fourth = expectedPageSize * 3 + 1;
        int revision3 = PrepareCount(third);
        Check(PrepareCount(third - 1) == revision3, "A small decrease must reuse the same layout");
        Check(PrepareCount(third) == revision3, "The restored third page must still fit");
        int revision4 = PrepareCount(fourth);
        Check(revision4 > revision3 && ((IList)draws.GetValue(pages)).Count >= 4,
            "A growing view needs enough pages immediately");
        Check(PrepareCount(1) == revision4, "A single small view must not discard the layout");
        Check(((IList)draws.GetValue(pages)).Count == 1, "Spare pages must not reach the raster packet");
        Check(PrepareCount(0) == revision4 && ((IList)draws.GetValue(pages)).Count == 0,
            "An empty view must not submit cached reservations");
        Check(PrepareCount(fourth) == revision4 && ((IList)draws.GetValue(pages)).Count >= 4,
            "A camera cut must immediately reuse its reserved pages");
        for (int i = 0; i < 90; i++) PrepareCount(1);
        Check((int)revision.GetValue(pages) > revision4 && ((IList)draws.GetValue(pages)).Count == 1,
            "A persistently smaller view should release excess reservations");
        int beforeChange = (int)revision.GetValue(pages);
        offset.SetValue(testDraw, 20 + (int)offset.GetValue(testDraw));
        Check(PrepareCount(1) > beforeChange, "Changing the source arguments invalidates the cached layout");

        // The D3D11 fixture also exercises a layout one page larger than one full copy bank.
        int stride = (int)Field(pages, "_stride");
        int bankLimit = (int)type.GetField("MaxBankBytes", BindingFlags.NonPublic | BindingFlags.Static).GetRawConstantValue() / stride;
        if (SystemInfo.constantBufferOffsetAlignment > 0 && bankLimit > 8)
        {
            offset.SetValue(testDraw, 20 + (int)offset.GetValue(testDraw));
            int instances = bankLimit * expectedPageSize + 1;
            int revisionLarge = PrepareCount(instances);
            int banks = (int)Field(pages, "_bankCount");
            var storage = (IList)Field(pages, "_banks");
            long CopyBytes()
            {
                long bytes = 0;
                for (int b = 0; b < banks; ++b)
                {
                    if ((int)Field(storage[b], "count") == 0) continue;
                    var buffer = (GraphicsBuffer)Field(storage[b], "buffer");
                    bytes += (long)buffer.count * buffer.stride;
                }
                return bytes;
            }
            long fullView = CopyBytes(), previous = 2L * bankLimit * stride;
            Check(banks == 2 && fullView >= (bankLimit + 1L) * stride && fullView < previous,
                "Two banks must cover every reserved page and reduce scratch copy padding");
            Check(PrepareCount(1) == revisionLarge && CopyBytes() * 2 == fullView,
                "The second bank must leave the gather when only one page is submitted");
            Check(PrepareCount(instances) == revisionLarge && CopyBytes() == fullView,
                "A camera cut must immediately restore both banks");
            File.AppendAllText(Path.Combine(Folder, "results.txt"), $"uniform bank bytes/gather: previous={previous} balanced={fullView} oneActive={fullView / 2}\n");
        }
    }

    static int CheckArgs(string label, int expected, bool allVisible)
    {
        var pageField = captured.GetType().GetFields(Fields).Single(f => f.FieldType.Name == "IndirectUniformPages");
        var pages = pageField.GetValue(captured);
        Check(pages != null, label + " has no uniform pages");
        var pageType = pages.GetType();
        var args = (GraphicsBuffer)pageType.GetProperty("pageArgsBuffer", Fields).GetValue(pages);
        var draws = (IList)pageType.GetProperty("draws", Fields).GetValue(pages);
        var words = new uint[args.count * args.stride / sizeof(uint)];
        args.GetData(words);
        int total = 0; var offsets = new HashSet<int>(); var counts = new List<uint>();
        var countsBySubmesh = new Dictionary<int, List<uint>>();
        foreach (var draw in draws)
        {
            int byteOffset = (int)Field(draw, "argsOffsetBytes");
            int submesh = (int)Field(draw, "submesh");
            Check(byteOffset % 20 == 0 && offsets.Add(byteOffset), label + " malformed or duplicated args offset " + byteOffset);
            int word = byteOffset / sizeof(uint);
            Check(word + 4 < words.Length && words[word] == cube.GetIndexCount(submesh), label + " index count");
            Check(words[word + 2] == cube.GetIndexStart(submesh) && words[word + 3] == cube.GetBaseVertex(submesh) && words[word + 4] == 0,
                label + " indirect index/base instance arguments");
            uint n = words[word + 1]; Check(n <= expectedPageSize, label + " page overflow");
            counts.Add(n); total += (int)n;
            if (!countsBySubmesh.TryGetValue(submesh, out var submeshCounts)) countsBySubmesh.Add(submesh, submeshCounts = new List<uint>());
            submeshCounts.Add(n);
        }
        string line = $"{label}: page counts [{string.Join(",", counts)}], offsets [{string.Join(",", offsets)}], total={total}";
        Debug.Log(line); File.AppendAllText(Path.Combine(Folder, "results.txt"), line + Environment.NewLine);
        if (allVisible)
        {
            var expectedPages = Enumerable.Range(0, (expected + expectedPageSize - 1) / expectedPageSize)
                .Select(i => (uint)Mathf.Min(expectedPageSize, expected - expectedPageSize * i));
            Check(total == expected * cube.subMeshCount && countsBySubmesh.Count == cube.subMeshCount &&
                countsBySubmesh.Values.All(c => c.Where(n => n > 0).SequenceEqual(expectedPages)), label + " counts differ");
            if (expected == LargePage + 1 && expectedPageSize == LargePage)
                Check(draws.Count == 2, label + " off-camera chunk inflated the submit count");
        }
        return total;
    }

    static void CheckGrid(Color32[] pixels, int count)
    {
        var backdrop = pixels[3 * Width + 3];
        for (int i = 0; i < rows * columns; i++)
        {
            var pixel = camera.WorldToScreenPoint(Center(i));
            var center = pixels[(int)pixel.y * Width + (int)pixel.x];
            bool filled = Difference(center, backdrop) > 20;
            Check(filled == (i < count), $"Expected cell {i} occupancy={i < count}, RGB={center.r}/{center.g}/{center.b}");
        }
    }

    static void Compare(Color32[] a, Color32[] b, string label)
    {
        int mismatch = 0;
        for (int i = 0; i < a.Length; i++) if (Difference(a[i], b[i]) > 2) mismatch++;
        Check(mismatch < 25, label + " mismatched pixels=" + mismatch);
        File.AppendAllText(Path.Combine(Folder, "results.txt"), label + " mismatched pixels=" + mismatch + Environment.NewLine);
    }

    static int Difference(Color32 a, Color32 b) =>
        Math.Max(Math.Abs(a.r - b.r), Math.Max(Math.Abs(a.g - b.g), Math.Abs(a.b - b.b)));
    static void Check(bool condition, string message) { if (!condition) throw new InvalidOperationException(message); }
}
