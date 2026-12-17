using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Xunit;

namespace Optimum.Tests;

[Collection("OptimumConfig")]
public sealed class MeshProfileMidChunkTests
{
    private const string ChunkTesselatorPatch = "patches/VintagestoryLib/Vintagestory.Client.NoObf/ChunkTesselator.cs.patch";

    [Fact]
    public void ChunkTesselatorPatchSnapshotsMeshProfileEnabledOncePerChunk()
    {
        string patch = PatchReader.ReadPatch(ChunkTesselatorPatch);

        Assert.Contains("private bool optimumMeshProfileActive;", patch);
        Assert.Contains("bool __mpActive = OptimumDiagnostics.MeshProfileEnabled;", patch);
        Assert.Contains("optimumMeshProfileActive = __mpActive;", patch);
        Assert.Contains("optimumMeshProfileActive = false;", patch);
        Assert.Contains("bool __clActive = optimumMeshProfileActive;", patch);
        Assert.Contains("if (__mpActive)", patch);
        Assert.Contains("if (__clActive)", patch);
        Assert.Contains("OptimumDiagnostics.RecordMeshFinalize(__mpFinTicks, __mpFinAlloc, __mpParts, __mpTessTicks + __mpFinTicks)", patch);
        Assert.DoesNotContain("if (OptimumDiagnostics.MeshProfileEnabled)", patch);
        Assert.DoesNotContain("OptimumDiagnostics.MeshProfileEnabled ? System.Diagnostics.Stopwatch.GetTimestamp()", patch);
        Assert.DoesNotContain("OptimumDiagnostics.MeshProfileEnabled ? System.GC.GetAllocatedBytesForCurrentThread()", patch);
    }

    [Fact]
    public void PatchedChunkTesselatorIlReadsMeshProfileEnabledOncePerMethodBeforeTimestamps()
    {
        string patchedPath = BuildLivePatchedVintagestoryLib(out string tempPatchedPath);
        try
        {
            using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(patchedPath);
            TypeDefinition tesselator = assembly.MainModule.GetType("Vintagestory.Client.NoObf.ChunkTesselator")!;
            Assert.NotNull(tesselator);

            // 1. NowProcessChunk(5): must read OptimumDiagnostics.MeshProfileEnabled exactly once,
            // strictly before any Stopwatch.GetTimestamp, GC.GetAllocatedBytesForCurrentThread,
            // RecordMeshTess, or RecordMeshFinalize call, store it into optimumMeshProfileActive
            // before calling populateTesselatedChunkPart, and clear optimumMeshProfileActive to false
            // inside a Finally exception handler covering the populateTesselatedChunkPart calls.
            MethodDefinition nowProcess = tesselator.Methods.Single(
                m => m.Name == "NowProcessChunk" && m.Parameters.Count == 5);
            int flagReadIndex = AssertSingleMeshProfileReadBeforeCalls(
                nowProcess,
                "GetTimestamp",
                "GetAllocatedBytesForCurrentThread",
                "RecordMeshTess",
                "RecordMeshFinalize");

            var nowInstrs = nowProcess.Body.Instructions;
            int[] populateCalls = nowInstrs
                .Select((ins, idx) => (ins, idx))
                .Where(pair => pair.ins.Operand is MethodReference mr
                    && (mr.Name == "populateTesselatedChunkPart" || mr.Name == "populateOptimumChiselTesselatedChunkPart"))
                .Select(pair => pair.idx)
                .ToArray();
            Assert.NotEmpty(populateCalls);

            int firstPopulateCall = populateCalls.Min();
            int lastPopulateCall = populateCalls.Max();

            // Verify optimumMeshProfileActive is written after reading MeshProfileEnabled and before populate calls.
            Assert.Contains(nowInstrs.Select((ins, idx) => (ins, idx)), pair =>
                pair.idx > flagReadIndex
                && pair.idx < firstPopulateCall
                && pair.ins.OpCode.Code == Code.Stfld
                && pair.ins.Operand is FieldReference fr
                && fr.Name == "optimumMeshProfileActive");

            // Verify a Finally handler covers all populate calls and stores false (ldc.i4.0 + stfld).
            bool hasFinallyReset = false;
            foreach (ExceptionHandler eh in nowProcess.Body.ExceptionHandlers)
            {
                if (eh.HandlerType != ExceptionHandlerType.Finally)
                {
                    continue;
                }
                int tryStart = nowInstrs.IndexOf(eh.TryStart);
                int tryEnd = nowInstrs.IndexOf(eh.TryEnd);
                if (tryStart > firstPopulateCall || tryEnd <= lastPopulateCall)
                {
                    continue;
                }
                int handlerStart = nowInstrs.IndexOf(eh.HandlerStart);
                int handlerEnd = eh.HandlerEnd != null ? nowInstrs.IndexOf(eh.HandlerEnd) : nowInstrs.Count;
                for (int i = handlerStart + 1; i < handlerEnd; i++)
                {
                    if (nowInstrs[i].OpCode.Code == Code.Stfld
                        && nowInstrs[i].Operand is FieldReference fr
                        && fr.Name == "optimumMeshProfileActive"
                        && nowInstrs[i - 1].OpCode.Code == Code.Ldc_I4_0)
                    {
                        hasFinallyReset = true;
                        break;
                    }
                }
            }
            Assert.True(hasFinallyReset, "Expected a Finally handler covering populate*TesselatedChunkPart calls that resets optimumMeshProfileActive = false.");

            // 2. populateTesselatedChunkPart(2): twin defect — must not re-read MeshProfileEnabled
            // directly, and must instead read the per-chunk optimumMeshProfileActive snapshot field
            // once before GC.GetAllocatedBytesForCurrentThread and RecordMeshClone so ofWhichClone
            // stays strictly paired with the enclosing chunk's finalize measurement.
            Assert.Contains(tesselator.Fields, f => f.Name == "optimumMeshProfileActive" && f.FieldType.FullName == "System.Boolean");
            MethodDefinition populatePart = tesselator.Methods.Single(
                m => m.Name == "populateTesselatedChunkPart" && m.Parameters.Count == 2);
            Assert.DoesNotContain(populatePart.Body.Instructions, ins =>
                ins.Operand is FieldReference fr && fr.Name == "MeshProfileEnabled");
            int[] clFlagReads = populatePart.Body.Instructions
                .Select((ins, idx) => (ins, idx))
                .Where(pair => pair.ins.OpCode.Code == Code.Ldfld
                    && pair.ins.Operand is FieldReference fr
                    && fr.Name == "optimumMeshProfileActive")
                .Select(pair => pair.idx)
                .ToArray();
            Assert.Single(clFlagReads);
            foreach (string callName in new[] { "GetAllocatedBytesForCurrentThread", "RecordMeshClone" })
            {
                int[] callIndices = populatePart.Body.Instructions
                    .Select((ins, idx) => (ins, idx))
                    .Where(pair => (pair.ins.OpCode.Code == Code.Call || pair.ins.OpCode.Code == Code.Callvirt)
                        && pair.ins.Operand is MethodReference mr
                        && mr.Name == callName)
                    .Select(pair => pair.idx)
                    .ToArray();
                Assert.NotEmpty(callIndices);
                Assert.All(callIndices, callIdx => Assert.True(callIdx > clFlagReads[0]));
            }
        }
        finally
        {
            TryDeleteTempFile(tempPatchedPath);
        }
    }

    [Fact]
    public void PatchedPopulateTesselatedChunkPartRespectsPerChunkSnapshotAcrossMidChunkToggles()
    {
        string patchedPath = BuildLivePatchedVintagestoryLib(out string tempPatchedPath);
        string repoRoot = Path.GetDirectoryName(PatchReader.FindRepositoryFile("VintageStory.slnx"))!;
        bool previousEnabled = OptimumDiagnostics.MeshProfileEnabled;
        MeshDataRecycler previousRecycler = MeshData.Recycler;
        var worldStub = HighImpactBugFixRegressionTests.StubProxy<IClientWorldAccessor>.Create((method, _) =>
            method.Name == "get_ElapsedMilliseconds" ? 1000L : null);
        MeshData.Recycler = new MeshDataRecycler(worldStub);
        var loadContext = new PatchedClientLoadContext(repoRoot);
        try
        {
            Assembly patchedLib = loadContext.LoadFromAssemblyPath(patchedPath);
            Type tctType = patchedLib.GetType("Vintagestory.Client.NoObf.ChunkTesselator", throwOnError: true)!;
            Type partType = patchedLib.GetType("Vintagestory.Client.NoObf.TesselatedChunkPart", throwOnError: true)!;
            MethodInfo populateMethod = tctType.GetMethod(
                "populateTesselatedChunkPart",
                BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
            FieldInfo activeField = tctType.GetField(
                "optimumMeshProfileActive",
                BindingFlags.Instance | BindingFlags.NonPublic)!;

            FieldInfo cloneBytesField = typeof(OptimumDiagnostics).GetField("_meshCloneAllocBytes", BindingFlags.Static | BindingFlags.NonPublic)!;
            FieldInfo cloneLargeVertsField = typeof(OptimumDiagnostics).GetField("_meshCloneLargeVerts", BindingFlags.Static | BindingFlags.NonPublic)!;

            object tct = RuntimeHelpers.GetUninitializedObject(tctType);
            EnumChunkRenderPass[] passes = (EnumChunkRenderPass[])Enum.GetValues(typeof(EnumChunkRenderPass));
            tctType.GetField("passes", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(tct, passes);
            tctType.GetField("quantityAtlasses", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(tct, 1);
            tctType.GetField("ret", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(tct, Array.CreateInstance(partType, passes.Length));
            tctType.GetField("emptyParts", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(tct, Array.CreateInstance(partType, 0));

            // Case A: Mid-chunk false -> true toggle (or direct caller outside NowProcessChunk):
            // MeshProfileEnabled is true globally, but the chunk snapshot optimumMeshProfileActive is false.
            // populateTesselatedChunkPart must NOT call RecordMeshClone or subtract 0L.
            OptimumDiagnostics.ResetMeshProfile();
            OptimumDiagnostics.MeshProfileEnabled = true;
            activeField.SetValue(tct, false);

            object?[] argsA = { CreatePool(passes.Length), null };
            int vertsA = (int)populateMethod.Invoke(tct, argsA)!;
            Assert.Equal(4, vertsA);
            Assert.Equal(0L, (long)cloneBytesField.GetValue(null)!);
            Assert.Equal(0L, (long)cloneLargeVertsField.GetValue(null)!);

            // Case B: Mid-chunk true -> false toggle while chunk is active:
            // optimumMeshProfileActive is true, MeshProfileEnabled flipped false globally.
            // populateTesselatedChunkPart must still record exact cloned verts (4) and a bounded delta
            // strictly less than the current thread's lifetime allocations (never a 0L subtraction).
            OptimumDiagnostics.ResetMeshProfile();
            OptimumDiagnostics.MeshProfileEnabled = false;
            activeField.SetValue(tct, true);

            // Ensure thread lifetime allocation counter is non-trivial before measuring.
            _ = new byte[128 * 1024];
            long threadLifetimeBefore = GC.GetAllocatedBytesForCurrentThread();

            object?[] argsB = { CreatePool(passes.Length), null };
            int vertsB = (int)populateMethod.Invoke(tct, argsB)!;
            long recordedBytes = (long)cloneBytesField.GetValue(null)!;
            long recordedVerts = (long)cloneLargeVertsField.GetValue(null)!;

            Assert.Equal(4, vertsB);
            Assert.Equal(4L, recordedVerts);
            Assert.InRange(recordedBytes, 0L, threadLifetimeBefore - 1);
        }
        finally
        {
            OptimumDiagnostics.ResetMeshProfile();
            OptimumDiagnostics.MeshProfileEnabled = previousEnabled;
            MeshData.Recycler?.Dispose();
            MeshData.Recycler = previousRecycler;
            loadContext.Unload();
            TryDeleteTempFile(tempPatchedPath);
        }
    }

    [Fact]
    public void ResetMeshProfileClearsCountersAndLogCadence()
    {
        bool previousEnabled = OptimumDiagnostics.MeshProfileEnabled;
        try
        {
            OptimumDiagnostics.MeshProfileEnabled = true;
            OptimumDiagnostics.ResetMeshProfile();

            for (int i = 0; i < OptimumDiagnostics.MeshProfileLogEvery - 1; i++)
            {
                Assert.False(OptimumDiagnostics.RecordMeshFinalize(10, 64, 1, 20));
            }

            // Resetting must clear both accumulated counters and the log-interval counter
            // so the next single chunk does not trigger an early log on chunk 1.
            OptimumDiagnostics.ResetMeshProfile();
            Assert.Equal("Optimum mesh profile: no chunks tesselated", OptimumDiagnostics.GetMeshProfileSummary());
            Assert.False(OptimumDiagnostics.RecordMeshFinalize(10, 64, 1, 20));
        }
        finally
        {
            OptimumDiagnostics.ResetMeshProfile();
            OptimumDiagnostics.MeshProfileEnabled = previousEnabled;
        }
    }

    private static int AssertSingleMeshProfileReadBeforeCalls(MethodDefinition method, params string[] guardedCallNames)
    {
        var instructions = method.Body.Instructions;
        int[] flagReadIndices = instructions
            .Select((ins, idx) => (ins, idx))
            .Where(pair => pair.ins.OpCode.Code == Code.Ldsfld
                && pair.ins.Operand is FieldReference fr
                && fr.DeclaringType.Name == "OptimumDiagnostics"
                && fr.Name == "MeshProfileEnabled")
            .Select(pair => pair.idx)
            .ToArray();

        Assert.Single(flagReadIndices);
        int flagReadIndex = flagReadIndices[0];

        foreach (string callName in guardedCallNames)
        {
            int[] callIndices = instructions
                .Select((ins, idx) => (ins, idx))
                .Where(pair => (pair.ins.OpCode.Code == Code.Call || pair.ins.OpCode.Code == Code.Callvirt)
                    && pair.ins.Operand is MethodReference mr
                    && mr.Name == callName)
                .Select(pair => pair.idx)
                .ToArray();

            Assert.NotEmpty(callIndices);
            Assert.All(callIndices, callIdx => Assert.True(
                callIdx > flagReadIndex,
                $"{method.Name} called {callName} at instruction {callIdx} before capturing MeshProfileEnabled at {flagReadIndex}."));
        }

        return flagReadIndex;
    }

    private static MeshData[][][] CreatePool(int passCount)
    {
        var pool = new MeshData[4][][];
        for (int lod = 0; lod < 4; lod++)
        {
            pool[lod] = new MeshData[passCount][];
            for (int p = 0; p < passCount; p++)
            {
                var mesh = new MeshData(4, 6, withNormals: false, withUv: true, withRgba: true, withFlags: true);
                if (lod == 1 && p == (int)EnumChunkRenderPass.Opaque)
                {
                    mesh.AddVertex(0f, 0f, 0f, 0f, 0f, -1);
                    mesh.AddVertex(1f, 0f, 0f, 1f, 0f, -1);
                    mesh.AddVertex(1f, 1f, 0f, 1f, 1f, -1);
                    mesh.AddVertex(0f, 1f, 0f, 0f, 1f, -1);
                    mesh.AddIndex(0);
                    mesh.AddIndex(1);
                    mesh.AddIndex(2);
                    mesh.AddIndex(0);
                    mesh.AddIndex(2);
                    mesh.AddIndex(3);
                }
                pool[lod][p] = new[] { mesh };
            }
        }
        return pool;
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
            ".vanilla/linux-arm64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/linux-arm64/vintagestory/VintagestoryLib.dll",
            ".vanilla/osx-arm64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/osx-arm64/vintagestory/VintagestoryLib.dll",
            ".vanilla/osx-x64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/osx-x64/vintagestory/VintagestoryLib.dll",
        }
            .Select(relativePath => { try { return PatchReader.FindRepositoryFile(relativePath); } catch (FileNotFoundException) { return null; } })
            .FirstOrDefault(path => path != null && File.Exists(path));
        Assert.NotNull(vanillaLibPath);

        tempPatchedPath = Path.Combine(Path.GetTempPath(), $"optimum-meshprofile-894-{Guid.NewGuid():N}.dll");
        int exitCode = Optimum.Patcher.Program.Run(new[] { vanillaLibPath!, compiledLibPath!, tempPatchedPath });
        Assert.Equal(0, exitCode);
        return tempPatchedPath;
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class PatchedClientLoadContext : AssemblyLoadContext
    {
        private readonly string[] probeDirs;

        public PatchedClientLoadContext(string repoRoot)
            : base($"OptimumMeshProfile894-{Guid.NewGuid():N}", isCollectible: true)
        {
            probeDirs = new[]
            {
                Path.Combine(repoRoot, "bin", "Release", "net10.0"),
                Path.Combine(repoRoot, "bin", "Debug", "net10.0"),
                Path.Combine(repoRoot, ".vanilla", "linux-x64", "vintagestory"),
                Path.Combine(repoRoot, ".vanilla", "linux-x64", "vintagestory", "Lib"),
                Path.Combine(repoRoot, ".vanilla", "linux-arm64", "vintagestory"),
                Path.Combine(repoRoot, ".vanilla", "linux-arm64", "vintagestory", "Lib"),
                Path.Combine(repoRoot, ".vanilla", "win-x64", "vintagestory"),
                Path.Combine(repoRoot, ".vanilla", "win-x64", "vintagestory", "Lib"),
                Path.Combine(repoRoot, ".vanilla", "osx-arm64", "vintagestory"),
                Path.Combine(repoRoot, ".vanilla", "osx-arm64", "vintagestory", "Lib"),
                Path.Combine(repoRoot, ".vanilla", "osx-x64", "vintagestory"),
                Path.Combine(repoRoot, ".vanilla", "osx-x64", "vintagestory", "Lib"),
            };
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (assemblyName.Name == "VintagestoryAPI")
            {
                return typeof(MeshData).Assembly;
            }
            if (assemblyName.Name == "Optimum.Api.Contracts")
            {
                return typeof(OptimumConfig).Assembly;
            }

            foreach (string dir in probeDirs)
            {
                string candidate = Path.Combine(dir, assemblyName.Name + ".dll");
                if (File.Exists(candidate))
                {
                    return LoadFromAssemblyPath(candidate);
                }
            }
            return null;
        }
    }
}
