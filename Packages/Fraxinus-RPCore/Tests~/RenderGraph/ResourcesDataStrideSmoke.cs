// Copy this directory to Assets/Editor in a disposable project, then run
// -batchmode -nographics -executeMethod ResourcesDataStrideSmoke.Run -quit.
using System;
using UnityEngine;
using UnityEngine.Experimental.Rendering;
using UnityEngine.Rendering.RenderGraphModule;
using UnityEngine.Rendering.RenderGraphModule.NativeRenderPassCompiler;

public static class ResourcesDataStrideSmoke
{
    public static void Run()
    {
        var registry = new RenderGraphResourceRegistry(new RenderGraphDebugParams(), new RenderGraphLogger());
        using var context = new CompilerContextData();
        try
        {
            CheckFrame(registry, context, 1, 1, 2, 17, 31);
            context.Clear();
            registry.Clear(false);
            CheckFrame(registry, context, 2, 23, 19, 2, 1);
            Debug.Log("ResourcesDataStrideSmoke PASS");
        }
        finally { registry.Cleanup(); }
    }

    static void CheckFrame(RenderGraphResourceRegistry registry, CompilerContextData context,
        int frame, int textureWrites, int textureReads, int bufferWrites, int bufferReads)
    {
        registry.BeginRenderGraph(frame);
        var registryTextures = new ResourceHandle[8];
        var registryBuffers = new ResourceHandle[4];
        for (int i = 0; i < registryTextures.Length; ++i)
            registryTextures[i] = registry.CreateTexture(new TextureDesc(1, 1) { format = GraphicsFormat.R8G8B8A8_UNorm }).handle;
        for (int i = 0; i < registryBuffers.Length; ++i)
            registryBuffers[i] = registry.CreateBuffer(new BufferDesc(4, 4)).handle;
        RecordUses(registry, registryTextures, textureWrites, textureReads);
        RecordUses(registry, registryBuffers, bufferWrites, bufferReads);
        context.Initialize(registry, 1);
        CheckType(context, registryTextures, textureWrites, textureReads);
        CheckType(context, registryBuffers, bufferWrites, bufferReads);
    }

    static void RecordUses(RenderGraphResourceRegistry registry, ResourceHandle[] handles, int writes, int reads)
    {
        foreach (var handle in handles)
        {
            for (int i = 0; i < writes; ++i)
            {
                registry.IncrementWriteCount(handle);
                registry.NewVersion(handle);
            }
            for (int i = 0; i < reads; ++i)
                registry.IncrementReadCount(handle);
        }
    }

    static void CheckType(CompilerContextData context, ResourceHandle[] handles, int writes, int reads)
    {
        var data = context.resources;
        int type = handles[0].iType;
        int versions = writes + 1;
        int readerStride = reads + 1;
        int resources = handles.Length + 1; // Registry slot zero is reserved for its null handle.
        Require(data.versionedData[type].Length == resources * versions, "incorrect version table length");
        Require(data.readerData[type].Length == resources * versions * readerStride, "incorrect reader table length");
        foreach (var handle in handles)
        {
            var h = new ResourceHandle(handle, writes);
            int versionIndex = h.index * versions + writes;
            int lastReader = versionIndex * readerStride + reads - 1;
            // Check offsets before writing to native memory, including with collection checks disabled.
            Require(data.Index(h) == versionIndex && versionIndex < data.versionedData[type].Length,
                $"incorrect {h.type} version offset for resource {h.index}");
            Require(data.IndexReader(h, reads - 1) == lastReader && lastReader < data.readerData[type].Length,
                $"incorrect {h.type} reader offset for resource {h.index}");
            ref var version = ref data[h];
            Require(version.numReaders == 0, "reader count persisted across Clear");
            for (int i = 0; i < reads; ++i)
                version.RegisterReadingPass(context, h, h.index, i);
            var last = data.readerData[type][lastReader];
            Require(version.numReaders == reads && last.passId == h.index && last.inputSlot == reads - 1,
                "registered reader was recorded in a different slot");
        }
    }

    static void Require(bool value, string message)
    {
        if (!value) throw new InvalidOperationException(message);
    }
}
