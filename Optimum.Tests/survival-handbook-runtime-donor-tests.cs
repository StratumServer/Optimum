#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// Issue #832: one handbook page that throws while it is built (for example from a mod's
/// GetHeldItemName or GetHeldItemInfo) must be skipped, not end page creation for the whole handbook.
/// Runs the shipped path: the vanilla mod rewritten by ModPatcher.
/// </summary>
public sealed class SurvivalHandbookRuntimeDonorTests
{
    private const string Sentinel = "handbook test item failure";

    [Fact]
    public void RuntimePatch_GuardsEveryPageLoop()
    {
        string patch = File.ReadAllText(PatchReader.FindRepositoryFile("patches/runtime/VSSurvivalMod/Vintagestory/GameContent/ModSystemSurvivalHandbook.cs.patch"));
        string[] added = patch.Split('\n').Where(line => line.StartsWith('+') && !line.StartsWith("+++")).ToArray();

        Assert.Equal(3, added.Count(line => line.Substring(1).Trim() == "try"));
        Assert.Contains(added, line => line.Contains("failed for meal recipe"));
        Assert.Contains(added, line => line.Contains("failed for pie recipe"));
        Assert.Contains(added, line => line.Contains("Handbook page creation failed for {0}, skipping."));
    }

    [Fact]
    public void AssembledRuntimeDonor_ThrowingItemPages_AreSkippedAndPageCreationCompletes()
    {
        string root = Path.GetDirectoryName(PatchReader.FindRepositoryFile("VintageStory.slnx"))!;
        string vanillaPath = Path.Combine(root, ".vanilla/win-x64/runtime-donors/Mods/VSSurvivalMod.dll");
        string compiledPath = Path.Combine(root, ".build/runtime-donors/VSSurvivalMod/bin/Release/net10.0/VSSurvivalMod.dll");
        if (!File.Exists(vanillaPath) || !File.Exists(compiledPath))
        {
            return;
        }

        string output = Path.Combine(Path.GetTempPath(), $"optimum_handbook_832_{Guid.NewGuid():N}.dll");
        PatchedSurvivalLoadContext? alc = null;
        try
        {
            Assert.True(Optimum.Patcher.ModPatcher.Patch("vssurvivalmod", vanillaPath, compiledPath, output));
            alc = new PatchedSurvivalLoadContext(output);
            Assembly asm = alc.LoadFromAssemblyPath(output);

            Type handbookType = asm.GetType("Vintagestory.GameContent.ModSystemSurvivalHandbook")!;
            Type recipeSystemType = asm.GetType("Vintagestory.GameContent.RecipeRegistrySystem")!;
            object recipeSystem = Activator.CreateInstance(recipeSystemType)!;
            var warnings = new List<string>();

            var item = new ThrowingItem();
            var stacks = new[] { new ItemStack(item), new ItemStack(item), new ItemStack(item) };
            var cache = new Dictionary<string, object>
            {
                ["handbookallstacks"] = stacks,
                // Pre-seeded so the pie recipe factory (BlockPie.GetHandbookRecipes) does not run.
                ["handbookpierecipes"] = Array.CreateInstance(asm.GetType("Vintagestory.GameContent.CookingRecipe", throwOnError: true)!, 0),
            };

            ILogger logger = HighImpactBugFixRegressionTests.StubProxy<ILogger>.Create((method, args) =>
            {
                if (method.Name == "Warning" && args.Length > 0 && args[0] is string format)
                {
                    warnings.Add(args.Length > 1 && args[1] is object[] formatArgs ? string.Format(format, formatArgs) : format);
                }
                return null!;
            });
            IModLoader modLoader = HighImpactBugFixRegressionTests.StubProxy<IModLoader>.Create((method, _) =>
                method.Name == "GetModSystem" && method.IsGenericMethod ? recipeSystem : null!);
            var boolSettings = HighImpactBugFixRegressionTests.StubProxy<ISettingsClass<bool>>.Create((_, _) => false);
            var settings = HighImpactBugFixRegressionTests.StubProxy<ISettings>.Create((m, _) => m.Name == "get_Bool" ? boolSettings : null!);
            ICoreClientAPI capi = HighImpactBugFixRegressionTests.StubProxy<ICoreClientAPI>.Create((method, _) => method.Name switch
            {
                "get_IsShuttingDown" => false,
                "get_ObjectCache" => cache,
                "get_ModLoader" => modLoader,
                "get_Logger" => logger,
                "get_Settings" => settings,
                _ => null!,
            });

            object handbook = Activator.CreateInstance(handbookType)!;
            handbookType.GetField("capi", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(handbook, capi);
            Type workspaceType = asm.GetType("Vintagestory.GameContent.LoadCraftableInfoWorkSpace", throwOnError: true)!;
            object workspace = Activator.CreateInstance(workspaceType, capi)!;
            FieldInfo? ingredientsField = workspaceType.GetField("ingredientsByRecipe", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (ingredientsField != null && ingredientsField.GetValue(workspace) == null)
            {
                ingredientsField.SetValue(workspace, Activator.CreateInstance(ingredientsField.FieldType));
            }
            FieldInfo? pieRecipesField = workspaceType.GetField("pieRecipes", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            if (pieRecipesField != null && pieRecipesField.GetValue(workspace) == null)
            {
                pieRecipesField.SetValue(workspace, cache["handbookpierecipes"]);
            }
            MethodInfo createPages = handbookType.GetMethod("onCreatePagesAsync", BindingFlags.Instance | BindingFlags.NonPublic)!;

            var pages = (IList)createPages.Invoke(handbook, new[] { workspace })!;

            Assert.Empty(pages);
            Assert.Equal(3, warnings.Count);
            Assert.All(warnings, message => Assert.Contains(Sentinel, message));
        }
        finally
        {
            alc?.Unload();
            try { File.Delete(output); } catch (IOException) { }
        }
    }

    private sealed class ThrowingItem : Item
    {
        public ThrowingItem()
        {
            Code = new AssetLocation("optimumtest", "throwingitem");
        }

        public override string GetHeldItemName(ItemStack itemStack) => throw new InvalidOperationException(Sentinel);
    }

    private sealed class PatchedSurvivalLoadContext : AssemblyLoadContext
    {
        private readonly string patchedPath;

        public PatchedSurvivalLoadContext(string patchedPath) : base(isCollectible: true)
        {
            this.patchedPath = patchedPath;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            return string.Equals(assemblyName.Name, "VSSurvivalMod", StringComparison.OrdinalIgnoreCase)
                ? LoadFromAssemblyPath(patchedPath)
                : null;
        }
    }
}
