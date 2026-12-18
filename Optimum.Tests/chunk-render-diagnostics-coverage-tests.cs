using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Optimum.Patcher;
using Vintagestory.API.Config;
using Xunit;

namespace Optimum.Tests;

[Collection("OptimumConfig")]
public class ChunkRenderDiagnosticsCoverageTests
{
    [Fact]
    public void MeshPoolRecordsEveryMultiDrawSubmission()
    {
        string source = Read("VintagestoryApi/Client/MeshPool/MeshDataPool.cs");

        Assert.Contains("RecordChunkDrawCall(indicesGroupsCount)", source);
        Assert.Contains("render.RenderMesh(modelRef, indicesStartsByte, indicesSizes, indicesGroupsCount)", source);
    }

    [Fact]
    public void PoolManagerRecordsCullingAndVisiblePoolCounts()
    {
        string source = Read("VintagestoryApi/Client/MeshPool/MeshDataPoolManager.cs");

        Assert.Contains("int poolsRendered = 0;", source);
        Assert.Contains("Stopwatch.GetTimestamp()", source);
        Assert.Contains("RecordChunkFrustumCullTicks", source);
        Assert.Contains("int poolsCulled = 0;", source);
        Assert.Contains("poolsCulled++", source);
        Assert.Contains("RecordChunkRenderPass(poolsRendered, poolsCulled)", source);
        Assert.Equal(2, Count(source, "poolsRendered++"));
    }

    [Fact]
    public void MasterPoolAnchorsRenderCountersToClientFrames()
    {
        string source = Read("VintagestoryApi/Client/MeshPool/MeshDataPoolMasterManager.cs");

        Assert.Contains("RecordChunkRenderFrame()", source);
    }

    [Fact]
    public void ClientPlatformWindowsDoesNotDuplicateRecordChunkRenderFrame()
    {
        string patch = Read("patches/VintagestoryLib/Vintagestory.Client.NoObf/ClientPlatformWindows.cs.patch");
        string donor = Read("build/VintagestoryLib/Vintagestory.Client.NoObf/ClientPlatformWindows.cs");

        Assert.DoesNotContain("RecordChunkRenderFrame", patch);
        Assert.DoesNotContain("RecordChunkRenderFrame", donor);
    }

    [Fact]
    public void RenderSummaryUsesFrameAnchoredCounters()
    {
        string source = Read("sources/VintagestoryApi/Config/OptimumConfig.cs");

        Assert.Contains("RecordChunkRenderFrame", source);
        Assert.Contains("ResetChunkRenderFrame", source);
        Assert.Contains("ChunkRenderWindowSize = 120", source);
        Assert.Contains("windowFrames=", source);
        Assert.Contains("windowPoolsCulled/frame=", source);
        Assert.Contains("drawCalls/frame=", source);
        Assert.Contains("poolsRendered/frame=", source);
        Assert.Contains("visibleGroups/frame=", source);
        Assert.Contains("frustumCullMs/frame=", source);
    }

    [Fact]
    public void RenderDiagnosticsKeepsABoundedWindow()
    {
        OptimumDiagnostics.ResetChunkRender();
        try
        {
            OptimumDiagnostics.RecordChunkRenderFrame();

            for (int i = 0; i < 125; i++)
            {
                OptimumDiagnostics.RecordChunkDrawCall(1);
                OptimumDiagnostics.RecordChunkRenderPass(1, 1);
                OptimumDiagnostics.RecordChunkFrustumCullTicks(1);
                OptimumDiagnostics.RecordChunkRenderFrame();
            }

            string summary = OptimumDiagnostics.GetChunkRenderSummary();
            Assert.Contains("windowFrames=120", summary);
            double expectedCulled = 1.0;
            Assert.Contains($"windowPoolsCulled/frame={expectedCulled:0.0}", summary);
        }
        finally
        {
            OptimumDiagnostics.ResetChunkRender();
        }
    }

    [Fact]
    public void SingleBoundaryPerFramePreservesExactRollingWindowAverages()
    {
        OptimumDiagnostics.ResetChunkRender();
        OptimumDiagnostics.ResetChunkUpload();
        try
        {
            // Initial OnFrame anchors the window baseline before frame 1 renders.
            OptimumDiagnostics.RecordChunkRenderFrame();

            for (int i = 0; i < 120; i++)
            {
                for (int draw = 0; draw < 40; draw++)
                {
                    OptimumDiagnostics.RecordChunkDrawCall(8);
                }
                OptimumDiagnostics.RecordChunkRenderPass(40, 10);
                OptimumDiagnostics.RecordChunkUpload(4096, 100);
                OptimumDiagnostics.RecordChunkRenderFrame();
            }

            string renderSummary = OptimumDiagnostics.GetChunkRenderSummary();
            Assert.Contains("frames=121", renderSummary);
            Assert.Contains("windowFrames=120", renderSummary);
            Assert.Contains($"windowDrawCalls/frame={40.0:0.0}", renderSummary);
            Assert.Contains($"windowPoolsRendered/frame={40.0:0.0}", renderSummary);
            Assert.Contains($"windowPoolsCulled/frame={10.0:0.0}", renderSummary);
            Assert.Contains($"windowVisibleGroups/frame={320.0:0.0}", renderSummary);

            string uploadSummary = OptimumDiagnostics.GetChunkUploadSummary();
            Assert.Contains("frames=121", uploadSummary);
            Assert.Contains($"calls/frame={120.0 / 121.0:0.0}", uploadSummary);
        }
        finally
        {
            OptimumDiagnostics.ResetChunkUpload();
            OptimumDiagnostics.ResetChunkRender();
        }
    }

    [Fact]
    public void LivePatchedAssemblies_CallRecordChunkRenderFrameOnlyFromMasterPoolOnFrame()
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string buildLibDir = Path.GetDirectoryName(PatchReader.FindRepositoryFile("build/VintagestoryLib/VintagestoryLib.csproj"))!;
        string otherConfig = string.Equals(configuration, "Release", StringComparison.OrdinalIgnoreCase) ? "Debug" : "Release";
        string? donorLib = new[] { configuration, otherConfig }
            .Select(cfg => Path.GetFullPath(Path.Combine(buildLibDir, "bin", cfg, "net10.0", "VintagestoryLib.dll")))
            .FirstOrDefault(File.Exists);
        Assert.True(donorLib != null, "Missing compiled donor VintagestoryLib.dll in Release or Debug output.");

        string[] rids = ["win-x64", "linux-x64", "linux-arm64", "osx-arm64", "osx-x64"];

        string? vanillaLib = rids
            .SelectMany(rid => new[]
            {
                $".vanilla/{rid}/vintagestory/VintagestoryLib.vanilla.dll",
                $".vanilla/{rid}/vintagestory/VintagestoryLib.dll",
            })
            .Select(TryFindRepositoryFile)
            .FirstOrDefault(path => path != null && File.Exists(path));
        Assert.True(vanillaLib != null, "Missing vanilla baseline VintagestoryLib DLL across known .vanilla RIDs.");

        string? vanillaApiPath = rids
            .Select(rid => $".vanilla/{rid}/runtime-donors/VintagestoryAPI.dll")
            .Concat(rids.Select(rid => $".vanilla/{rid}/vintagestory/VintagestoryAPI.vanilla.dll"))
            .Concat(rids.Select(rid => $".vanilla/{rid}/vintagestory/VintagestoryAPI.dll"))
            .Select(TryFindRepositoryFile)
            .FirstOrDefault(path => path != null && File.Exists(path));
        Assert.True(vanillaApiPath != null, "Missing vanilla baseline VintagestoryAPI DLL across known .vanilla RIDs.");

        string contractsPath = PatchReader.FindRepositoryFile($"bin/{configuration}/net10.0/Optimum.Api.Contracts.dll");

        string tempDir = Path.Combine(AppContext.BaseDirectory, "chunk-render-frame-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string patchedLibPath = Path.Combine(tempDir, "VintagestoryLib-patched.dll");
        string patchedApiPath = Path.Combine(tempDir, "VintagestoryAPI-patched.dll");
        try
        {
            Assert.Equal(0, Optimum.Patcher.Program.Run(new[] { vanillaLib!, donorLib!, patchedLibPath }));
            Assert.True(ApiPatcher.Patch(vanillaApiPath!, contractsPath, patchedApiPath));

            using var patchedLib = AssemblyDefinition.ReadAssembly(patchedLibPath);
            var libCallSites = FindRecordChunkRenderFrameCallSites(patchedLib.MainModule);
            Assert.Empty(libCallSites);

            using var contracts = AssemblyDefinition.ReadAssembly(contractsPath);
            var contractCallSites = FindRecordChunkRenderFrameCallSites(contracts.MainModule)
                .Where(caller => !string.Equals(caller.DeclaringType.FullName, "Vintagestory.API.Config.OptimumDiagnostics", StringComparison.Ordinal))
                .ToList();
            Assert.Empty(contractCallSites);

            using var patchedApi = AssemblyDefinition.ReadAssembly(patchedApiPath);
            var apiCallSites = FindRecordChunkRenderFrameCallSites(patchedApi.MainModule);
            var soleCaller = Assert.Single(apiCallSites);
            Assert.Equal("Vintagestory.API.Client.MeshDataPoolMasterManager", soleCaller.DeclaringType.FullName);
            Assert.Equal("OnFrame", soleCaller.Name);
            Assert.Equal(3, soleCaller.Parameters.Count);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static List<MethodDefinition> FindRecordChunkRenderFrameCallSites(ModuleDefinition module)
    {
        var callers = new List<MethodDefinition>();
        foreach (var type in EnumerateAllTypes(module.Types))
        {
            foreach (var method in type.Methods)
            {
                if (!method.HasBody)
                {
                    continue;
                }

                foreach (var ins in method.Body.Instructions)
                {
                    if ((ins.OpCode == OpCodes.Call || ins.OpCode == OpCodes.Callvirt) &&
                        ins.Operand is MethodReference callee &&
                        string.Equals(callee.DeclaringType?.FullName, "Vintagestory.API.Config.OptimumDiagnostics", StringComparison.Ordinal) &&
                        string.Equals(callee.Name, nameof(OptimumDiagnostics.RecordChunkRenderFrame), StringComparison.Ordinal))
                    {
                        callers.Add(method);
                    }
                }
            }
        }
        return callers;
    }

    private static IEnumerable<TypeDefinition> EnumerateAllTypes(IEnumerable<TypeDefinition> roots)
    {
        foreach (var type in roots)
        {
            yield return type;
            if (type.HasNestedTypes)
            {
                foreach (var nested in EnumerateAllTypes(type.NestedTypes))
                {
                    yield return nested;
                }
            }
        }
    }

    private static string? TryFindRepositoryFile(string relativePath)
    {
        try
        {
            return PatchReader.FindRepositoryFile(relativePath);
        }
        catch (FileNotFoundException)
        {
            return null;
        }
    }

    private static int Count(string source, string value)
    {
        return (source.Length - source.Replace(value, string.Empty, StringComparison.Ordinal).Length) / value.Length;
    }

    private static string Read(string relativePath)
    {
        DirectoryInfo? directory = new(AppContext.BaseDirectory);

        while (directory != null)
        {
            string candidate = Path.Combine(directory.FullName, relativePath);
            if (File.Exists(candidate))
            {
                return File.ReadAllText(candidate);
            }

            directory = directory.Parent;
        }

        throw new FileNotFoundException($"Could not find {relativePath} from {AppContext.BaseDirectory}.");
    }
}
