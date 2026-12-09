using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using Optimum.Patcher;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// ModPatcher's manifests (Members/Types/Interfaces) name donor members by
/// string. Nothing in the C# compiler catches a mismatch when the underlying
/// patch renames or drops a field/method the manifest still expects -
/// MemberInjector only finds out at runtime, on a real decompiled build, with
/// "Required donor member not found" (see mod-patcher.cs::coveredPages, which
/// went stale for two minor versions after being renamed to renderedPages in
/// patches/runtime/VSEssentials/.../ChunkMapLayer.cs.patch). These tests
/// cross-check every manifest entry against the actual runtime patches so
/// that drift fails `dotnet test`, not a user's from-source Windows build.
/// </summary>
public sealed class ModPatcherManifestConsistencyTests
{
    public static IEnumerable<object[]> Manifests =>
    [
        ["EssentialsManifest", "VSEssentials"],
        ["SurvivalManifest", "VSSurvivalMod"],
        ["CreativeManifest", "VSCreativeMod"],
    ];

    [Fact]
    public void SelectionBoxRayBoundsIsInjectedWithItsChangedRuntimeMethods()
    {
        const string typeName = "Vintagestory.GameContent.EntityBehaviorSelectionBoxes";
        var injectedTypes = GetManifestProperty<List<string>>("EssentialsManifest", "Types");
        var methods = GetManifestProperty<List<MethodTarget>>("EssentialsManifest", "Methods");

        Assert.Contains("Vintagestory.GameContent.SelectionBoxRayBounds", injectedTypes);
        Assert.Contains(methods, method => method.TypeFullName == typeName && method.MethodName == "setupWireframe" && method.ParamCount == 0);
        Assert.Contains(methods, method => method.TypeFullName == typeName && method.MethodName == "OnRenderFrame" && method.ParamCount == 2);
        Assert.Contains(methods, method => method.TypeFullName == typeName && method.MethodName == "Render" && method.ParamCount == 3);
        Assert.Contains(methods, method => method.TypeFullName == typeName && method.MethodName == "getHitIndex" && method.ParamCount == 1);
    }

    [Theory]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.BlockEntityAnvil", "OnTesselation", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.BlockEntityBucket", "OnTesselation", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.BELantern", "OnTesselation", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.BlockEntityGenericTypedContainer", "OnTesselation", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.BEBehaviorShapeFromAttributes", "createMesh", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.BEBehaviorClutterBookshelf", "createMesh", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.AnvilPartRenderer", "OnRenderFrame", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.AnvilWorkItemRenderer", "OnRenderFrame", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.FirepitContentsRenderer", "OnRenderFrame", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.ForgeContentsRenderer", "OnRenderFrame", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.GroundStorageRenderer", "OnRenderFrame", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.IngotMoldRenderer", "OnRenderFrame", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.ToolMoldRenderer", "OnRenderFrame", 2)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.BlockShapeFromAttributes", "OnUnloaded", 1)]
    [InlineData("EssentialsManifest", "Vintagestory.GameContent.EntityItemRenderer", "DoRender3DOpaque", 2)]
    [InlineData("EssentialsManifest", "Vintagestory.GameContent.EntityShapeRenderer", "RenderItem", 5)]
    public void RotatedMeshAndGlowFixesAreTransplanted(string manifest, string typeName, string methodName, int paramCount)
    {
        var methods = GetManifestProperty<List<MethodTarget>>(manifest, "Methods");

        Assert.Contains(methods, method => method.TypeFullName == typeName && method.MethodName == methodName && method.ParamCount == paramCount);
    }

    [Theory]
    [InlineData("Vintagestory.GameContent.BlockEntityAnvil", "optimumRotatedMesh")]
    [InlineData("Vintagestory.GameContent.BlockEntityBucket", "optimumRotatedMesh")]
    [InlineData("Vintagestory.GameContent.BELantern", "optimumRotatedMesh")]
    [InlineData("Vintagestory.GameContent.BlockEntityGenericTypedContainer", "optimumRotatedMesh")]
    [InlineData("Vintagestory.GameContent.BlockShapeFromAttributes", "optimumRotatedMeshes")]
    public void RotatedMeshCacheFieldsAreInjected(string typeName, string field)
    {
        var members = GetManifestProperty<Dictionary<string, List<string>>>("SurvivalManifest", "Members");

        Assert.Contains(field, members[typeName]);
    }

    [Fact]
    public void SurvivalHandbookPageGuardIsTransplanted()
    {
        var methods = GetManifestProperty<List<MethodTarget>>("SurvivalManifest", "Methods");

        Assert.Contains(methods, method => method.TypeFullName == "Vintagestory.GameContent.ModSystemSurvivalHandbook" && method.MethodName == "onCreatePagesAsync" && method.ParamCount == 0);
    }

    [Theory]
    [InlineData("Vintagestory.GameContent.BlockAnvil", "OnLoaded", 1)]
    [InlineData("Vintagestory.GameContent.BlockAnvil", "GetPlacedBlockInteractionHelp", 3)]
    [InlineData("Vintagestory.GameContent.BlockShelf", "OnLoaded", 1)]
    [InlineData("Vintagestory.GameContent.BlockShelf", "GetPlacedBlockInteractionHelp", 3)]
    [InlineData("Vintagestory.GameContent.CollectibleBehaviorHandbookTextAndExtraInfo", "GetHandbookInfo", 4)]
    [InlineData("Vintagestory.GameContent.CollectibleBehaviorHandbookTextAndExtraInfo", "addObtainedThroughInfo", 7)]
    [InlineData("Vintagestory.GameContent.CollectibleBehaviorHandbookTextAndExtraInfo", "addCreatedByInfo", 11)]
    [InlineData("Vintagestory.GameContent.GuiElementFlatList", "CalcTotalHeight", 0)]
    [InlineData("Vintagestory.GameContent.GuiElementFlatList", "OnMouseUpOnElement", 2)]
    [InlineData("Vintagestory.GameContent.GuiElementFlatList", "EachVisibleElem", 1)]
    [InlineData("Vintagestory.GameContent.GuiElementFlatList", "RenderInteractiveElements", 1)]
    public void AnvilShelfAndHandbookRuntimeOptimizationsAreTransplanted(string typeName, string methodName, int paramCount)
    {
        var methods = GetManifestProperty<List<MethodTarget>>("SurvivalManifest", "Methods");

        Assert.Contains(methods, method => method.TypeFullName == typeName && method.MethodName == methodName && method.ParamCount == paramCount);
    }

    [Fact]
    public void PathfindingAsyncQueueFixesAreTransplanted()
    {
        const string typeName = "Vintagestory.Essentials.PathfindingAsync";
        var methods = GetManifestProperty<List<MethodTarget>>("EssentialsManifest", "Methods");

        Assert.Contains(methods, method => method.TypeFullName == typeName && method.MethodName == "OnMainThreadTick" && method.ParamCount == 1);
        Assert.Contains(methods, method => method.TypeFullName == typeName && method.MethodName == "ProcessQueue" && method.ParamCount == 2);
    }

    [Theory]
    [InlineData("EssentialsManifest", "Vintagestory.GameContent.AiTaskManager", "ExecuteTask", 2)]
    [InlineData("EssentialsManifest", "Vintagestory.GameContent.AiTaskManager", "ShouldExecuteTask", 1)]
    [InlineData("EssentialsManifest", "Vintagestory.GameContent.AiTaskSeekFoodAndEat", "AfterInitialize", 0)]
    [InlineData("EssentialsManifest", "Vintagestory.GameContent.AiTaskSeekFoodAndEat", "ShouldExecute", 0)]
    [InlineData("EssentialsManifest", "Vintagestory.GameContent.AiTaskSeekFoodAndEatR", "AfterInitialize", 0)]
    [InlineData("EssentialsManifest", "Vintagestory.GameContent.AiTaskSeekFoodAndEatR", "ShouldExecute", 0)]
    [InlineData("EssentialsManifest", "Vintagestory.GameContent.EntityPartitioning", "PartitionEntities", 1)]
    [InlineData("EssentialsManifest", "Vintagestory.GameContent.EntityPartitioning", "RePartitionPlayer", 1)]
    [InlineData("EssentialsManifest", "Vintagestory.GameContent.EntityPartitioning", "GetNearestInteractableEntity", 3)]
    [InlineData("EssentialsManifest", "Vintagestory.GameContent.EntityPartitioning", "GetNearestEntity", 4)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.BlockEntityBarrel", "Inventory_SlotModified", 1)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.BlockEntityBarrel", "FindMatchingRecipe", 1)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.BlockEntityBarrel", "OnEvery3Second", 1)]
    [InlineData("SurvivalManifest", "Vintagestory.GameContent.BlockEntityBarrel", "OnBlockPlaced", 1)]
    public void AiPartitioningAndBarrelRuntimeOptimizationsAreTransplanted(
        string manifest, string typeName, string methodName, int paramCount)
    {
        var methods = GetManifestProperty<List<MethodTarget>>(manifest, "Methods");

        Assert.Contains(methods, method => method.TypeFullName == typeName && method.MethodName == methodName && method.ParamCount == paramCount);
    }

    [Theory]
    [InlineData("EssentialsManifest", "Vintagestory.ServerMods.NoObf.ModJsonPatchLoader", "ApplyPatches", 1)]
    [InlineData("EssentialsManifest", "Vintagestory.ServerMods.NoObf.ModJsonPatchLoader", "ProcessSinglePatch", 9)]
    [InlineData("EssentialsManifest", "Vintagestory.ServerMods.NoObf.ModJsonPatchLoader", "ApplyPatch", 6)]
    [InlineData("EssentialsManifest", "Vintagestory.ServerMods.NoObf.RegistryObjectType", "WildCardMatch", 1)]
    [InlineData("EssentialsManifest", "Vintagestory.ServerMods.NoObf.RegistryObjectType", "WildCardMatch", 2)]
    [InlineData("EssentialsManifest", "Vintagestory.ServerMods.NoObf.RegistryObjectType", "loadInherits", 4)]
    [InlineData("EssentialsManifest", "Vintagestory.ServerMods.NoObf.TreeGenBranch", "InheritFrom", 2)]
    [InlineData("EssentialsManifest", "Vintagestory.ServerMods.NoObf.TreeGenTrunk", "InheritFrom", 2)]
    public void LoadingRuntimeOptimizationsAreTransplanted(
        string manifest, string typeName, string methodName, int paramCount)
    {
        var methods = GetManifestProperty<List<MethodTarget>>(manifest, "Methods");

        Assert.Contains(methods, method => method.TypeFullName == typeName && method.MethodName == methodName && method.ParamCount == paramCount);
    }

    [Fact]
    public void RegistryObjectTypeWildCardMatchOverloadsAreDisambiguatedByParameterTypes()
    {
        var methods = GetManifestProperty<List<MethodTarget>>("EssentialsManifest", "Methods");

        Assert.Contains(methods, method =>
            method.TypeFullName == "Vintagestory.ServerMods.NoObf.RegistryObjectType" &&
            method.MethodName == "WildCardMatch" &&
            method.ParamCount == 1 &&
            method.ParameterTypes is ["Vintagestory.API.Common.AssetLocation"]);

        Assert.Contains(methods, method =>
            method.TypeFullName == "Vintagestory.ServerMods.NoObf.RegistryObjectType" &&
            method.MethodName == "WildCardMatch" &&
            method.ParamCount == 2 &&
            method.ParameterTypes is ["Vintagestory.API.Common.AssetLocation", "Vintagestory.API.Common.AssetLocation"]);
    }

    [Fact]
    public void TreeGenBranchHelpersAreInjected()
    {
        var members = GetManifestProperty<Dictionary<string, List<string>>>("EssentialsManifest", "Members");

        Assert.Contains("CopyBranchFieldsFrom", members["Vintagestory.ServerMods.NoObf.TreeGenBranch"]);
        Assert.Contains("ShouldSkip", members["Vintagestory.ServerMods.NoObf.TreeGenBranch"]);
    }

    [Theory]
    [InlineData("Vintagestory.GameContent.WeatherSimulationParticles", "Initialize", 0)]
    [InlineData("Vintagestory.GameContent.WeatherSimulationParticles", "asyncParticleSpawn", 2)]
    [InlineData("Vintagestory.GameContent.WeatherSimulationParticles", "SpawnRainParticles", 6)]
    [InlineData("Vintagestory.GameContent.WeatherSystemClient", "OnRenderFrame", 2)]
    [InlineData("Vintagestory.GameContent.WeatherSystemClient", "Dispose", 0)]
    [InlineData("Vintagestory.GameContent.CloudRenderer", "OnViewDistanceChanged", 1)]
    [InlineData("Vintagestory.GameContent.CloudRenderer", "InitCloudTiles", 1)]
    [InlineData("Vintagestory.GameContent.CloudRenderer", "UpdateCloudTilesOffThread", 1)]
    public void WeatherAndCloudRuntimeOptimizationsAreTransplanted(string typeName, string methodName, int paramCount)
    {
        var methods = GetManifestProperty<List<MethodTarget>>("EssentialsManifest", "Methods");

        Assert.Contains(methods, method => method.TypeFullName == typeName && method.MethodName == methodName && method.ParamCount == paramCount);
    }

    [Theory]
    [MemberData(nameof(Manifests))]
    public void EveryInjectedMemberIsDeclaredInItsRuntimePatch(string manifestMethodName, string project)
    {
        var members = GetManifestProperty<Dictionary<string, List<string>>>(manifestMethodName, "Members");

        var problems = new List<string>();
        foreach (var (typeFullName, memberNames) in members)
        {
            string shortName = ShortName(typeFullName);
            string? patchFile = FindPatchFile(project, shortName);
            if (patchFile is null)
            {
                problems.Add(
                    $"{typeFullName}: no runtime patch found (searched patches/runtime/{project} for {shortName}.cs.patch)");
                continue;
            }

            string patched = PatchReader.ReadPatchedContent(patchFile);
            foreach (var memberName in memberNames)
            {
                if (!Regex.IsMatch(patched, $@"\b{Regex.Escape(memberName)}\b"))
                {
                    problems.Add(
                        $"{typeFullName}::{memberName} - not found in {RelativeToRepo(patchFile)}. " +
                        "mod-patcher.cs references a name the patch no longer declares (renamed or removed there?).");
                }
            }
        }

        Assert.True(problems.Count == 0, FormatFailure(manifestMethodName, problems));
    }

    [Theory]
    [MemberData(nameof(Manifests))]
    public void EveryInjectedTypeIsProducedBySourceOrRuntimePatch(string manifestMethodName, string project)
    {
        var types = GetManifestProperty<List<string>>(manifestMethodName, "Types");

        var problems = new List<string>();
        foreach (var typeFullName in types)
        {
            string shortName = ShortName(typeFullName);
            bool hasSourceOverlay = FindSourceFile(shortName) is not null;
            bool hasRuntimePatch = FindPatchFile(project, shortName) is not null;
            if (!hasSourceOverlay && !hasRuntimePatch)
            {
                problems.Add(
                    $"{typeFullName}: neither a sources/**/{shortName}.cs overlay nor a " +
                    $"patches/runtime/{project}/**/{shortName}.cs.patch exists. mod-patcher.cs injects this " +
                    $"type wholesale from the compiled donor, but nothing produces {shortName}.");
            }
        }

        Assert.True(problems.Count == 0, FormatFailure(manifestMethodName, problems));
    }

    [Theory]
    [MemberData(nameof(Manifests))]
    public void EveryInjectedInterfaceIsDeclaredInItsRuntimePatch(string manifestMethodName, string project)
    {
        var interfaces = GetManifestProperty<Dictionary<string, List<string>>>(manifestMethodName, "Interfaces");

        var problems = new List<string>();
        foreach (var (typeFullName, interfaceNames) in interfaces)
        {
            string shortName = ShortName(typeFullName);
            string? patchFile = FindPatchFile(project, shortName);
            if (patchFile is null)
            {
                problems.Add(
                    $"{typeFullName}: no runtime patch found for interface injection " +
                    $"(searched patches/runtime/{project} for {shortName}.cs.patch)");
                continue;
            }

            string patched = PatchReader.ReadPatchedContent(patchFile);
            foreach (var interfaceName in interfaceNames)
            {
                string interfaceShortName = ShortName(interfaceName);
                if (!Regex.IsMatch(patched, $@"\b{Regex.Escape(interfaceShortName)}\b"))
                {
                    problems.Add(
                        $"{typeFullName} -> {interfaceName}: {interfaceShortName} not declared in " +
                        $"{RelativeToRepo(patchFile)}.");
                }
            }
        }

        Assert.True(problems.Count == 0, FormatFailure(manifestMethodName, problems));
    }

    [Theory]
    [MemberData(nameof(Manifests))]
    public void EveryPatchedMethodHasRuntimePatchFile(string manifestMethodName, string project)
    {
        var methods = GetManifestProperty<List<MethodTarget>>(manifestMethodName, "Methods");

        var problems = new List<string>();
        foreach (var target in methods)
        {
            string shortName = ShortName(target.TypeFullName);
            string? patchFile = FindPatchFile(project, shortName);
            if (patchFile is null)
            {
                problems.Add(
                    $"{target.TypeFullName}::{target.MethodName}: no runtime patch found for type " +
                    $"(searched patches/runtime/{project} for {shortName}.cs.patch)");
            }
        }

        Assert.True(problems.Count == 0, FormatFailure(manifestMethodName, problems));
    }

    [Theory]
    [InlineData("EssentialsManifest", "VSEssentials")]
    [InlineData("SurvivalManifest", "VSSurvivalMod")]
    [InlineData("CreativeManifest", "VSCreativeMod")]
    public void EveryPatchedMethodExistsInCompiledDonor(string manifestMethodName, string project)
    {
        string repoRoot = RepoRoot();
        string compiledPath = Path.Combine(repoRoot, ".build", "runtime-donors", project, "bin", "Release", "net10.0", $"{project}.dll");
        if (!File.Exists(compiledPath))
        {
            return;
        }

        using var asm = Mono.Cecil.AssemblyDefinition.ReadAssembly(compiledPath);
        var methods = GetManifestProperty<List<MethodTarget>>(manifestMethodName, "Methods");

        var problems = new List<string>();
        foreach (var target in methods)
        {
            var type = asm.MainModule.GetType(target.TypeFullName);
            if (type == null)
            {
                problems.Add($"Type {target.TypeFullName} not found in compiled donor {project}.dll");
                continue;
            }

            var matching = type.Methods
                .Where(m => m.Name == target.MethodName && m.Parameters.Count == target.ParamCount)
                .Where(target.Matches)
                .ToList();

            if (matching.Count == 0)
            {
                problems.Add($"Method {target.TypeFullName}::{target.MethodName}({target.ParamCount} params) not found in compiled donor {project}.dll");
            }
        }

        Assert.True(problems.Count == 0, FormatFailure(manifestMethodName, problems));
    }

    [Theory]
    [InlineData("vsessentials", "VSEssentials")]
    [InlineData("vssurvivalmod", "VSSurvivalMod")]
    public void ModPatcher_SuccessfullyPatchesVanillaAssemblyWhenDonorsExist(string modName, string project)
    {
        string repoRoot = RepoRoot();
        // The protected pristine snapshot, as on CI. The deployed vintagestory/Mods copy on a developer
        // machine may already contain Optimum members, which hides injection errors (issue #564).
        string vanillaPath = Path.Combine(repoRoot, ".vanilla", "win-x64", "runtime-donors", "Mods", $"{project}.dll");
        string compiledPath = Path.Combine(repoRoot, ".build", "runtime-donors", project, "bin", "Release", "net10.0", $"{project}.dll");

        if (!File.Exists(vanillaPath) || !File.Exists(compiledPath))
        {
            // Gracefully skip when runtime donors or vanilla snapshot have not been built in this environment
            return;
        }

        string tempOutput = Path.Combine(Path.GetTempPath(), $"optimum_test_mod_patch_{modName}_{Guid.NewGuid():N}.dll");
        try
        {
            bool patched = ModPatcher.Patch(modName, vanillaPath, compiledPath, tempOutput);
            Assert.True(patched);
            Assert.True(File.Exists(tempOutput));

            var fileInfo = new FileInfo(tempOutput);
            Assert.True(fileInfo.Length > 0);
        }
        finally
        {
            if (File.Exists(tempOutput))
            {
                try { File.Delete(tempOutput); } catch { }
            }
            string pdbPath = Path.ChangeExtension(tempOutput, ".pdb");
            if (File.Exists(pdbPath))
            {
                try { File.Delete(pdbPath); } catch { }
            }
        }
    }

    private static string FormatFailure(string manifestMethodName, List<string> problems) =>
        $"ModPatcher.{manifestMethodName} is out of sync with the runtime patches:\n  " +
        string.Join("\n  ", problems);

    private static string ShortName(string dottedName) => dottedName.Split('.').Last();

    private static T GetManifestProperty<T>(string manifestMethodName, string propertyName)
    {
        var method = typeof(ModPatcher).GetMethod(manifestMethodName, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException(
                $"ModPatcher.{manifestMethodName} not found via reflection - did it get renamed?");
        object manifest = method.Invoke(null, null)
            ?? throw new InvalidOperationException($"ModPatcher.{manifestMethodName}() returned null.");
        var property = manifest.GetType().GetProperty(propertyName)
            ?? throw new InvalidOperationException(
                $"ModPatcher's Manifest record has no '{propertyName}' property - did it get renamed?");
        return (T)property.GetValue(manifest)!;
    }

    private static string RepoRoot()
    {
        string versionFile = PatchReader.FindRepositoryFile("VERSION");
        return Path.GetDirectoryName(versionFile)!;
    }

    private static string? FindPatchFile(string project, string shortTypeName)
    {
        string dir = Path.Combine(RepoRoot(), "patches", "runtime", project);
        if (!Directory.Exists(dir))
        {
            return null;
        }
        string? exact = Directory
            .EnumerateFiles(dir, $"{shortTypeName}.cs.patch", SearchOption.AllDirectories)
            .FirstOrDefault();
        if (exact is not null)
        {
            return exact;
        }

        var typeDeclaration = new Regex($@"\b(class|struct|interface|record|enum)\s+{Regex.Escape(shortTypeName)}\b");
        return Directory
            .EnumerateFiles(dir, "*.cs.patch", SearchOption.AllDirectories)
            .FirstOrDefault(file => typeDeclaration.IsMatch(File.ReadAllText(file)));
    }

    // Optimum-authored source overlays are not filename==classname (e.g.
    // sources/VSEssentials/Systems/OptimumStatus.cs declares
    // OptimumStatusModSystem, renamed on copy by bootstrap.ps1/.sh), so this
    // greps file content rather than matching a "{shortTypeName}.cs" filename.
    private static string? FindSourceFile(string shortTypeName)
    {
        string dir = Path.Combine(RepoRoot(), "sources");
        if (!Directory.Exists(dir))
        {
            return null;
        }
        var classDeclaration = new Regex($@"\bclass\s+{Regex.Escape(shortTypeName)}\b");
        return Directory
            .EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories)
            .FirstOrDefault(file => classDeclaration.IsMatch(File.ReadAllText(file)));
    }

    private static string RelativeToRepo(string path) => Path.GetRelativePath(RepoRoot(), path).Replace('\\', '/');
}
