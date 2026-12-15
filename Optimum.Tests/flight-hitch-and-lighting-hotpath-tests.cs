using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Vintagestory.API.Common;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Xunit;

namespace Optimum.Tests;

public class FlightHitchAndLightingHotpathTests
{
    [Fact]
    public void ClientPlatformWindows_SsboTerrainPoolsUseDeviceLocalStorageAndCecilRegistered()
    {
        string patch = PatchReader.ReadPatch(
            "patches/VintagestoryLib/Vintagestory.Client.NoObf/ClientPlatformWindows.cs.patch");
        string programCs = File.ReadAllText(PatchReader.FindRepositoryFile(
            "Optimum.Patcher/Program.cs"));

        // Issue #874: dynamic SSBO terrain pools and their rgba/custom VBOs must stay in
        // device-local VRAM (BufferStorageFlags 256, doPStorage: false, vAO.Persistent = false)
        // rather than persistent coherent mappings (flags 450 + MapBufferRange 194) that force
        // NVIDIA and non-ReBAR GPUs to place pools in host system memory over PCIe.
        Assert.DoesNotContain("bool usePersistent = supportsPersistentMapping && !staticDraw;", patch);
        Assert.DoesNotContain("vAO.xyzPtr = GL.MapBufferRange((BufferTarget)37074", patch);
        Assert.DoesNotContain("UpdateSSBOMesh", patch);
        Assert.DoesNotContain("\"UpdateSSBOMesh\"", programCs);
        Assert.Contains("if (xyzSize >= 12)", patch);
        Assert.Contains("GL.BufferStorage((BufferTarget)37074, xyzSize / 12 * 16, (IntPtr)IntPtr.Zero, (BufferStorageFlags)256);", patch);
        Assert.Contains("GL.BindBuffer((BufferTarget)37074, 0);", patch);
        Assert.Contains("if (pers && vboPtr != 0)", patch);
        Assert.Contains("if (pers && vao.indicesPtr != 0)", patch);
        Assert.Contains("new(\"Vintagestory.Client.NoObf.ClientPlatformWindows\", \"AllocateEmptySSBOMesh\", 12)", programCs);
    }

    [Fact]
    public void ClientPlatformWindows_PatchedIlAllocatesDeviceLocalSsboPoolsWithoutMapping()
    {
        string patchedPath = BuildLivePatchedVintagestoryLib(out string tempPatchedPath);
        try
        {
            using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(patchedPath);
            TypeDefinition clientPlatformType = assembly.MainModule.GetType("Vintagestory.Client.NoObf.ClientPlatformWindows")!;
            MethodDefinition allocateMethod = clientPlatformType.Methods.Single(
                m => m.Name == "AllocateEmptySSBOMesh" && m.Parameters.Count == 12);

            var callInstructions = allocateMethod.Body.Instructions
                .Where(ins => (ins.OpCode.Code == Code.Call || ins.OpCode.Code == Code.Callvirt)
                    && ins.Operand is MethodReference)
                .ToList();

            var calledNames = callInstructions
                .Select(ins => ((MethodReference)ins.Operand).Name)
                .ToList();

            Assert.Contains("BufferStorage", calledNames);
            Assert.DoesNotContain("MapBufferRange", calledNames);

            // BufferStorage must pass DynamicStorageBit (256), never persistent/coherent (450).
            Instruction bufferStorageCall = callInstructions.Single(
                ins => ((MethodReference)ins.Operand).Name == "BufferStorage");
            Instruction flagsPush = PreviousNonNop(bufferStorageCall);
            Assert.Equal(Code.Ldc_I4, flagsPush.OpCode.Code);
            Assert.Equal(256, flagsPush.Operand);

            // GenArrayBuffer(rgbaSize, ref vAO.rgbaPtr, doPStorage: false, flags, mapflags, usageHint)
            // -> 3 non-nop pushes (flags, mapflags, usageHint) follow doPStorage before the call.
            Instruction genArrayCall = callInstructions.Single(
                ins => ((MethodReference)ins.Operand).Name == "GenArrayBuffer");
            Instruction genArrayDoPStorage = PreviousNonNopSteps(genArrayCall, 4);
            Assert.Equal(Code.Ldc_I4_0, genArrayDoPStorage.OpCode.Code);

            // AddCustoms(vAO, vaoSlotNumber, customFloats, customShorts, customInts, customBytes,
            //            doPStorage: false, flags, mapflags, 1)
            // -> 3 non-nop pushes (flags, mapflags, 1) follow doPStorage before the call.
            Instruction addCustomsCall = callInstructions.Single(
                ins => ((MethodReference)ins.Operand).Name == "AddCustoms");
            Instruction addCustomsDoPStorage = PreviousNonNopSteps(addCustomsCall, 4);
            Assert.Equal(Code.Ldc_I4_0, addCustomsDoPStorage.OpCode.Code);

            // vAO.Persistent must be stored as constant false, vAO.sharedIndexBuffer as constant true.
            Instruction persistentStore = allocateMethod.Body.Instructions.Single(
                ins => ins.OpCode.Code == Code.Stfld && ins.Operand is FieldReference fr && fr.Name == "Persistent");
            Assert.Equal(Code.Ldc_I4_0, PreviousNonNop(persistentStore).OpCode.Code);

            Instruction sharedIndexStore = allocateMethod.Body.Instructions.Single(
                ins => ins.OpCode.Code == Code.Stfld && ins.Operand is FieldReference fr && fr.Name == "sharedIndexBuffer");
            Assert.Equal(Code.Ldc_I4_1, PreviousNonNop(sharedIndexStore).OpCode.Code);

            // UpdateSSBOMesh stays vanilla (no dead persistent-SSBO CopyBlockUnaligned path).
            MethodDefinition updateMethod = clientPlatformType.Methods.Single(
                m => m.Name == "UpdateSSBOMesh" && m.Parameters.Count == 2);
            var updateCalls = updateMethod.Body.Instructions
                .Where(ins => (ins.OpCode.Code == Code.Call || ins.OpCode.Code == Code.Callvirt)
                    && ins.Operand is MethodReference)
                .Select(ins => ((MethodReference)ins.Operand).Name)
                .ToList();
            Assert.Contains("BufferSubData", updateCalls);
            Assert.DoesNotContain("CopyBlockUnaligned", updateCalls);
        }
        finally
        {
            if (File.Exists(tempPatchedPath))
            {
                File.Delete(tempPatchedPath);
            }
        }
    }

    private static Instruction PreviousNonNop(Instruction instruction)
    {
        Instruction? current = instruction.Previous;
        while (current != null && current.OpCode.Code == Code.Nop)
        {
            current = current.Previous;
        }
        Assert.NotNull(current);
        return current!;
    }

    private static Instruction PreviousNonNopSteps(Instruction instruction, int steps)
    {
        Instruction current = instruction;
        for (int i = 0; i < steps; i++)
        {
            current = PreviousNonNop(current);
        }
        return current;
    }

    private static string BuildLivePatchedVintagestoryLib(out string tempPatchedPath)
    {
        string buildLibDir = Path.GetDirectoryName(PatchReader.FindRepositoryFile("build/VintagestoryLib/VintagestoryLib.csproj"))!;
        string? compiledLibPath = new[] { "Release", "Debug" }
            .Select(config => Path.GetFullPath(Path.Combine(buildLibDir, "bin", config, "net10.0", "VintagestoryLib.dll")))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        Assert.NotNull(compiledLibPath);

        string? vanillaLibPath = new[]
        {
            ".vanilla/win-x64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/win-x64/vintagestory/VintagestoryLib.dll",
            ".vanilla/linux-x64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/linux-x64/vintagestory/VintagestoryLib.dll",
        }
            .Select(rel => { try { return PatchReader.FindRepositoryFile(rel); } catch (FileNotFoundException) { return null; } })
            .FirstOrDefault(path => path != null && File.Exists(path));
        Assert.NotNull(vanillaLibPath);

        tempPatchedPath = Path.Combine(Path.GetTempPath(), $"optimum-ssbo-vram-patched-{Guid.NewGuid():N}.dll");
        int exitCode = Optimum.Patcher.Program.Run(new[] { vanillaLibPath!, compiledLibPath!, tempPatchedPath });
        Assert.Equal(0, exitCode);
        return tempPatchedPath;
    }

    [Fact]
    public void ChunkTesselator_BuildExtendedChunkDataLocksEachChunkOnce()
    {
        string patch = File.ReadAllText(PatchReader.FindRepositoryFile(
            "patches/VintagestoryLib/Vintagestory.Client.NoObf/ChunkTesselator.cs.patch"));
        string programCs = File.ReadAllText(PatchReader.FindRepositoryFile(
            "Optimum.Patcher/Program.cs"));

        Assert.Contains("cutting 54 -> 27 locks/chunk", patch);
        Assert.Contains("nbData.blocksLayer?.ClearPaletteOutsideMaxValue(count);", patch);
        Assert.Contains("chunkdatasNearby[chunkIdx] = nbData;", patch);
        Assert.DoesNotContain("lock (neighbor.packUnpackLock)", patch);
        Assert.Contains("new(\"Vintagestory.Client.NoObf.ChunkTesselator\", \"BuildExtendedChunkData\", 6)", programCs);
    }

    [Fact]
    public void ChunkIlluminator_PatchAndCecilEntriesMatch()
    {
        string patch = File.ReadAllText(PatchReader.FindRepositoryFile(
            "patches/VintagestoryLib/Vintagestory.Common/ChunkIlluminator.cs.patch"));
        string programCs = File.ReadAllText(PatchReader.FindRepositoryFile(
            "Optimum.Patcher/Program.cs"));
        string cecilOwned = File.ReadAllText(PatchReader.FindRepositoryFile(
            "patches/cecil-owned.list"));

        Assert.Contains("OptimumGetOrAddVisitedNode", patch);
        Assert.Contains("OptimumSpreadSunLightInColumnPacked", patch);
        Assert.Contains("patches/VintagestoryLib/Vintagestory.Common/ChunkIlluminator.cs.patch", cecilOwned);
        Assert.Contains("[\"Vintagestory.Common.ChunkIlluminator\"]", programCs);
        Assert.Contains("new(\"Vintagestory.Common.ChunkIlluminator\", \"UpdateLightAt\", 5)", programCs);
        Assert.Contains("new(\"Vintagestory.Common.ChunkIlluminator\", \"CollectLightValuesForLightSource\", 7)", programCs);
        Assert.Contains("new(\"Vintagestory.Common.ChunkIlluminator\", \"SunlightFlood\", 4)", programCs);
        Assert.Contains("new(\"Vintagestory.Common.ChunkIlluminator\", \"SunLightFloodNeighbourChunks\", 5)", programCs);
    }

    private sealed class FakeChunkState
    {
        public readonly int[] Blocks;
        public readonly int[] Sunlight;
        public readonly int[] Blocklight;
        public readonly HashSet<int> LightPositions = new();
        public int ModifiedCount;

        public FakeChunkState(int chunkSize)
        {
            int volume = chunkSize * chunkSize * chunkSize;
            Blocks = new int[volume];
            Sunlight = new int[volume];
            Blocklight = new int[volume];
        }
    }

    public class SimpleDispatchProxy : DispatchProxy
    {
        public System.Func<MethodInfo?, object?[]?, object?> Handler { get; set; } = (_, _) => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return Handler(targetMethod, args);
        }
    }

    private static T CreateProxy<T>(System.Func<MethodInfo?, object?[]?, object?> handler) where T : class
    {
        object proxy = DispatchProxy.Create<T, SimpleDispatchProxy>()!;
        ((SimpleDispatchProxy)proxy).Handler = handler;
        return (T)proxy;
    }

    private sealed class PatchedLibLoadContext : AssemblyLoadContext
    {
        public PatchedLibLoadContext() : base("OptimumPatchedLibTest", isCollectible: false) { }
        protected override Assembly? Load(AssemblyName assemblyName) => null;
    }

    private static readonly Lazy<Type?> PatchedChunkIlluminatorType = new(() =>
    {
        string repoRoot = Path.GetDirectoryName(PatchReader.FindRepositoryFile("VERSION"))!;
        string patchedPath = Path.Combine(repoRoot, "build", "VintagestoryLib", "bin", "Release", "net10.0", "VintagestoryLib-patched.dll");
        if (!File.Exists(patchedPath))
        {
            return null;
        }
        var alc = new PatchedLibLoadContext();
        Assembly asm = alc.LoadFromAssemblyPath(patchedPath);
        return asm.GetType("Vintagestory.Common.ChunkIlluminator", throwOnError: true);
    });

    private static Type? TryLoadPatchedChunkIlluminatorType() => PatchedChunkIlluminatorType.Value;

    private static IWorldChunk CreateFakeChunk(FakeChunkState state, IList<Block> blocks)
    {
        IChunkBlocks dataProxy = CreateProxy<IChunkBlocks>((method, args) => method?.Name switch
        {
            "get_Item" => state.Blocks[(int)args![0]!],
            "set_Item" => SetAndReturnNull(state.Blocks, (int)args![0]!, (int)args[1]!),
            _ => null
        });

        IChunkLight lightProxy = CreateProxy<IChunkLight>((method, args) => method?.Name switch
        {
            "GetSunlight" => state.Sunlight[(int)args![0]!],
            "SetSunlight" => SetAndReturnNull(state.Sunlight, (int)args![0]!, (int)args[1]!),
            "GetBlocklight" => state.Blocklight[(int)args![0]!] & 0x1F,
            "SetBlocklight" or "SetBlocklight_Buffered" => SetPackedBlocklight(state.Blocklight, (int)args![0]!, (int)args[1]!),
            "ClearLight" => ClearLights(state),
            _ => null
        });

        return CreateProxy<IWorldChunk>((method, args) => method?.Name switch
        {
            "get_Data" => dataProxy,
            "get_Lighting" => lightProxy,
            "get_LightPositions" => state.LightPositions,
            "Unpack" => null,
            "Unpack_ReadOnly" => true,
            "MarkModified" => IncrementModified(state),
            "GetLightAbsorptionAt" => blocks[state.Blocks[(int)args![0]!]].LightAbsorption,
            _ => null
        });

        static object? SetAndReturnNull(int[] array, int index, int value)
        {
            array[index] = value;
            return null;
        }

        static object? SetPackedBlocklight(int[] array, int index, int packed)
        {
            int brightness = (packed >> 5) & 0x1F;
            array[index] = (packed << 5) | brightness;
            return null;
        }

        static object? ClearLights(FakeChunkState s)
        {
            Array.Clear(s.Sunlight);
            Array.Clear(s.Blocklight);
            return null;
        }

        static object? IncrementModified(FakeChunkState s)
        {
            s.ModifiedCount++;
            return null;
        }
    }

    private static IChunkProvider CreateFakeProvider(
        Dictionary<(int X, int Y, int Z), IWorldChunk> chunks,
        int chunkMapSizeX,
        int chunkMapSizeZ)
    {
        return CreateProxy<IChunkProvider>((method, args) => method?.Name switch
        {
            "GetChunk" or "GetUnpackedChunkFast" => chunks.TryGetValue(((int)args![0]!, (int)args[1]!, (int)args[2]!), out var c) ? c : null,
            "ChunkIndex3D" => ((long)(int)args![1]! * chunkMapSizeZ + (int)args[2]!) * chunkMapSizeX + (int)args[0]!,
            _ => null
        });
    }

    [Fact]
    public void ChunkIlluminator_PatchedIl_PlaceAndRemoveBlockLightBlendsAndReusesScratch()
    {
        Type? illuminatorType = TryLoadPatchedChunkIlluminatorType();
        if (illuminatorType == null)
        {
            return;
        }

        const int chunkSize = 32;
        byte[] torchAHsv = new byte[] { 7, 7, 14 };
        byte[] torchBHsv = new byte[] { 40, 6, 12 };
        var air = new Block { BlockId = 0, LightAbsorption = 0, LightHsv = new byte[] { 0, 0, 0 } };
        var stone = new Block { BlockId = 1, LightAbsorption = 32, LightHsv = new byte[] { 0, 0, 0 } };
        var torchA = new Block { BlockId = 2, LightAbsorption = 0, LightHsv = torchAHsv };
        var torchB = new Block { BlockId = 3, LightAbsorption = 0, LightHsv = torchBHsv };
        var blocks = new List<Block> { air, stone, torchA, torchB };

        var states = new Dictionary<(int, int, int), FakeChunkState>();
        var chunks = new Dictionary<(int, int, int), IWorldChunk>();
        for (int cx = 0; cx < 3; cx++)
        {
            for (int cy = 0; cy < 2; cy++)
            {
                for (int cz = 0; cz < 3; cz++)
                {
                    var st = new FakeChunkState(chunkSize);
                    states[(cx, cy, cz)] = st;
                    chunks[(cx, cy, cz)] = CreateFakeChunk(st, blocks);
                }
            }
        }

        var provider = CreateFakeProvider(chunks, 3, 3);
        object illuminator = Activator.CreateInstance(illuminatorType, provider, null, chunkSize)!;
        illuminatorType.GetMethod("InitForWorld")!.Invoke(illuminator, new object[] { blocks, (ushort)31, 96, 64, 96 });
        MethodInfo placeLight = illuminatorType.GetMethod("PlaceBlockLight")!;
        MethodInfo removeLight = illuminatorType.GetMethod("RemoveBlockLight")!;

        static int Idx(int lx, int ly, int lz) => (ly * chunkSize + lz) * chunkSize + lx;

        // Place torchA at (33, 10, 33) -> chunk (1,0,1) local (1,10,1), crossing into (0,0,1) and (1,0,0)
        states[(1, 0, 1)].Blocks[Idx(1, 10, 1)] = 2;
        var touched1 = (FastSetOfLongs)placeLight.Invoke(illuminator, new object[] { torchAHsv, 33, 10, 33 })!;
        Assert.True(touched1.Count >= 3);
        Assert.Equal(14, states[(1, 0, 1)].Blocklight[Idx(1, 10, 1)] & 0x1F);
        Assert.Equal(13, states[(1, 0, 1)].Blocklight[Idx(2, 10, 1)] & 0x1F);
        Assert.Equal(12, states[(0, 0, 1)].Blocklight[Idx(31, 10, 1)] & 0x1F);

        // Place overlapping torchB at (37, 10, 33) -> blends at midpoint (35, 10, 33)
        states[(1, 0, 1)].Blocks[Idx(5, 10, 1)] = 3;
        placeLight.Invoke(illuminator, new object[] { torchBHsv, 37, 10, 33 });
        Assert.Equal(12, states[(1, 0, 1)].Blocklight[Idx(3, 10, 1)] & 0x1F);
        Assert.Equal(12, states[(1, 0, 1)].Blocklight[Idx(5, 10, 1)] & 0x1F);

        // Warm up reuse pool, then verify repeated Remove + Place stays low-allocation
        states[(1, 0, 1)].Blocks[Idx(5, 10, 1)] = 0;
        removeLight.Invoke(illuminator, new object[] { torchBHsv, 37, 10, 33 });
        Assert.Equal(10, states[(1, 0, 1)].Blocklight[Idx(5, 10, 1)] & 0x1F);

        states[(1, 0, 1)].Blocks[Idx(5, 10, 1)] = 3;
        placeLight.Invoke(illuminator, new object[] { torchBHsv, 37, 10, 33 });

        var placeDelegate = (System.Func<byte[], int, int, int, FastSetOfLongs>)Delegate.CreateDelegate(
            typeof(System.Func<byte[], int, int, int, FastSetOfLongs>), illuminator, placeLight);
        var removeDelegate = (System.Func<byte[], int, int, int, FastSetOfLongs>)Delegate.CreateDelegate(
            typeof(System.Func<byte[], int, int, int, FastSetOfLongs>), illuminator, removeLight);

        // One extra warm call on delegates before measuring
        states[(1, 0, 1)].Blocks[Idx(5, 10, 1)] = 0;
        removeDelegate(torchBHsv, 37, 10, 33);
        states[(1, 0, 1)].Blocks[Idx(5, 10, 1)] = 3;
        placeDelegate(torchBHsv, 37, 10, 33);

        // DispatchProxy itself boxes args during mock calls, so check internal pool count and absence of Vec3i dict growth
        FieldInfo? visitedPoolField = illuminatorType.GetField("optimumVisitedPool", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        FieldInfo? visitedNodesField = illuminatorType.GetField("VisitedNodes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(visitedPoolField);
        Assert.NotNull(visitedNodesField);
        Assert.NotNull(visitedPoolField!.GetValue(illuminator));
        var legacyDict = visitedNodesField!.GetValue(illuminator) as System.Collections.ICollection;
        Assert.NotNull(legacyDict);
        Assert.Empty(legacyDict);
    }

    [Fact]
    public void ChunkIlluminator_PatchedIl_SunlightFloodAndNeighborFloodPropagateUnderOverhang()
    {
        Type? illuminatorType = TryLoadPatchedChunkIlluminatorType();
        if (illuminatorType == null)
        {
            return;
        }

        const int chunkSize = 32;
        var air = new Block { BlockId = 0, LightAbsorption = 0, LightHsv = new byte[] { 0, 0, 0 } };
        var stone = new Block { BlockId = 1, LightAbsorption = 32, LightHsv = new byte[] { 0, 0, 0 } };
        var blocks = new List<Block> { air, stone };

        var states = new Dictionary<(int, int, int), FakeChunkState>();
        var chunks = new Dictionary<(int, int, int), IWorldChunk>();
        for (int cx = 0; cx < 2; cx++)
        {
            for (int cy = 0; cy < 2; cy++)
            {
                var st = new FakeChunkState(chunkSize);
                states[(cx, cy, 0)] = st;
                chunks[(cx, cy, 0)] = CreateFakeChunk(st, blocks);
            }
        }

        static int Idx(int lx, int ly, int lz) => (ly * chunkSize + lz) * chunkSize + lx;

        for (int lx = 16; lx < 32; lx++)
        {
            for (int lz = 0; lz < 32; lz++)
            {
                states[(0, 0, 0)].Blocks[Idx(lx, 20, lz)] = 1;
            }
        }
        for (int lx = 0; lx < 32; lx++)
        {
            for (int lz = 0; lz < 32; lz++)
            {
                states[(1, 0, 0)].Blocks[Idx(lx, 20, lz)] = 1;
            }
        }

        var provider = CreateFakeProvider(chunks, 2, 1);
        object illuminator = Activator.CreateInstance(illuminatorType, provider, null, chunkSize)!;
        illuminatorType.GetMethod("InitForWorld")!.Invoke(illuminator, new object[] { blocks, (ushort)31, 64, 64, 32 });
        MethodInfo sunlight = illuminatorType.GetMethod("Sunlight")!;
        MethodInfo sunlightFlood = illuminatorType.GetMethod("SunlightFlood")!;
        MethodInfo floodNeighbors = illuminatorType.GetMethod("SunLightFloodNeighbourChunks")!;

        IWorldChunk[] col0 = { chunks[(0, 0, 0)], chunks[(0, 1, 0)] };
        IWorldChunk[] col1 = { chunks[(1, 0, 0)], chunks[(1, 1, 0)] };

        sunlight.Invoke(illuminator, new object[] { col0, 0, 1, 0, 0 });
        sunlightFlood.Invoke(illuminator, new object[] { col0, 0, 1, 0 });
        sunlight.Invoke(illuminator, new object[] { col1, 1, 1, 0, 0 });
        sunlightFlood.Invoke(illuminator, new object[] { col1, 1, 1, 0 });

        Assert.Equal(31, states[(0, 0, 0)].Sunlight[Idx(15, 15, 16)]);
        Assert.Equal(30, states[(0, 0, 0)].Sunlight[Idx(16, 15, 16)]);
        Assert.Equal(15, states[(0, 0, 0)].Sunlight[Idx(31, 15, 16)]);
        Assert.Equal(0, states[(1, 0, 0)].Sunlight[Idx(0, 15, 16)]);

        byte touchedMask = (byte)floodNeighbors.Invoke(illuminator, new object[] { col0, 0, 1, 0, 0 })!;
        Assert.NotEqual(0, touchedMask);
        Assert.Equal(14, states[(1, 0, 0)].Sunlight[Idx(0, 15, 16)]);
        Assert.Equal(13, states[(1, 0, 0)].Sunlight[Idx(1, 15, 16)]);
        Assert.True(states[(1, 0, 0)].ModifiedCount > 0);
    }
}
