using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Xunit;

namespace Optimum.Tests;

[Collection("LightRgbsHarmony")]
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
            ".vanilla/osx-arm64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/osx-arm64/vintagestory/VintagestoryLib.dll",
            ".vanilla/osx-x64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/osx-x64/vintagestory/VintagestoryLib.dll",
        }
            .Select(relativePath => { try { return PatchReader.FindRepositoryFile(relativePath); } catch (FileNotFoundException) { return null; } })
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
        string patch = PatchReader.ReadPatch(
            "patches/VintagestoryLib/Vintagestory.Common/ChunkIlluminator.cs.patch");
        string modLoaderPatch = PatchReader.ReadPatch(
            "patches/VintagestoryLib/Vintagestory.Common/ModLoader.cs.patch");
        string programCs = File.ReadAllText(PatchReader.FindRepositoryFile(
            "Optimum.Patcher/Program.cs"));
        string cecilOwned = File.ReadAllText(PatchReader.FindRepositoryFile(
            "patches/cecil-owned.list"));

        Assert.Contains("OptimumGetOrAddVisitedNode", patch);
        Assert.Contains("OptimumSpreadSunLightInColumnPacked", patch);
        Assert.Contains("OptimumRefreshHarmonyPatchState", patch);
        Assert.Contains("OptimumHarmonyPatchState.RefreshChunkIlluminatorPatchState()", patch);
        Assert.Contains("OptimumSunlightFloodFast", patch);
        Assert.Contains("OptimumSunLightFloodNeighbourChunksFast", patch);
        Assert.Contains("OptimumCollectLightValuesFast", patch);
        Assert.Contains("Optimum.OptimumHarmonyPatchState.RefreshAll();", modLoaderPatch);
        Assert.Contains("patches/VintagestoryLib/Vintagestory.Common/ChunkIlluminator.cs.patch", cecilOwned);
        Assert.Contains("patches/VintagestoryLib/Vintagestory.Common/ModLoader.cs.patch", cecilOwned);
        Assert.Contains("\"Optimum.OptimumHarmonyPatchState\"", programCs);
        Assert.Contains("[\"Vintagestory.Common.ChunkIlluminator\"]", programCs);
        Assert.Contains("\"optimumUseFastCollect\"", programCs);
        Assert.Contains("\"optimumHarmonyPatchMask\"", programCs);
        Assert.Contains("\"OptimumRefreshHarmonyPatchState\"", programCs);
        Assert.Contains("\"OptimumSunlightFloodFast\"", programCs);
        Assert.Contains("\"OptimumSunLightFloodNeighbourChunksFast\"", programCs);
        Assert.Contains("\"OptimumCollectLightValuesFast\"", programCs);
        Assert.Contains("new(\"Vintagestory.Common.ChunkIlluminator\", \"InitForWorld\", 5)", programCs);
        Assert.Contains("new(\"Vintagestory.Common.ChunkIlluminator\", \"UpdateLightAt\", 5)", programCs);
        Assert.Contains("new(\"Vintagestory.Common.ChunkIlluminator\", \"CollectLightValuesForLightSource\", 7)", programCs);
        Assert.Contains("new(\"Vintagestory.Common.ChunkIlluminator\", \"SunlightFlood\", 4)", programCs);
        Assert.Contains("new(\"Vintagestory.Common.ChunkIlluminator\", \"SunLightFloodNeighbourChunks\", 5)", programCs);
        Assert.Contains("new(\"Vintagestory.Common.ModLoader\", \"RunModPhase\", 1)", programCs);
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

    private static string? FindHarmonyDll(string repoRoot)
    {
        foreach (string relativePath in new[]
        {
            Path.Combine(".vanilla", "win-x64", "vintagestory", "Lib", "0Harmony.dll"),
            Path.Combine(".vanilla", "linux-x64", "vintagestory", "Lib", "0Harmony.dll"),
            Path.Combine(".vanilla", "osx-arm64", "vintagestory", "Lib", "0Harmony.dll"),
            Path.Combine(".vanilla", "osx-x64", "vintagestory", "Lib", "0Harmony.dll"),
        })
        {
            string fullPath = Path.Combine(repoRoot, relativePath);
            if (File.Exists(fullPath))
            {
                return fullPath;
            }
        }
        return null;
    }

    private static Assembly? LoadSharedHarmonyAssembly(string repoRoot)
    {
        string? harmonyDllPath = FindHarmonyDll(repoRoot);
        if (harmonyDllPath != null)
        {
            string harmonyLibDir = Path.GetDirectoryName(harmonyDllPath)!;
            EnsureDefaultHarmonyDepsResolver(harmonyLibDir);
        }
        Assembly? existing = AssemblyLoadContext.Default.Assemblies
            .FirstOrDefault(assembly => string.Equals(assembly.GetName().Name, "0Harmony", StringComparison.OrdinalIgnoreCase));
        if (existing != null)
        {
            return existing;
        }
        return harmonyDllPath != null ? AssemblyLoadContext.Default.LoadFromAssemblyPath(harmonyDllPath) : null;
    }

    private static readonly object HarmonyResolverLock = new();
    private static string? registeredHarmonyLibDir;

    private static void EnsureDefaultHarmonyDepsResolver(string harmonyLibDir)
    {
        lock (HarmonyResolverLock)
        {
            if (registeredHarmonyLibDir != null)
            {
                return;
            }
            registeredHarmonyLibDir = harmonyLibDir;
            AssemblyLoadContext.Default.Resolving += (ctx, name) =>
            {
                if (name.Name == null ||
                    (!name.Name.StartsWith("MonoMod.", StringComparison.OrdinalIgnoreCase) &&
                     !string.Equals(name.Name, "0Harmony", StringComparison.OrdinalIgnoreCase)))
                {
                    return null;
                }
                string candidate = Path.Combine(harmonyLibDir, name.Name + ".dll");
                return File.Exists(candidate) ? ctx.LoadFromAssemblyPath(candidate) : null;
            };
        }
    }

    private sealed class PatchedLibLoadContext : AssemblyLoadContext
    {
        private readonly string repoRoot;

        public PatchedLibLoadContext(string repoRoot, string name = "OptimumPatchedLibTest")
            : base(name, isCollectible: false)
        {
            this.repoRoot = repoRoot;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, "0Harmony", StringComparison.OrdinalIgnoreCase))
            {
                return LoadSharedHarmonyAssembly(repoRoot);
            }
            return null;
        }
    }

    private static readonly Lazy<Type?> PatchedChunkIlluminatorType = new(() =>
    {
        string repoRoot = Path.GetDirectoryName(PatchReader.FindRepositoryFile("VERSION"))!;
        string patchedPath = Path.Combine(repoRoot, "build", "VintagestoryLib", "bin", "Release", "net10.0", "VintagestoryLib-patched.dll");
        if (!File.Exists(patchedPath))
        {
            return null;
        }
        var alc = new PatchedLibLoadContext(repoRoot);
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

    private static FieldInfo? harmonyTestVisitedNodesField;
    private static Type? harmonyTestLsabType;
    private static MethodInfo? harmonyTestAddHsvMethod;
    private static int harmonyCollectPrefixCalls;
    private static int harmonyCollectPostfixSawNodes;
    private static int harmonyRecalcPrefixCalls;
    private static int harmonySpreadInColumnPrefixCalls;

    private static bool HarmonyCollectPrefixReturningFalse(object __instance, int posX, int posY, int posZ, int forPosX, int forPosY, int forPosZ, int forRange)
    {
        harmonyCollectPrefixCalls++;
        var visited = (System.Collections.IDictionary)harmonyTestVisitedNodesField!.GetValue(__instance)!;
        AddNode(visited, posX, posY, posZ, 7, 7, 14);
        AddNode(visited, posX + 1, posY, posZ, 7, 7, 13);
        return false;

        static void AddNode(System.Collections.IDictionary dict, int x, int y, int z, byte h, byte s, byte v)
        {
            var key = new Vec3i(x, y, z);
            object? lsab = dict.Contains(key) ? dict[key] : null;
            if (lsab == null)
            {
                lsab = Activator.CreateInstance(harmonyTestLsabType!)!;
                dict[key] = lsab;
            }
            harmonyTestAddHsvMethod!.Invoke(lsab, new object[] { h, s, v });
        }
    }

    private static int harmonyUpdateLightPostfixSawNodes;
    private static int harmonyTranspilerMatchedVisitedNodes;
    private static int harmonyTranspilerMatchedAddHsv;
    private static int harmonyConditionalSkipX;

    private static bool HarmonyCollectConditionalPrefix(object __instance, int posX, int posY, int posZ, int forPosX, int forPosY, int forPosZ, int forRange)
    {
        if (posX != harmonyConditionalSkipX)
        {
            return true;
        }
        var visited = (System.Collections.IDictionary)harmonyTestVisitedNodesField!.GetValue(__instance)!;
        var key = new Vec3i(posX + 2, posY, posZ);
        object? lsab = visited.Contains(key) ? visited[key] : null;
        if (lsab == null)
        {
            lsab = Activator.CreateInstance(harmonyTestLsabType!)!;
            visited[key] = lsab;
        }
        harmonyTestAddHsvMethod!.Invoke(lsab, new object[] { (byte)7, (byte)7, (byte)15 });
        return false;
    }

    private static void HarmonyCollectPostfixInspectVisitedNodes(object __instance)
    {
        var visited = (System.Collections.ICollection)harmonyTestVisitedNodesField!.GetValue(__instance)!;
        harmonyCollectPostfixSawNodes = visited.Count;
    }

    private static IEnumerable<T> HarmonyCollectTranspilerProbe<T>(IEnumerable<T> instructions)
    {
        var instructionList = instructions.ToList();
        foreach (T instruction in instructionList)
        {
            object? operand = instruction?.GetType().GetField("operand")?.GetValue(instruction);
            if (operand is FieldInfo fieldInfo && fieldInfo.Name == "VisitedNodes")
            {
                harmonyTranspilerMatchedVisitedNodes++;
            }
            else if (operand is MethodInfo methodInfo && methodInfo.Name == "AddHsv")
            {
                harmonyTranspilerMatchedAddHsv++;
            }
        }
        return instructionList;
    }

    private static bool HarmonyRecalcPrefix(Vec3i pos, object lsab)
    {
        harmonyRecalcPrefixCalls++;
        return true;
    }

    private static void HarmonyUpdateLightPostfixInspectVisitedNodes(object __instance)
    {
        var visited = (System.Collections.ICollection)harmonyTestVisitedNodesField!.GetValue(__instance)!;
        harmonyUpdateLightPostfixSawNodes = visited.Count;
    }

    private static bool HarmonySpreadSunLightInColumnPrefix(Stack<BlockPos> stack, IWorldChunk[] chunks)
    {
        harmonySpreadInColumnPrefixCalls++;
        return true;
    }

    [Fact]
    public void ChunkIlluminator_PatchedIl_RespectsHarmonyPatchesAndRestoresFastPath()
    {
        string repoRoot = Path.GetDirectoryName(PatchReader.FindRepositoryFile("VERSION"))!;
        Assembly? harmonyAssembly = LoadSharedHarmonyAssembly(repoRoot);
        Assert.NotNull(harmonyAssembly);

        string tempPatchedPath;
        string patchedPath = BuildLivePatchedVintagestoryLib(out tempPatchedPath);
        try
        {
            // Verify MemberInjector preserved MethodImplOptions.NoInlining on shared Harmony probe helpers
            using (AssemblyDefinition patchedDef = AssemblyDefinition.ReadAssembly(patchedPath))
            {
                TypeDefinition harmonyStateDef = patchedDef.MainModule.GetType("Optimum.OptimumHarmonyPatchState")!;
                MethodDefinition queryChunkMaskDef = harmonyStateDef.Methods.Single(m => m.Name == "QueryChunkIlluminatorPatchMask");
                MethodDefinition queryLightMaskDef = harmonyStateDef.Methods.Single(m => m.Name == "QueryLightHarmonyPatchMask");
                MethodDefinition resolveSharedDef = harmonyStateDef.Methods.Single(m => m.Name == "ResolveHarmonySharedState");
                Assert.True(queryChunkMaskDef.NoInlining, "QueryChunkIlluminatorPatchMask must preserve NoInlining in patched IL");
                Assert.True(queryLightMaskDef.NoInlining, "QueryLightHarmonyPatchMask must preserve NoInlining in patched IL");
                Assert.True(resolveSharedDef.NoInlining, "ResolveHarmonySharedState must preserve NoInlining in patched IL");
            }

            var loadContext = new PatchedLibLoadContext(repoRoot, $"OptimumChunkIlluminatorHarmony883-{Guid.NewGuid():N}");
            Assembly patchedLibAssembly = loadContext.LoadFromAssemblyPath(patchedPath);
            Type illuminatorType = patchedLibAssembly.GetType("Vintagestory.Common.ChunkIlluminator", throwOnError: true)!;
            harmonyTestVisitedNodesField = illuminatorType.GetField("VisitedNodes", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
            FieldInfo optVisitedPoolField = illuminatorType.GetField("optimumVisitedPool", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
            FieldInfo patchMaskField = illuminatorType.GetField("optimumHarmonyPatchMask", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            harmonyTestLsabType = patchedLibAssembly.GetType("Vintagestory.Common.LightSourcesAtBlock", throwOnError: true)!;
            harmonyTestAddHsvMethod = harmonyTestLsabType.GetMethod("AddHsv")!;

            MethodInfo refreshHarmonyState = illuminatorType.GetMethod("OptimumRefreshHarmonyPatchState", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            MethodInfo initForWorld = illuminatorType.GetMethod("InitForWorld")!;
            MethodInfo placeLight = illuminatorType.GetMethod("PlaceBlockLight")!;
            MethodInfo removeLight = illuminatorType.GetMethod("RemoveBlockLight")!;
            MethodInfo sunlight = illuminatorType.GetMethod("Sunlight")!;
            MethodInfo sunlightFlood = illuminatorType.GetMethod("SunlightFlood")!;
            MethodInfo floodNeighbors = illuminatorType.GetMethod("SunLightFloodNeighbourChunks")!;
            MethodInfo collectMethod = illuminatorType.GetMethod("CollectLightValuesForLightSource", BindingFlags.Instance | BindingFlags.NonPublic)!;
            MethodInfo recalcMethod = illuminatorType.GetMethod("RecalcBlockLightAtPos", BindingFlags.Instance | BindingFlags.NonPublic)!;
            MethodInfo updateLightMethod = illuminatorType.GetMethod("UpdateLightAt", BindingFlags.Instance | BindingFlags.NonPublic)!;
            MethodInfo spreadColMethod = illuminatorType.GetMethod("SpreadSunLightInColumn", BindingFlags.Instance | BindingFlags.Public)!;

            Type harmonyType = harmonyAssembly!.GetType("HarmonyLib.Harmony", throwOnError: true)!;
            Type harmonyMethodType = harmonyAssembly.GetType("HarmonyLib.HarmonyMethod", throwOnError: true)!;
            string harmonyId = $"optimum.test.chunkilluminator.883.{Guid.NewGuid():N}";
            object harmony = Activator.CreateInstance(harmonyType, harmonyId)!;
            MethodInfo patchMethod = harmonyType.GetMethod("Patch", new[]
            {
                typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType
            })!;
            MethodInfo unpatchAllMethod = harmonyType.GetMethod("UnpatchAll", new[] { typeof(string) })!;

            const int chunkSize = 32;
            byte[] torchHsv = new byte[] { 7, 7, 14 };
            byte[] dimTorchHsv = new byte[] { 40, 6, 12 };
            var air = new Block { BlockId = 0, LightAbsorption = 0, LightHsv = new byte[] { 0, 0, 0 } };
            var stone = new Block { BlockId = 1, LightAbsorption = 32, LightHsv = new byte[] { 0, 0, 0 } };
            var torch = new Block { BlockId = 2, LightAbsorption = 0, LightHsv = torchHsv };
            var dimTorch = new Block { BlockId = 3, LightAbsorption = 0, LightHsv = dimTorchHsv };
            var blocks = new List<Block> { air, stone, torch, dimTorch };
            static int Idx(int lx, int ly, int lz) => (ly * chunkSize + lz) * chunkSize + lx;

            (object illuminator, Dictionary<(int, int, int), FakeChunkState> chunkStates, Dictionary<(int, int, int), IWorldChunk> chunks) CreateWorld()
            {
                var chunkStates = new Dictionary<(int, int, int), FakeChunkState>();
                var chunks = new Dictionary<(int, int, int), IWorldChunk>();
                for (int cx = 0; cx < 3; cx++)
                {
                    for (int cy = 0; cy < 2; cy++)
                    {
                        for (int cz = 0; cz < 3; cz++)
                        {
                            var state = new FakeChunkState(chunkSize);
                            chunkStates[(cx, cy, cz)] = state;
                            chunks[(cx, cy, cz)] = CreateFakeChunk(state, blocks);
                        }
                    }
                }
                var provider = CreateFakeProvider(chunks, 3, 3);
                object illuminator = Activator.CreateInstance(illuminatorType, provider, null, chunkSize)!;
                initForWorld.Invoke(illuminator, new object[] { blocks, (ushort)31, 96, 64, 96 });
                return (illuminator, chunkStates, chunks);
            }

            try
            {
                // 1. Prefix returning false and populating VisitedNodes (matches Immersive Light) + RemoveBlockLight
                harmonyCollectPrefixCalls = 0;
                object collectPrefix = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonyCollectPrefixReturningFalse), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                patchMethod.Invoke(harmony, new object?[] { collectMethod, collectPrefix, null, null, null });

                var (modIlluminator, modStates, _) = CreateWorld();
                Assert.NotEqual(0, (int)patchMaskField.GetValue(null)! & 2);
                modStates[(1, 0, 1)].Blocks[Idx(8, 16, 8)] = 2;
                var touched1 = (FastSetOfLongs)placeLight.Invoke(modIlluminator, new object[] { torchHsv, 40, 16, 40 })!;
                Assert.True(touched1.Count >= 1);
                Assert.Equal(14, modStates[(1, 0, 1)].Blocklight[Idx(8, 16, 8)] & 0x1F);
                Assert.Equal(13, modStates[(1, 0, 1)].Blocklight[Idx(9, 16, 8)] & 0x1F);
                Assert.Equal(2, ((System.Collections.ICollection)harmonyTestVisitedNodesField.GetValue(modIlluminator)!).Count);

                modStates[(2, 0, 1)].Blocks[Idx(6, 16, 8)] = 2;
                var touched2 = (FastSetOfLongs)placeLight.Invoke(modIlluminator, new object[] { torchHsv, 70, 16, 40 })!;
                Assert.True(touched2.Count >= 1);
                Assert.Equal(14, modStates[(2, 0, 1)].Blocklight[Idx(6, 16, 8)] & 0x1F);
                Assert.Equal(2, harmonyCollectPrefixCalls);
                // VisitedNodes must be cleared before the second placement instead of accumulating entries
                Assert.Equal(2, ((System.Collections.ICollection)harmonyTestVisitedNodesField.GetValue(modIlluminator)!).Count);

                modStates[(2, 0, 1)].Blocks[Idx(6, 16, 8)] = 0;
                removeLight.Invoke(modIlluminator, new object[] { torchHsv, 70, 16, 40 });
                Assert.Equal(0, modStates[(2, 0, 1)].Blocklight[Idx(6, 16, 8)] & 0x1F);
                unpatchAllMethod.Invoke(harmony, new object?[] { harmonyId });

                // 2. Conditional Prefix (returns false for torch A, true for overlapping torch B) blends in VisitedNodes
                harmonyConditionalSkipX = 40;
                object conditionalPrefix = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonyCollectConditionalPrefix), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                patchMethod.Invoke(harmony, new object?[] { collectMethod, conditionalPrefix, null, null, null });

                var (blendIlluminator, blendStates, _) = CreateWorld();
                blendStates[(1, 0, 1)].Blocks[Idx(8, 16, 8)] = 2;  // (40,16,40) -> mod writes brightness 15 at (42,16,40)
                placeLight.Invoke(blendIlluminator, new object[] { torchHsv, 40, 16, 40 });
                blendStates[(1, 0, 1)].Blocks[Idx(12, 16, 8)] = 3; // (44,16,40) -> vanilla fallback blends at (42,16,40)
                placeLight.Invoke(blendIlluminator, new object[] { dimTorchHsv, 44, 16, 40 });
                Assert.Equal(15, blendStates[(1, 0, 1)].Blocklight[Idx(10, 16, 8)] & 0x1F);
                Assert.Equal(12, blendStates[(1, 0, 1)].Blocklight[Idx(12, 16, 8)] & 0x1F);
                unpatchAllMethod.Invoke(harmony, new object?[] { harmonyId });

                // 3. Postfix on CollectLightValuesForLightSource reads populated VisitedNodes
                harmonyCollectPostfixSawNodes = 0;
                object collectPostfix = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonyCollectPostfixInspectVisitedNodes), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                patchMethod.Invoke(harmony, new object?[] { collectMethod, null, collectPostfix, null, null });

                var (postfixIlluminator, postfixStates, _) = CreateWorld();
                postfixStates[(1, 0, 1)].Blocks[Idx(8, 16, 8)] = 2;
                placeLight.Invoke(postfixIlluminator, new object[] { torchHsv, 40, 16, 40 });
                Assert.True(harmonyCollectPostfixSawNodes > 0);
                Assert.Equal(14, postfixStates[(1, 0, 1)].Blocklight[Idx(8, 16, 8)] & 0x1F);
                unpatchAllMethod.Invoke(harmony, new object?[] { harmonyId });

                // 4. Transpiler on CollectLightValuesForLightSource sees vanilla VisitedNodes and AddHsv in active IL
                harmonyTranspilerMatchedVisitedNodes = 0;
                harmonyTranspilerMatchedAddHsv = 0;
                Type codeInstructionType = harmonyAssembly.GetType("HarmonyLib.CodeInstruction", throwOnError: true)!;
                MethodInfo transpilerMethod = typeof(FlightHitchAndLightingHotpathTests)
                    .GetMethod(nameof(HarmonyCollectTranspilerProbe), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(codeInstructionType);
                object collectTranspiler = Activator.CreateInstance(harmonyMethodType, transpilerMethod)!;
                patchMethod.Invoke(harmony, new object?[] { collectMethod, null, null, collectTranspiler, null });

                var (transpilerIlluminator, transpilerStates, _) = CreateWorld();
                transpilerStates[(1, 0, 1)].Blocks[Idx(8, 16, 8)] = 2;
                placeLight.Invoke(transpilerIlluminator, new object[] { torchHsv, 40, 16, 40 });
                Assert.True(harmonyTranspilerMatchedVisitedNodes >= 2);
                Assert.True(harmonyTranspilerMatchedAddHsv >= 2);
                Assert.Equal(14, transpilerStates[(1, 0, 1)].Blocklight[Idx(8, 16, 8)] & 0x1F);
                Assert.True(((System.Collections.ICollection)harmonyTestVisitedNodesField.GetValue(transpilerIlluminator)!).Count > 0);
                unpatchAllMethod.Invoke(harmony, new object?[] { harmonyId });

                // 5. Prefix on RecalcBlockLightAtPos executes instead of being bypassed
                harmonyRecalcPrefixCalls = 0;
                object recalcPrefix = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonyRecalcPrefix), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                patchMethod.Invoke(harmony, new object?[] { recalcMethod, recalcPrefix, null, null, null });

                var (recalcIlluminator, recalcStates, _) = CreateWorld();
                recalcStates[(1, 0, 1)].Blocks[Idx(8, 16, 8)] = 2;
                placeLight.Invoke(recalcIlluminator, new object[] { torchHsv, 40, 16, 40 });
                Assert.True(harmonyRecalcPrefixCalls > 0);
                Assert.Equal(14, recalcStates[(1, 0, 1)].Blocklight[Idx(8, 16, 8)] & 0x1F);
                unpatchAllMethod.Invoke(harmony, new object?[] { harmonyId });

                // 6. Postfix on UpdateLightAt reads populated VisitedNodes
                harmonyUpdateLightPostfixSawNodes = 0;
                object updateLightPostfix = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonyUpdateLightPostfixInspectVisitedNodes), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                patchMethod.Invoke(harmony, new object?[] { updateLightMethod, null, updateLightPostfix, null, null });

                var (updateIlluminator, updateStates, _) = CreateWorld();
                updateStates[(1, 0, 1)].Blocks[Idx(8, 16, 8)] = 2;
                placeLight.Invoke(updateIlluminator, new object[] { torchHsv, 40, 16, 40 });
                Assert.True(harmonyUpdateLightPostfixSawNodes > 0);
                Assert.Equal(14, updateStates[(1, 0, 1)].Blocklight[Idx(8, 16, 8)] & 0x1F);
                unpatchAllMethod.Invoke(harmony, new object?[] { harmonyId });

                // 7. Prefix on SpreadSunLightInColumn runs in both SunlightFlood and SunLightFloodNeighbourChunks
                harmonySpreadInColumnPrefixCalls = 0;
                object spreadPrefix = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonySpreadSunLightInColumnPrefix), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                patchMethod.Invoke(harmony, new object?[] { spreadColMethod, spreadPrefix, null, null, null });

                var (sunIlluminator, sunStates, sunChunks) = CreateWorld();
                Assert.NotEqual(0, (int)patchMaskField.GetValue(null)! & 1);
                for (int lx = 16; lx < 32; lx++)
                {
                    for (int lz = 0; lz < 32; lz++)
                    {
                        sunStates[(0, 0, 0)].Blocks[Idx(lx, 20, lz)] = 1;
                    }
                }
                for (int lx = 0; lx < 32; lx++)
                {
                    for (int lz = 0; lz < 32; lz++)
                    {
                        sunStates[(1, 0, 0)].Blocks[Idx(lx, 20, lz)] = 1;
                    }
                }
                IWorldChunk[] col0 = { sunChunks[(0, 0, 0)], sunChunks[(0, 1, 0)] };
                IWorldChunk[] col1 = { sunChunks[(1, 0, 0)], sunChunks[(1, 1, 0)] };
                sunlight.Invoke(sunIlluminator, new object[] { col0, 0, 1, 0, 0 });
                sunlightFlood.Invoke(sunIlluminator, new object[] { col0, 0, 1, 0 });
                int callsAfterFlood = harmonySpreadInColumnPrefixCalls;
                Assert.True(callsAfterFlood > 0);

                sunlight.Invoke(sunIlluminator, new object[] { col1, 1, 1, 0, 0 });
                sunlightFlood.Invoke(sunIlluminator, new object[] { col1, 1, 1, 0 });
                byte mask = (byte)floodNeighbors.Invoke(sunIlluminator, new object[] { col0, 0, 1, 0, 0 })!;
                Assert.NotEqual(0, mask);
                Assert.True(harmonySpreadInColumnPrefixCalls > callsAfterFlood);
                Assert.Equal(14, sunStates[(1, 0, 0)].Sunlight[Idx(0, 15, 16)]);
                unpatchAllMethod.Invoke(harmony, new object?[] { harmonyId });

                // 8. After UnpatchAll + lifecycle refresh, the SAME illuminator clears stale VisitedNodes
                //    and resumes the fast path without per-call Harmony deserialization
                refreshHarmonyState.Invoke(null, null);
                Assert.Equal(0, (int)patchMaskField.GetValue(null)!);

                Assert.True(((System.Collections.ICollection)harmonyTestVisitedNodesField.GetValue(updateIlluminator)!).Count > 0);
                placeLight.Invoke(updateIlluminator, new object[] { torchHsv, 40, 16, 40 });
                Assert.Equal(14, updateStates[(1, 0, 1)].Blocklight[Idx(8, 16, 8)] & 0x1F);
                Assert.NotNull(optVisitedPoolField.GetValue(updateIlluminator));
                Assert.Empty((System.Collections.ICollection)harmonyTestVisitedNodesField.GetValue(updateIlluminator)!);

                // SunlightFlood on the same unpatched instance resumes the packed path without firing the removed prefix
                int callsBeforeFastSun = harmonySpreadInColumnPrefixCalls;
                sunlight.Invoke(sunIlluminator, new object[] { col0, 0, 1, 0, 0 });
                sunlightFlood.Invoke(sunIlluminator, new object[] { col0, 0, 1, 0 });
                Assert.Equal(callsBeforeFastSun, harmonySpreadInColumnPrefixCalls);
                Assert.Equal(15, sunStates[(0, 0, 0)].Sunlight[Idx(31, 15, 16)]);
            }
            finally
            {
                unpatchAllMethod.Invoke(harmony, new object?[] { harmonyId });
                refreshHarmonyState.Invoke(null, null);
            }
        }
        finally
        {
            harmonyTestVisitedNodesField = null;
            harmonyTestLsabType = null;
            harmonyTestAddHsvMethod = null;
            TryDeleteTempAssembly(tempPatchedPath);
        }
    }

    private static void TryDeleteTempAssembly(string path)
    {
        if (!File.Exists(path))
        {
            return;
        }
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static int harmonyWorldMapLightPostfixCalls;
    private static int harmonyWorldMapLightPrefixCalls;
    private static int harmonyWorldMapLightFinalizerCalls;
    private static int harmonyWorldMapTranspilerMatchedLoadHsv;
    private static int harmonyWorldMapTranspilerMatchedHsvToRgb;
    private static int harmonyAccessorXyzPostfixCalls;
    private static int harmonyAccessorPosPostfixCalls;
    private static int harmonyLoadLightHsvPostfixCalls;

    private static void HarmonyWorldMapGetLightPostfix(Vec4f __result)
    {
        harmonyWorldMapLightPostfixCalls++;
        __result.A = 0.25f;
    }

    private static bool HarmonyWorldMapGetLightPrefix(ref Vec4f __result)
    {
        harmonyWorldMapLightPrefixCalls++;
        __result = new Vec4f(0.125f, 0.25f, 0.375f, 0.5f);
        return false;
    }

    private static bool HarmonyWorldMapGetLightNullPrefix(ref Vec4f? __result)
    {
        __result = null;
        return false;
    }

    private static Exception? HarmonyWorldMapGetLightFinalizer(Exception? __exception)
    {
        harmonyWorldMapLightFinalizerCalls++;
        return __exception;
    }

    private static IEnumerable<T> HarmonyWorldMapGetLightTranspilerProbe<T>(IEnumerable<T> instructions)
    {
        var instructionList = instructions.ToList();
        foreach (T instruction in instructionList)
        {
            object? operand = instruction?.GetType().GetField("operand")?.GetValue(instruction);
            if (operand is MethodInfo methodInfo)
            {
                if (methodInfo.Name == "LoadLightHSVLevels")
                {
                    harmonyWorldMapTranspilerMatchedLoadHsv++;
                }
                else if (methodInfo.Name == "HsvToRgb")
                {
                    harmonyWorldMapTranspilerMatchedHsvToRgb++;
                }
            }
        }
        return instructionList;
    }

    private static void HarmonyAccessorXyzPostfix(Vec4f __result)
    {
        harmonyAccessorXyzPostfixCalls++;
        __result.A = 0.375f;
    }

    private static void HarmonyAccessorPosPostfix(Vec4f __result)
    {
        harmonyAccessorPosPostfixCalls++;
        __result.A = 0.125f;
    }

    private static void HarmonyLoadLightHsvPostfix(ref int __result)
    {
        harmonyLoadLightHsvPostfixCalls++;
        __result = 16;
    }

    [Fact]
    public void WorldMap_PatchedIl_RespectsHarmonyPatchesAndRestoresFastPath()
    {
        string repoRoot = Path.GetDirectoryName(PatchReader.FindRepositoryFile("VERSION"))!;
        Assembly? harmonyAssembly = LoadSharedHarmonyAssembly(repoRoot);
        Assert.NotNull(harmonyAssembly);

        string patchedPath = BuildLivePatchedVintagestoryLib(out string tempPatchedPath);
        try
        {
            // Verify Cecil IL: NoInlining preserved on Harmony probes and cold fallback,
            // ClientWorldMap..ctor calls RefreshLightPatchState without tick polling or <>O caches,
            // ModLoader.RunModPhase calls RefreshAll, and SystemRenderEntities syncs & gates batching.
            using (AssemblyDefinition patchedDef = AssemblyDefinition.ReadAssembly(patchedPath))
            {
                TypeDefinition harmonyStateDef = patchedDef.MainModule.GetType("Optimum.OptimumHarmonyPatchState")!;
                Assert.True(harmonyStateDef.Methods.Single(m => m.Name == "QueryLightHarmonyPatchMask").NoInlining);
                Assert.True(harmonyStateDef.Methods.Single(m => m.Name == "ResolveHarmonySharedState").NoInlining);

                TypeDefinition worldMapDef = patchedDef.MainModule.GetType("Vintagestory.Common.WorldMap")!;
                Assert.True(worldMapDef.Methods.Single(m => m.Name == "OptimumFillLightRGBSVec4fPatched").NoInlining);

                TypeDefinition clientWorldMapDef = patchedDef.MainModule.GetType("Vintagestory.Client.NoObf.ClientWorldMap")!;
                MethodDefinition clientWorldMapCtor = clientWorldMapDef.Methods.Single(m => m.Name == ".ctor" && m.Parameters.Count == 1);
                Assert.Contains(clientWorldMapCtor.Body.Instructions, ins =>
                    ins.Operand is MethodReference mr && mr.DeclaringType.Name == "OptimumHarmonyPatchState" && mr.Name == "RefreshLightPatchState");
                Assert.DoesNotContain(clientWorldMapCtor.Body.Instructions, ins =>
                    ins.Operand is FieldReference fr && fr.DeclaringType.Name.Contains("<>O"));

                TypeDefinition modLoaderDef = patchedDef.MainModule.GetType("Vintagestory.Common.ModLoader")!;
                MethodDefinition runModPhaseDef = modLoaderDef.Methods.Single(m => m.Name == "RunModPhase" && m.Parameters.Count == 1);
                Assert.Contains(runModPhaseDef.Body.Instructions, ins =>
                    ins.Operand is MethodReference mr && mr.DeclaringType.Name == "OptimumHarmonyPatchState" && mr.Name == "RefreshAll");

                TypeDefinition entityRenderDef = patchedDef.MainModule.GetType("Vintagestory.Client.NoObf.SystemRenderEntities")!;
                MethodDefinition onBeforeRenderDef = entityRenderDef.Methods.Single(m => m.Name == "OnBeforeRender" && m.Parameters.Count == 1);
                Assert.Contains(onBeforeRenderDef.Body.Instructions, ins =>
                    ins.Operand is MethodReference mr && mr.DeclaringType.Name == "OptimumHarmonyPatchState" && mr.Name == "SyncLightPatchStateIfChanged");
                Assert.Contains(onBeforeRenderDef.Body.Instructions, ins =>
                    ins.Operand is MethodReference mr && mr.DeclaringType.Name == "OptimumHarmonyPatchState" && mr.Name == "get_HasLightHarmonyPatches");
            }

            var loadContext = new PatchedLibLoadContext(repoRoot, $"OptimumWorldMapHarmony884-{Guid.NewGuid():N}");
            Assembly patchedLibAssembly = loadContext.LoadFromAssemblyPath(patchedPath);
            Type harmonyStateType = patchedLibAssembly.GetType("Optimum.OptimumHarmonyPatchState", throwOnError: true)!;
            Type worldMapType = patchedLibAssembly.GetType("Vintagestory.Common.WorldMap", throwOnError: true)!;
            Type clientWorldMapType = patchedLibAssembly.GetType("Vintagestory.Client.NoObf.ClientWorldMap", throwOnError: true)!;
            Type accessorBaseType = patchedLibAssembly.GetType("Vintagestory.Common.BlockAccessorBase", throwOnError: true)!;
            Type accessorRelaxedType = patchedLibAssembly.GetType("Vintagestory.Common.BlockAccessorRelaxed", throwOnError: true)!;

            PropertyInfo lightMaskProp = harmonyStateType.GetProperty("LightHarmonyPatchMask", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            PropertyInfo hasLightPatchesProp = harmonyStateType.GetProperty("HasLightHarmonyPatches", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            FieldInfo harmonySeenField = harmonyStateType.GetField("harmonySeen", BindingFlags.Static | BindingFlags.NonPublic)!;
            FieldInfo harmonyHookedField = harmonyStateType.GetField("assemblyLoadHooked", BindingFlags.Static | BindingFlags.NonPublic)!;
            MethodInfo onAssemblyLoad = harmonyStateType.GetMethod("OnAssemblyLoad", BindingFlags.Static | BindingFlags.NonPublic)!;
            MethodInfo refreshState = harmonyStateType.GetMethod("RefreshLightPatchState", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            MethodInfo syncIfChanged = harmonyStateType.GetMethod("SyncLightPatchStateIfChanged", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public)!;
            var syncAction = (Action)Delegate.CreateDelegate(typeof(Action), syncIfChanged);

            MethodInfo getLightVec4f = worldMapType.GetMethod("GetLightRGBSVec4f", new[] { typeof(int), typeof(int), typeof(int) })!;
            MethodInfo fillLightVec4f = worldMapType.GetMethod("OptimumFillLightRGBSVec4f", new[] { typeof(int), typeof(int), typeof(int), typeof(Vec4f) })!;
            MethodInfo loadLightHsv = worldMapType.GetMethod("LoadLightHSVLevels", new[] { typeof(int), typeof(int), typeof(int) })!;
            MethodInfo accessorGetLightXyz = accessorBaseType.GetMethod("GetLightRGBs", new[] { typeof(int), typeof(int), typeof(int) })!;
            MethodInfo accessorGetLightPos = accessorBaseType.GetMethod("GetLightRGBs", new[] { typeof(BlockPos) })!;

            object worldMap = RuntimeHelpers.GetUninitializedObject(clientWorldMapType);
            float[] sunLevels = new float[32];
            float[] blockLevels = new float[32];
            for (int i = 0; i < 32; i++)
            {
                sunLevels[i] = i / 31f;
                blockLevels[i] = i / 31f;
            }
            worldMapType.GetField("SunLightLevels")!.SetValue(worldMap, sunLevels);
            worldMapType.GetField("BlockLightLevels")!.SetValue(worldMap, blockLevels);
            worldMapType.GetField("hueLevels")!.SetValue(worldMap, new byte[64]);
            worldMapType.GetField("satLevels")!.SetValue(worldMap, new byte[8]);
            worldMapType.GetField("SunBrightness")!.SetValue(worldMap, 31);
            clientWorldMapType.GetField("mapsize", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(worldMap, new Vec3i(64, 64, 64));
            clientWorldMapType.GetField("ClientChunkSize", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(worldMap, 32);
            FieldInfo chunksLockField = clientWorldMapType.GetField("chunksLock", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
            chunksLockField.SetValue(worldMap, Activator.CreateInstance(chunksLockField.FieldType));
            FieldInfo chunksField = clientWorldMapType.GetField("chunks", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
            chunksField.SetValue(worldMap, Activator.CreateInstance(chunksField.FieldType));

            IBlockAccessor relaxedAccessor = (IBlockAccessor)Activator.CreateInstance(accessorRelaxedType, worldMap, null, false, false)!;
            var fillDelegate = (Action<int, int, int, Vec4f>)Delegate.CreateDelegate(typeof(Action<int, int, int, Vec4f>), worldMap, fillLightVec4f);
            OptimumApiBridge.RegisterLightRgbsFill(relaxedAccessor, fillDelegate);

            Type harmonyType = harmonyAssembly!.GetType("HarmonyLib.Harmony", throwOnError: true)!;
            Type harmonyMethodType = harmonyAssembly.GetType("HarmonyLib.HarmonyMethod", throwOnError: true)!;
            string harmonyIdA = $"optimum.test.worldmap.884.a.{Guid.NewGuid():N}";
            string harmonyIdB = $"optimum.test.worldmap.884.b.{Guid.NewGuid():N}";
            object harmonyA = Activator.CreateInstance(harmonyType, harmonyIdA)!;
            object harmonyB = Activator.CreateInstance(harmonyType, harmonyIdB)!;
            MethodInfo patchMethod = harmonyType.GetMethod("Patch", new[]
            {
                typeof(MethodBase), harmonyMethodType, harmonyMethodType, harmonyMethodType, harmonyMethodType
            })!;
            MethodInfo unpatchAllMethod = harmonyType.GetMethod("UnpatchAll", new[] { typeof(string) })!;

            var into = new Vec4f();
            Vec4f? posInto = null;
            var blockPos = new BlockPos(4, 8, 12);

            try
            {
                // 1. Unpatched baseline + 0 B/call steady-state SyncLightPatchStateIfChanged
                refreshState.Invoke(null, null);
                Assert.Equal(0, (int)lightMaskProp.GetValue(null)!);
                Assert.False((bool)hasLightPatchesProp.GetValue(null)!);
                fillLightVec4f.Invoke(worldMap, new object[] { 4, 8, 12, into });
                Assert.Equal(1.0f, into.A);
                // Guard against null into parameter on public OptimumFillLightRGBSVec4f
                fillLightVec4f.Invoke(worldMap, new object?[] { 4, 8, 12, null });

                syncAction();
                long allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 64; i++) syncAction();
                Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);

                // 2. Postfix on WorldMap.GetLightRGBSVec4f (matches SheyderMod RenderLightPatch)
                harmonyWorldMapLightPostfixCalls = 0;
                object wmPostfix = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonyWorldMapGetLightPostfix), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                patchMethod.Invoke(harmonyA, new object?[] { getLightVec4f, null, wmPostfix, null, null });
                refreshState.Invoke(null, null);

                Assert.Equal(1, (int)lightMaskProp.GetValue(null)!);
                Assert.True((bool)hasLightPatchesProp.GetValue(null)!);
                fillLightVec4f.Invoke(worldMap, new object[] { 4, 8, 12, into });
                Assert.Equal(0.25f, into.A);
                OptimumApiBridge.GetLightRGBs(relaxedAccessor, 4, 8, 12, into);
                Assert.Equal(0.25f, into.A);
                OptimumApiBridge.GetLightRGBs(relaxedAccessor, blockPos, ref posInto);
                Assert.Equal(0.25f, posInto!.A);
                Assert.Equal(3, harmonyWorldMapLightPostfixCalls);

                // Patched steady-state SyncLightPatchStateIfChanged allocates 0 B/call (no JSON deserialization)
                syncAction();
                allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 64; i++) syncAction();
                Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
                unpatchAllMethod.Invoke(harmonyA, new object?[] { harmonyIdA });

                // 3. Prefix returning false (value and null-return safety) on WorldMap.GetLightRGBSVec4f
                harmonyWorldMapLightPrefixCalls = 0;
                object wmPrefix = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonyWorldMapGetLightPrefix), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                patchMethod.Invoke(harmonyA, new object?[] { getLightVec4f, wmPrefix, null, null, null });
                refreshState.Invoke(null, null);

                fillLightVec4f.Invoke(worldMap, new object[] { 4, 8, 12, into });
                Assert.Equal(new[] { 0.125f, 0.25f, 0.375f, 0.5f }, new[] { into.R, into.G, into.B, into.A });
                OptimumApiBridge.GetLightRGBs(relaxedAccessor, 4, 8, 12, into);
                Assert.Equal(0.5f, into.A);
                Assert.Equal(2, harmonyWorldMapLightPrefixCalls);
                unpatchAllMethod.Invoke(harmonyA, new object?[] { harmonyIdA });

                object wmNullPrefix = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonyWorldMapGetLightNullPrefix), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                patchMethod.Invoke(harmonyA, new object?[] { getLightVec4f, wmNullPrefix, null, null, null });
                refreshState.Invoke(null, null);
                into.Set(0.9f, 0.8f, 0.7f, 0.6f);
                fillLightVec4f.Invoke(worldMap, new object[] { 4, 8, 12, into });
                Assert.Equal(new[] { 0f, 0f, 0f, 0f }, new[] { into.R, into.G, into.B, into.A });
                Assert.Null(OptimumApiBridge.GetLightRGBs(relaxedAccessor, 4, 8, 12, into));
                unpatchAllMethod.Invoke(harmonyA, new object?[] { harmonyIdA });

                // 4. Transpiler + Finalizer on WorldMap.GetLightRGBSVec4f see vanilla IL and execute through Fill
                harmonyWorldMapTranspilerMatchedLoadHsv = 0;
                harmonyWorldMapTranspilerMatchedHsvToRgb = 0;
                harmonyWorldMapLightFinalizerCalls = 0;
                Type codeInstructionType = harmonyAssembly.GetType("HarmonyLib.CodeInstruction", throwOnError: true)!;
                MethodInfo transpilerMethod = typeof(FlightHitchAndLightingHotpathTests)
                    .GetMethod(nameof(HarmonyWorldMapGetLightTranspilerProbe), BindingFlags.Static | BindingFlags.NonPublic)!
                    .MakeGenericMethod(codeInstructionType);
                object wmTranspiler = Activator.CreateInstance(harmonyMethodType, transpilerMethod)!;
                object wmFinalizer = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonyWorldMapGetLightFinalizer), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                patchMethod.Invoke(harmonyA, new object?[] { getLightVec4f, null, null, wmTranspiler, wmFinalizer });
                refreshState.Invoke(null, null);

                Assert.True(harmonyWorldMapTranspilerMatchedLoadHsv >= 1);
                Assert.True(harmonyWorldMapTranspilerMatchedHsvToRgb >= 1);
                Assert.Equal(1, (int)lightMaskProp.GetValue(null)!);
                fillLightVec4f.Invoke(worldMap, new object[] { 4, 8, 12, into });
                Assert.Equal(1.0f, into.A);
                Assert.Equal(1, harmonyWorldMapLightFinalizerCalls);
                unpatchAllMethod.Invoke(harmonyA, new object?[] { harmonyIdA });

                // 5. Multi-mod combined Bit 0 + Bit 1 and partial unpatch (keeps Bit 0 active when Bit 1 unpatches)
                harmonyWorldMapLightPostfixCalls = 0;
                harmonyAccessorXyzPostfixCalls = 0;
                harmonyAccessorPosPostfixCalls = 0;
                object accXyzPostfix = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonyAccessorXyzPostfix), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                object accPosPostfix = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonyAccessorPosPostfix), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                patchMethod.Invoke(harmonyA, new object?[] { getLightVec4f, null, wmPostfix, null, null });
                patchMethod.Invoke(harmonyB, new object?[] { accessorGetLightXyz, null, accXyzPostfix, null, null });
                patchMethod.Invoke(harmonyB, new object?[] { accessorGetLightPos, null, accPosPostfix, null, null });
                refreshState.Invoke(null, null);

                Assert.Equal(3, (int)lightMaskProp.GetValue(null)!);
                OptimumApiBridge.GetLightRGBs(relaxedAccessor, 4, 8, 12, into);
                Assert.Equal(0.375f, into.A);
                Assert.Equal(1, harmonyAccessorXyzPostfixCalls);
                Assert.Equal(1, harmonyWorldMapLightPostfixCalls);
                OptimumApiBridge.GetLightRGBs(relaxedAccessor, blockPos, ref posInto);
                Assert.Equal(0.125f, posInto!.A);
                Assert.Equal(1, harmonyAccessorPosPostfixCalls);
                Assert.Equal(2, harmonyWorldMapLightPostfixCalls);

                // Partial unpatch: removing accessor mod clears Bit 1 while keeping WorldMap mod (Bit 0) active
                unpatchAllMethod.Invoke(harmonyB, new object?[] { harmonyIdB });
                syncAction();
                Assert.Equal(1, (int)lightMaskProp.GetValue(null)!);
                OptimumApiBridge.GetLightRGBs(relaxedAccessor, 4, 8, 12, into);
                Assert.Equal(0.25f, into.A);
                Assert.Equal(3, harmonyWorldMapLightPostfixCalls);
                Assert.Equal(1, harmonyAccessorXyzPostfixCalls);
                unpatchAllMethod.Invoke(harmonyA, new object?[] { harmonyIdA });

                // 6. Postfix on WorldMap.LoadLightHSVLevels sets bit 2 (gates entity batching) while keeping fill direct
                harmonyLoadLightHsvPostfixCalls = 0;
                object loadHsvPostfix = Activator.CreateInstance(harmonyMethodType,
                    typeof(FlightHitchAndLightingHotpathTests).GetMethod(nameof(HarmonyLoadLightHsvPostfix), BindingFlags.Static | BindingFlags.NonPublic)!)!;
                patchMethod.Invoke(harmonyA, new object?[] { loadLightHsv, null, loadHsvPostfix, null, null });
                refreshState.Invoke(null, null);

                Assert.Equal(4, (int)lightMaskProp.GetValue(null)!);
                Assert.True((bool)hasLightPatchesProp.GetValue(null)!);
                fillLightVec4f.Invoke(worldMap, new object[] { 4, 8, 12, into });
                Assert.Equal(16 / 31f, into.A, 5);
                Assert.Equal(1, harmonyLoadLightHsvPostfixCalls);
                unpatchAllMethod.Invoke(harmonyA, new object?[] { harmonyIdA });
                syncAction();
                Assert.Equal(0, (int)lightMaskProp.GetValue(null)!);

                // 7. Lazy 0Harmony load (harmonySeen == 0 -> OnAssemblyLoad -> SyncLightPatchStateIfChanged) + post-unpatch 0 B/call
                harmonySeenField.SetValue(null, 0);
                harmonyHookedField.SetValue(null, 1);
                harmonyWorldMapLightPostfixCalls = 0;
                patchMethod.Invoke(harmonyA, new object?[] { getLightVec4f, null, wmPostfix, null, null });
                onAssemblyLoad.Invoke(null, new object?[] { null, new AssemblyLoadEventArgs(harmonyAssembly) });
                syncAction();
                Assert.Equal(1, (int)lightMaskProp.GetValue(null)!);
                OptimumApiBridge.GetLightRGBs(relaxedAccessor, 4, 8, 12, into);
                Assert.Equal(0.25f, into.A);
                Assert.Equal(1, harmonyWorldMapLightPostfixCalls);

                unpatchAllMethod.Invoke(harmonyA, new object?[] { harmonyIdA });
                syncAction();
                Assert.Equal(0, (int)lightMaskProp.GetValue(null)!);
                Assert.False((bool)hasLightPatchesProp.GetValue(null)!);
                OptimumApiBridge.GetLightRGBs(relaxedAccessor, 4, 8, 12, into);
                Assert.Equal(1.0f, into.A);
                Assert.Equal(1, harmonyWorldMapLightPostfixCalls);

                // Post-UnpatchAll steady-state SyncLightPatchStateIfChanged allocates 0 B/call even though HarmonySharedState retains empty byte[]
                syncAction();
                allocBefore = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 64; i++) syncAction();
                Assert.Equal(0, GC.GetAllocatedBytesForCurrentThread() - allocBefore);
            }
            finally
            {
                unpatchAllMethod.Invoke(harmonyA, new object?[] { harmonyIdA });
                unpatchAllMethod.Invoke(harmonyB, new object?[] { harmonyIdB });
                refreshState.Invoke(null, null);
                OptimumApiBridge.SetLightRgbsHarmonyPatched(false);
            }
        }
        finally
        {
            TryDeleteTempAssembly(tempPatchedPath);
        }
    }
}
