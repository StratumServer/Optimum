#nullable enable
using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// Canary tests pinning the Optimum-side engine seams that Komet 3.2+ explicitly hooks
/// (Vulkan Skia-GUI Cairo texture readback and terrain pool birth tracking). Keeping these
/// signatures stable prevents accidental breakage of Komet coexistence across Optimum releases.
/// </summary>
public sealed class KometSeamCanaryTests
{
    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VintageStory.slnx")))
        {
            dir = dir.Parent;
        }
        Assert.NotNull(dir);
        return dir!.FullName;
    }

#if !NO_DONOR
    [Fact]
    public void ShippedPatchedDll_PreservesKometVulkanCairoReadbackAndPoolBirthSeams()
    {
        string root = RepoRoot();
        string? compiledLibPath = new[] { "Release", "Debug" }
            .Select(cfg => Path.Combine(root, "build/VintagestoryLib/bin", cfg, "net10.0/VintagestoryLib.dll"))
            .FirstOrDefault(File.Exists);
        Assert.True(compiledLibPath != null && File.Exists(compiledLibPath), "Missing compiled VintagestoryLib.dll");

        string? vanillaLibPath = new[]
        {
            Path.Combine(root, ".vanilla/linux-x64/vintagestory/VintagestoryLib.vanilla.dll"),
            Path.Combine(root, ".vanilla/win-x64/vintagestory/VintagestoryLib.vanilla.dll"),
            Path.Combine(root, ".vanilla/osx-x64/vintagestory/VintagestoryLib.vanilla.dll"),
            Path.Combine(root, ".vanilla/linux-x64/vintagestory/VintagestoryLib.dll"),
            Path.Combine(root, ".vanilla/win-x64/vintagestory/VintagestoryLib.dll"),
        }.FirstOrDefault(File.Exists);
        if (vanillaLibPath == null)
        {
            return;
        }

        string tempPatchedPath = Path.Combine(Path.GetTempPath(), $"optimum-komet-seams-{Guid.NewGuid():N}.dll");
        try
        {
            int exitCode = Optimum.Patcher.Program.Run(new[] { vanillaLibPath, compiledLibPath!, tempPatchedPath });
            Assert.Equal(0, exitCode);
            Assert.True(File.Exists(tempPatchedPath));

            using var module = ModuleDefinition.ReadModule(tempPatchedPath);

            TypeDefinition platformType = module.Types.First(t => t.FullName == "Vintagestory.Client.NoObf.ClientPlatformWindows");
            TypeDefinition poolType = module.Types.First(t => t.FullName == "Vintagestory.Client.NoObf.MeshDataPool");
            TypeDefinition managerType = module.Types.First(t => t.FullName == "Vintagestory.Client.NoObf.MeshDataPoolManager");

            // 1. Komet 3.2.0 Vulkan Skia-GUI readback seam: unique LoadCairoTexture & LoadOrUpdateCairoTexture
            MethodDefinition loadCairo = Assert.Single(platformType.Methods.Where(m => m.Name == "LoadCairoTexture"));
            Assert.Equal("System.Int32", loadCairo.ReturnType.FullName);

            MethodDefinition loadOrUpdateCairo = Assert.Single(platformType.Methods.Where(m => m.Name == "LoadOrUpdateCairoTexture"));
            Assert.Contains(loadOrUpdateCairo.Parameters, p => p.Name == "intoTexture" && p.ParameterType.IsByReference);

            // 2. Komet 3.2.0 Vulkan terrain pool birth seam: AllocateNewPool, AllocateEmptyMesh, AllocateEmptySSBOMesh, AddModel(4)
            MethodDefinition allocatePool = Assert.Single(poolType.Methods.Where(m => m.Name == "AllocateNewPool"));
            Assert.True(allocatePool.HasBody);

            MethodDefinition allocateEmptyMesh = Assert.Single(platformType.Methods.Where(m => m.Name == "AllocateEmptyMesh"));
            Assert.True(allocateEmptyMesh.HasBody);

            MethodDefinition allocateEmptySsbo = Assert.Single(platformType.Methods.Where(m => m.Name == "AllocateEmptySSBOMesh"));
            Assert.True(allocateEmptySsbo.HasBody);

            MethodDefinition addModel = Assert.Single(managerType.Methods.Where(m => m.Name == "AddModel" && m.Parameters.Count == 4));
            Assert.True(addModel.HasBody);
        }
        finally
        {
            if (File.Exists(tempPatchedPath))
            {
                try { File.Delete(tempPatchedPath); } catch { }
            }
        }
    }
#endif
}
