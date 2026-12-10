#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// Issue #837: verifies that ModJsonPatchLoader (direct UTF-8 serialization,
/// wildcard prefix cache, Aggressive RAM LineInfo skipping), RegistryObjectType
/// (WildcardUtil.Match and loadInherits ParseJsonObject), and TreeGenBranch /
/// TreeGenTrunk direct field inheritance are shipped in ModPatcher's
/// runtime-patched VSEssentials.dll and preserve full behavioral parity.
/// </summary>
[Collection("OptimumConfig")]
public sealed class LoadingRuntimeDonorTests
{
    private static string RepoRoot()
    {
        return Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(PatchReader.FindRepositoryFile("Optimum.Patcher/mod-patcher.cs"))!,
            ".."));
    }

    private static void WithPatchedVSEssentials(Action<Assembly, string> test)
    {
        string root = RepoRoot();
        string vanillaPath = Path.Combine(root, ".vanilla", "win-x64", "runtime-donors", "Mods", "VSEssentials.dll");
        string compiledPath = Path.Combine(root, ".build", "runtime-donors", "VSEssentials", "bin", "Release", "net10.0", "VSEssentials.dll");
        if (!File.Exists(vanillaPath) || !File.Exists(compiledPath))
        {
            return;
        }

        string output = Path.Combine(Path.GetTempPath(), $"optimum_837_vsessentials_{Guid.NewGuid():N}.dll");
        PatchedModLoadContext? alc = null;
        try
        {
            Assert.True(Optimum.Patcher.ModPatcher.Patch("vsessentials", vanillaPath, compiledPath, output));
            alc = new PatchedModLoadContext("VSEssentials", output, Path.Combine(root, ".vanilla", "win-x64", "runtime-donors", "Lib"));
            test(alc.LoadFromAssemblyPath(output), output);
        }
        finally
        {
            alc?.Unload();
            try { File.Delete(output); } catch (IOException) { }
            string pdbPath = Path.ChangeExtension(output, ".pdb");
            try { if (File.Exists(pdbPath)) File.Delete(pdbPath); } catch (IOException) { }
        }
    }

    [Fact]
    public void ShippedVSEssentials_ContainsLoadingOptimizationsInIL()
    {
        WithPatchedVSEssentials((_, patchedPath) =>
        {
            using var module = ModuleDefinition.ReadModule(patchedPath);

            // 1. ModJsonPatchLoader: direct UTF-8 StreamWriter + MemoryStream, wildcard cache, ParseJsonToken
            TypeDefinition patchLoader = module.GetType("Vintagestory.ServerMods.NoObf.ModJsonPatchLoader")!;
            MethodDefinition applyPatches = patchLoader.Methods.Single(m => m.Name == "ApplyPatches" && m.Parameters.Count == 1);
            MethodDefinition processSingle = patchLoader.Methods.Single(m => m.Name == "ProcessSinglePatch" && m.Parameters.Count == 9);
            MethodDefinition applyPatch = patchLoader.Methods.Single(m => m.Name == "ApplyPatch" && m.Parameters.Count == 6);

            var applyPatchesCalls = CalledMethodNames(applyPatches);
            var applyPatchesTypes = ReferencedTypeNames(applyPatches);
            Assert.Contains("ParseJsonToken", applyPatchesCalls);
            Assert.DoesNotContain("Parse", applyPatchesCalls);
            Assert.DoesNotContain("Acquire", applyPatchesCalls);
            Assert.DoesNotContain("GetStringAndRelease", applyPatchesCalls);
            Assert.Contains("System.IO.MemoryStream", applyPatchesTypes);
            Assert.Contains("System.IO.StreamWriter", applyPatchesTypes);
            Assert.Contains("System.Text.UTF8Encoding", applyPatchesTypes);

            foreach (MethodDefinition method in new[] { processSingle, applyPatch })
            {
                var calls = CalledMethodNames(method);
                Assert.Contains("ParseJsonToken", calls);
                Assert.DoesNotContain("Parse", calls);
            }

            // 2. RegistryObjectType: WildCardMatch uses WildcardUtil.Match (not Regex); loadInherits uses ParseJsonObject
            TypeDefinition registryType = module.GetType("Vintagestory.ServerMods.NoObf.RegistryObjectType")!;
            MethodDefinition wcmArray = registryType.Methods.Single(m =>
                m.Name == "WildCardMatch" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.IsArray);
            MethodDefinition wcmInstance = registryType.Methods.Single(m =>
                m.Name == "WildCardMatch" && m.Parameters.Count == 1 && !m.Parameters[0].ParameterType.IsArray);
            MethodDefinition wcmStatic = registryType.Methods.Single(m =>
                m.Name == "WildCardMatch" && m.Parameters.Count == 2);
            MethodDefinition loadInherits = registryType.Methods.Single(m =>
                m.Name == "loadInherits" && m.Parameters.Count == 4);

            Assert.NotNull(wcmArray);
            foreach (MethodDefinition method in new[] { wcmInstance, wcmStatic })
            {
                var calls = CalledMethodNames(method);
                Assert.Contains("Match", calls);
                Assert.DoesNotContain("Escape", calls);
                Assert.DoesNotContain("IsMatch", calls);
            }

            var loadInheritsCalls = CalledMethodNames(loadInherits);
            Assert.Contains("ParseJsonObject", loadInheritsCalls);
            Assert.DoesNotContain("Parse", loadInheritsCalls);

            // 3. TreeGenBranch & TreeGenTrunk: direct assignment via CopyBranchFieldsFrom / ShouldSkip, zero reflection
            TypeDefinition branchType = module.GetType("Vintagestory.ServerMods.NoObf.TreeGenBranch")!;
            TypeDefinition trunkType = module.GetType("Vintagestory.ServerMods.NoObf.TreeGenTrunk")!;
            MethodDefinition shouldSkip = branchType.Methods.Single(m => m.Name == "ShouldSkip" && m.Parameters.Count == 2);
            MethodDefinition copyBranch = branchType.Methods.Single(m => m.Name == "CopyBranchFieldsFrom" && m.Parameters.Count == 2);
            Assert.True(shouldSkip.IsStatic && shouldSkip.IsFamily, "TreeGenBranch.ShouldSkip should be protected static");
            Assert.True(!copyBranch.IsStatic && copyBranch.IsFamily, "TreeGenBranch.CopyBranchFieldsFrom should be protected instance");

            MethodDefinition branchInherit = branchType.Methods.Single(m => m.Name == "InheritFrom" && m.Parameters.Count == 2);
            MethodDefinition trunkInherit = trunkType.Methods.Single(m => m.Name == "InheritFrom" && m.Parameters.Count == 2);
            Assert.True(branchInherit.NoInlining, "TreeGenBranch.InheritFrom must keep NoInlining for Harmony patch compatibility");
            Assert.True(trunkInherit.NoInlining, "TreeGenTrunk.InheritFrom must keep NoInlining for Harmony patch compatibility");

            foreach (MethodDefinition method in new[] { copyBranch, branchInherit, trunkInherit })
            {
                var calls = CalledMethodNames(method);
                Assert.DoesNotContain("GetFields", calls);
                Assert.DoesNotContain("GetField", calls);
                Assert.DoesNotContain("SetValue", calls);
                Assert.DoesNotContain("GetValue", calls);
            }

            Assert.Contains("ShouldSkip", CalledMethodNames(copyBranch));
            Assert.Contains("CopyBranchFieldsFrom", CalledMethodNames(branchInherit));
            Assert.Contains("CopyBranchFieldsFrom", CalledMethodNames(trunkInherit));
            Assert.Contains("ShouldSkip", CalledMethodNames(trunkInherit));
            Assert.DoesNotContain("InheritFrom", CalledMethodNames(trunkInherit));
        });
    }

    [Fact]
    public void ShippedModJsonPatchLoader_ApplyPatchesKeepsVanillaLocalSlotsForModTranspilers()
    {
        // InsanityLib transpiles ApplyPatches by local index: it loads slot 15 as the patch file IAsset and matches
        // slot 5 as the unmet-condition counter. Shifting those slots made the CLR reject the patched method.
        string vanillaPath = Path.Combine(RepoRoot(), ".vanilla", "win-x64", "runtime-donors", "Mods", "VSEssentials.dll");
        WithPatchedVSEssentials((_, patchedPath) =>
        {
            using var vanilla = ModuleDefinition.ReadModule(vanillaPath);
            using var patched = ModuleDefinition.ReadModule(patchedPath);
            MethodDefinition vanillaMethod = vanilla.GetType("Vintagestory.ServerMods.NoObf.ModJsonPatchLoader")!
                .Methods.Single(m => m.Name == "ApplyPatches" && m.Parameters.Count == 1);
            MethodDefinition patchedMethod = patched.GetType("Vintagestory.ServerMods.NoObf.ModJsonPatchLoader")!
                .Methods.Single(m => m.Name == "ApplyPatches" && m.Parameters.Count == 1);

            var vanillaLocals = vanillaMethod.Body.Variables;
            var patchedLocals = patchedMethod.Body.Variables;
            Assert.Equal("System.Int32", patchedLocals[5].VariableType.FullName);
            Assert.Equal("Vintagestory.API.Common.IAsset", patchedLocals[15].VariableType.FullName);

            // Every slot up to the per-file patch array keeps its vanilla type.
            for (int i = 0; i <= 16; i++)
            {
                Assert.Equal(vanillaLocals[i].VariableType.FullName, patchedLocals[i].VariableType.FullName);
            }
        });
    }

    [Fact]
    public void ShippedModJsonPatchLoader_CachesWildcardsSerializesDirectUtf8AndRecoversFromErrors()
    {
        WithPatchedVSEssentials((asm, _) =>
        {
            Type loaderType = asm.GetType("Vintagestory.ServerMods.NoObf.ModJsonPatchLoader")!;
            object loader = Activator.CreateInstance(loaderType)!;

            var assets = new Dictionary<AssetLocation, FakeAsset>();
            var patchAssets = new List<IAsset>();
            var getManyCalls = new Dictionary<(string Domain, string Path), int>();

            // Two target files in "game" and one in "extramod" sharing the same base path
            var blockA = new FakeAsset(new AssetLocation("game", "blocktypes/wood/oak.json"), "{\"code\":\"oak\",\"resistance\":1,\"label\":\"caf\\u00e9\"}");
            var blockB = new FakeAsset(new AssetLocation("game", "blocktypes/wood/pine.json"), "{\"code\":\"pine\",\"resistance\":2}");
            var blockOtherDomain = new FakeAsset(new AssetLocation("extramod", "blocktypes/wood/cedar.json"), "{\"code\":\"cedar\",\"resistance\":3}");
            var singleTarget = new FakeAsset(new AssetLocation("game", "itemtypes/tool.json"), "{\"code\":\"tool\",\"durability\":100}");
            var brokenSaveTarget = new FakeAsset(new AssetLocation("game", "itemtypes/broken.json"), "{\"code\":\"broken\",\"v\":1}")
            {
                ThrowOnDataSet = true,
            };
            var afterBrokenTarget = new FakeAsset(new AssetLocation("game", "itemtypes/afterbroken.json"), "{\"code\":\"afterbroken\",\"v\":1}");

            foreach (var a in new[] { blockA, blockB, blockOtherDomain, singleTarget, brokenSaveTarget, afterBrokenTarget })
            {
                assets[a.Location] = a;
            }

            // Three wildcard patches with the same game:blocktypes/wood/* prefix + one extramod wildcard + single patches + condition.useValue
            string patchesJson = """
            [
              { "op": "replace", "path": "/resistance", "value": 5, "file": "game:blocktypes/wood/*", "side": "Server" },
              { "op": "add", "path": "/patchedTwice", "value": true, "file": "game:blocktypes/wood/*", "side": "Server" },
              { "op": "add", "path": "/patchedThrice", "value": "ümlaut", "file": "game:blocktypes/wood/*", "side": "Server" },
              { "op": "replace", "path": "/resistance", "value": 9, "file": "extramod:blocktypes/wood/*", "side": "Server" },
              { "op": "replace", "path": "/v", "value": 2, "file": "game:itemtypes/broken", "side": "Server" },
              { "op": "replace", "path": "/v", "value": 42, "file": "game:itemtypes/afterbroken", "side": "Server" },
              { "op": "replace", "path": "/durability", "value": 0, "file": "game:itemtypes/tool", "side": "Server", "condition": { "when": "toolDurability", "useValue": true } }
            ]
            """;
            patchAssets.Add(new FakeAsset(new AssetLocation("game", "patches/test.json"), patchesJson));

            var worldConfig = new TreeAttribute();
            worldConfig.SetInt("toolDurability", 250);

            var errors = new List<string>();
            ICoreAPI api = CreateFakeCoreApi(
                EnumAppSide.Server,
                worldConfig,
                assets,
                patchAssets,
                getManyCalls,
                errors);

            bool origToggle = OptimumConfig.IgnoreJsonLineInfoEnabled;
            int origRam = OptimumConfig.ClientOptimizeRamMode;
            bool origDev = OptimumConfig.ClientDeveloperMode;
            try
            {
                OptimumConfig.IgnoreJsonLineInfoEnabled = true;
                OptimumConfig.SetClientJsonLineInfoState(2, false);

                MethodInfo assetsLoaded = loaderType.GetMethod("AssetsLoaded", [typeof(ICoreAPI)])!;
                assetsLoaded.Invoke(loader, [api]);

                // Wildcard prefix cache: 3 patches sharing ("game", "blocktypes/wood/") call GetMany only once
                Assert.Equal(1, getManyCalls[("game", "blocktypes/wood/")]);
                Assert.Equal(1, getManyCalls[("extramod", "blocktypes/wood/")]);

                // Verify direct UTF-8 output (no BOM, valid UTF-8, exact JSON values)
                foreach (var target in new[] { blockA, blockB, blockOtherDomain, singleTarget, afterBrokenTarget })
                {
                    Assert.True(target.IsPatched, $"{target.Location} should be marked patched");
                    Assert.False(
                        target.Data.Length >= 3 && target.Data[0] == 0xEF && target.Data[1] == 0xBB && target.Data[2] == 0xBF,
                        $"{target.Location} must not include a UTF-8 BOM");
                }

                JObject oak = JObject.Parse(Encoding.UTF8.GetString(blockA.Data));
                Assert.Equal(5, (int)oak["resistance"]!);
                Assert.True((bool)oak["patchedTwice"]!);
                Assert.Equal("ümlaut", (string?)oak["patchedThrice"]);
                Assert.Equal("café", (string?)oak["label"]);

                JObject pine = JObject.Parse(Encoding.UTF8.GetString(blockB.Data));
                Assert.Equal(5, (int)pine["resistance"]!);
                Assert.True((bool)pine["patchedTwice"]!);

                JObject cedar = JObject.Parse(Encoding.UTF8.GetString(blockOtherDomain.Data));
                Assert.Equal(9, (int)cedar["resistance"]!);
                Assert.Null(cedar["patchedTwice"]);

                // Condition.useValue populated from worldConfig
                JObject tool = JObject.Parse(Encoding.UTF8.GetString(singleTarget.Data));
                Assert.Equal(250, (int)tool["durability"]!);

                // File serialized after a serialization exception is clean and uncorrupted
                JObject afterBroken = JObject.Parse(Encoding.UTF8.GetString(afterBrokenTarget.Data));
                Assert.Equal(42, (int)afterBroken["v"]!);
                Assert.NotEmpty(errors);

                // Exercise ApplyPatch (single-patch public entrypoint) with ParseJsonToken
                MethodInfo applyPatchMethod = loaderType.GetMethod("ApplyPatch")!;
                Type jsonPatchType = asm.GetType("Vintagestory.ServerMods.NoObf.JsonPatch")!;
                Type opEnumType = asm.GetType("Vintagestory.ServerMods.NoObf.EnumJsonPatchOp")!;
                object singlePatch = Activator.CreateInstance(jsonPatchType)!;
                jsonPatchType.GetField("Op")!.SetValue(singlePatch, Enum.Parse(opEnumType, "Replace"));
                jsonPatchType.GetField("File")!.SetValue(singlePatch, new AssetLocation("game", "itemtypes/tool"));
                jsonPatchType.GetField("Path")!.SetValue(singlePatch, "/durability");
                jsonPatchType.GetField("Value")!.SetValue(singlePatch, new JsonObject(new JValue(999)));
                jsonPatchType.GetField("Side")!.SetValue(singlePatch, EnumAppSide.Server);

                object?[] applyPatchArgs = [0, new AssetLocation("game", "patches/direct.json"), singlePatch, 0, 0, 0];
                applyPatchMethod.Invoke(loader, applyPatchArgs);
                Assert.Equal(1, (int)applyPatchArgs[3]!);
                Assert.Equal(0, (int)applyPatchArgs[4]!);
                Assert.Equal(0, (int)applyPatchArgs[5]!);
                JObject toolAfterDirect = JObject.Parse(Encoding.UTF8.GetString(singleTarget.Data));
                Assert.Equal(999, (int)toolAfterDirect["durability"]!);

                // Exercise mid-WriteTo serialization failure (dirty buffered StreamWriter chars) + jsonCache cleanup on abort
                var dirtyAssets = new Dictionary<AssetLocation, FakeAsset>
                {
                    [new AssetLocation("game", "itemtypes/midfail.json")] = new FakeAsset(new AssetLocation("game", "itemtypes/midfail.json"), "{\"a\":1}"),
                    [new AssetLocation("game", "itemtypes/clean.json")] = new FakeAsset(new AssetLocation("game", "itemtypes/clean.json"), "{\"b\":2}"),
                };
                var dirtyPatchAssets = new List<IAsset>
                {
                    new FakeAsset(new AssetLocation("game", "patches/midfail.json"), """
                    [
                      { "op": "replace", "path": "/a", "value": 10, "file": "game:itemtypes/midfail", "side": "Server" },
                      { "op": "replace", "path": "/b", "value": 20, "file": "game:itemtypes/clean", "side": "Server" }
                    ]
                    """),
                };
                FieldInfo jsonCacheField = loaderType.GetField("jsonCache", BindingFlags.Instance | BindingFlags.NonPublic)!;
                var midErrors = new List<string>();
                ICoreAPI midApi = CreateFakeCoreApi(EnumAppSide.Server, worldConfig, dirtyAssets, dirtyPatchAssets, new(), midErrors);
                object midLoader = Activator.CreateInstance(loaderType)!;
                // Seed midfail.json in jsonCache with a JObject containing a JToken that writes partial JSON then throws
                var throwingObj = new JObject
                {
                    ["a"] = 1,
                    ["boom"] = new PartialWriteThrowingToken(),
                };
                var cacheDict = jsonCacheField.GetValue(midLoader)!;
                MethodInfo addMethod = cacheDict.GetType().GetMethod("set_Item")!;
                Type tupleType = cacheDict.GetType().GetGenericArguments()[1];
                object midFailEntry = Activator.CreateInstance(tupleType, throwingObj, dirtyAssets[new AssetLocation("game", "itemtypes/midfail.json")])!;
                addMethod.Invoke(cacheDict, [new AssetLocation("game", "itemtypes/midfail.json"), midFailEntry]);

                assetsLoaded.Invoke(midLoader, [midApi]);
                Assert.NotEmpty(midErrors);
                Assert.False(dirtyAssets[new AssetLocation("game", "itemtypes/midfail.json")].IsPatched);
                Assert.True(dirtyAssets[new AssetLocation("game", "itemtypes/clean.json")].IsPatched);
                JObject cleanAfterMidFail = JObject.Parse(Encoding.UTF8.GetString(dirtyAssets[new AssetLocation("game", "itemtypes/clean.json")].Data));
                Assert.Equal(20, (int)cleanAfterMidFail["b"]!);
                Assert.Equal(0, (int)cacheDict.GetType().GetProperty("Count")!.GetValue(cacheDict)!);

                // Verify jsonCache is cleared in finally even if an unhandled exception aborts ApplyPatches
                var abortPatchAssets = new List<IAsset>
                {
                    new FakeAsset(new AssetLocation("game", "patches/abort.json"), """
                    [
                      { "op": "replace", "path": "/b", "value": 30, "file": "game:itemtypes/clean", "side": "Server" },
                      { "op": "replace", "path": "/b", "value": 1, "file": null, "side": "Server" }
                    ]
                    """),
                };
                ICoreAPI abortApi = CreateFakeCoreApi(EnumAppSide.Server, worldConfig, dirtyAssets, abortPatchAssets, new(), []);
                object abortLoader = Activator.CreateInstance(loaderType)!;
                Assert.Throws<TargetInvocationException>(() => assetsLoaded.Invoke(abortLoader, [abortApi]));
                object abortCache = jsonCacheField.GetValue(abortLoader)!;
                Assert.Equal(0, (int)abortCache.GetType().GetProperty("Count")!.GetValue(abortCache)!);
            }
            finally
            {
                OptimumConfig.IgnoreJsonLineInfoEnabled = origToggle;
                OptimumConfig.SetClientJsonLineInfoState(origRam, origDev);
            }
        });
    }

    [Fact]
    public void ShippedRegistryObjectType_WildCardMatchAndLoadInheritsParity()
    {
        WithPatchedVSEssentials((asm, _) =>
        {
            Type regType = asm.GetType("Vintagestory.ServerMods.NoObf.RegistryObjectType")!;
            Type blockType = asm.GetType("Vintagestory.ServerMods.NoObf.BlockType")!;

            MethodInfo staticMatch = regType.GetMethod(
                "WildCardMatch",
                BindingFlags.Public | BindingFlags.Static,
                binder: null,
                types: [typeof(AssetLocation), typeof(AssetLocation)],
                modifiers: null)!;
            MethodInfo instanceMatch = regType.GetMethod(
                "WildCardMatch",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: [typeof(AssetLocation)],
                modifiers: null)!;
            MethodInfo arrayMatch = regType.GetMethod(
                "WildCardMatch",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: [typeof(AssetLocation[])],
                modifiers: null)!;

            bool StaticMatch(AssetLocation? w, AssetLocation? c) => (bool)staticMatch.Invoke(null, [w, c])!;

            // Static overload parity & null/null-path/empty/case/'@'/cross-domain edge cases
            Assert.True(StaticMatch(new AssetLocation("game", "ore-*"), new AssetLocation("game", "ore-copper")));
            Assert.True(StaticMatch(new AssetLocation("game", "ore-*"), new AssetLocation("game", "ORE-COPPER")));
            Assert.True(StaticMatch(new AssetLocation("game", "*-wood-*"), new AssetLocation("game", "planks-wood-oak")));
            Assert.False(StaticMatch(new AssetLocation("game", "ore-*"), new AssetLocation("game", "wood-oak")));
            Assert.True(StaticMatch(new AssetLocation("game", "ore-*"), new AssetLocation("othermod", "ore-copper")));
            Assert.False(StaticMatch(new AssetLocation("game", "ore-*"), null));
            Assert.False(StaticMatch(null, new AssetLocation("game", "ore-copper")));
            Assert.True(StaticMatch(null, null));
            Assert.False(StaticMatch(new AssetLocation(), new AssetLocation("game", "ore-copper")));
            Assert.False(StaticMatch(new AssetLocation("game", "ore-*"), new AssetLocation()));
            Assert.True(StaticMatch(new AssetLocation("game", ""), new AssetLocation("game", "")));
            Assert.True(StaticMatch(new AssetLocation("game", ""), new AssetLocation("othermod", "")));
            Assert.False(StaticMatch(new AssetLocation("game", ""), new AssetLocation("game", "ore")));
            Assert.True(StaticMatch(new AssetLocation("game", "*"), new AssetLocation("game", "")));
            Assert.False(StaticMatch(new AssetLocation("game", "@ore"), new AssetLocation("game", "ore")));
            Assert.True(StaticMatch(new AssetLocation("game", "@ore-*"), new AssetLocation("game", "@ORE-COPPER")));
            Assert.True(StaticMatch(new AssetLocation("game", "@[unclosed"), new AssetLocation("game", "@[unclosed")));

            // Instance overload & array overload
            object instance = Activator.CreateInstance(blockType)!;
            FieldInfo codeField = regType.GetField("Code", BindingFlags.Public | BindingFlags.Instance)!;
            codeField.SetValue(instance, new AssetLocation("game", "ore-copper"));

            Assert.True((bool)instanceMatch.Invoke(instance, [new AssetLocation("game", "ore-*")])!);
            Assert.False((bool)instanceMatch.Invoke(instance, [new AssetLocation("othermod", "ore-*")])!);
            Assert.False((bool)instanceMatch.Invoke(instance, [null])!);
            Assert.False((bool)instanceMatch.Invoke(instance, [new AssetLocation()])!);
            Assert.False((bool)instanceMatch.Invoke(instance, [new AssetLocation("game", "@ore-*")])!);
            Assert.True((bool)arrayMatch.Invoke(instance, [new[] { new AssetLocation("game", "wood-*"), new AssetLocation("game", "ore-*") }])!);

            codeField.SetValue(instance, new AssetLocation("game", "@[unclosed"));
            Assert.True((bool)instanceMatch.Invoke(instance, [new AssetLocation("game", "@[unclosed")])!);
            codeField.SetValue(instance, new AssetLocation());
            Assert.False((bool)instanceMatch.Invoke(instance, [new AssetLocation("game", "ore-*")])!);

            // loadInherits via CreateBasetype respects Aggressive RAM LineInfo skipping & merges chains
            var assets = new Dictionary<AssetLocation, FakeAsset>
            {
                [new AssetLocation("game", "blocktypes/base.json")] = new FakeAsset(
                    new AssetLocation("game", "blocktypes/base.json"),
                    "{\n  \"code\": \"base\",\n  \"resistance\": 2.5,\n  \"nested\": { \"a\": 1, \"b\": 2 }\n}"),
                [new AssetLocation("game", "blocktypes/mid.json")] = new FakeAsset(
                    new AssetLocation("game", "blocktypes/mid.json"),
                    "{\n  \"inheritFrom\": \"blocktypes/base\",\n  \"nested\": { \"b\": 20 }\n}"),
            };
            ICoreAPI api = CreateFakeCoreApi(EnumAppSide.Server, new TreeAttribute(), assets, [], new(), []);
            MethodInfo createBasetype = regType.GetMethod("CreateBasetype", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
            FieldInfo jsonObjectField = regType.GetField("jsonObject", BindingFlags.Public | BindingFlags.Instance)!;

            bool origToggle = OptimumConfig.IgnoreJsonLineInfoEnabled;
            int origRam = OptimumConfig.ClientOptimizeRamMode;
            bool origDev = OptimumConfig.ClientDeveloperMode;
            try
            {
                OptimumConfig.IgnoreJsonLineInfoEnabled = true;

                // Aggressive RAM (2) + DeveloperMode off -> inherited JObject omits LineInfo
                OptimumConfig.SetClientJsonLineInfoState(2, false);
                object childAgg = Activator.CreateInstance(blockType)!;
                JObject childJsonAgg = OptimumApiBridge.ParseJsonObject("{\n  \"inheritFrom\": \"blocktypes/mid\",\n  \"code\": \"child\"\n}");
                createBasetype.Invoke(childAgg, [api, "blocktypes/child.json", "game", childJsonAgg]);
                JObject mergedAgg = (JObject)jsonObjectField.GetValue(childAgg)!;

                Assert.Equal(2.5, (double)mergedAgg["resistance"]!);
                Assert.Equal(1, (int)mergedAgg["nested"]!["a"]!);
                Assert.Equal(20, (int)mergedAgg["nested"]!["b"]!);
                Assert.False(((IJsonLineInfo)mergedAgg).HasLineInfo());
                Assert.False(((IJsonLineInfo)mergedAgg["nested"]!).HasLineInfo());

                // DeveloperMode on -> inherited JObject keeps LineInfo
                OptimumConfig.SetClientJsonLineInfoState(2, true);
                object childDev = Activator.CreateInstance(blockType)!;
                JObject childJsonDev = OptimumApiBridge.ParseJsonObject("{\n  \"inheritFrom\": \"blocktypes/mid\",\n  \"code\": \"child\"\n}");
                createBasetype.Invoke(childDev, [api, "blocktypes/child.json", "game", childJsonDev]);
                JObject mergedDev = (JObject)jsonObjectField.GetValue(childDev)!;

                Assert.True(((IJsonLineInfo)mergedDev).HasLineInfo());
                Assert.True(((IJsonLineInfo)mergedDev["nested"]!).HasLineInfo());
            }
            finally
            {
                OptimumConfig.IgnoreJsonLineInfoEnabled = origToggle;
                OptimumConfig.SetClientJsonLineInfoState(origRam, origDev);
            }
        });
    }

    [Fact]
    public void ShippedTreeGenBranchAndTrunk_InheritFromCopiesEveryPublicFieldExceptInheritAndHonorsSkip()
    {
        WithPatchedVSEssentials((asm, _) =>
        {
            Type branchType = asm.GetType("Vintagestory.ServerMods.NoObf.TreeGenBranch")!;
            Type trunkType = asm.GetType("Vintagestory.ServerMods.NoObf.TreeGenTrunk")!;
            Type inheritanceType = asm.GetType("Vintagestory.ServerMods.NoObf.Inheritance")!;

            MethodInfo branchInherit = branchType.GetMethod("InheritFrom", [branchType, typeof(string[])])!;
            MethodInfo trunkInherit = trunkType.GetMethod("InheritFrom", [trunkType, typeof(string[])])!;

            // 1. Complete field coverage check on TreeGenTrunk (which also inherits all TreeGenBranch fields)
            object parentTrunk = Activator.CreateInstance(trunkType)!;
            object childTrunk = Activator.CreateInstance(trunkType)!;
            object childOriginalInherit = Activator.CreateInstance(inheritanceType)!;
            object parentOriginalInherit = Activator.CreateInstance(inheritanceType)!;

            FieldInfo[] allTrunkFields = trunkType.GetFields(BindingFlags.Public | BindingFlags.Instance);
            int seed = 1;
            var expectedValues = new Dictionary<string, object?>();
            foreach (FieldInfo field in allTrunkFields)
            {
                if (field.Name == "inherit")
                {
                    field.SetValue(parentTrunk, parentOriginalInherit);
                    field.SetValue(childTrunk, childOriginalInherit);
                    continue;
                }

                object val = CreateDistinctValue(field.FieldType, seed++);
                field.SetValue(parentTrunk, val);
                expectedValues[field.Name] = val;
            }

            // Null skip must copy every field except "inherit" without throwing
            trunkInherit.Invoke(childTrunk, [parentTrunk, null]);
            foreach (FieldInfo field in allTrunkFields)
            {
                if (field.Name == "inherit")
                {
                    Assert.Same(childOriginalInherit, field.GetValue(childTrunk));
                }
                else
                {
                    Assert.Equal(expectedValues[field.Name], field.GetValue(childTrunk));
                }
            }

            // 2. Skip filter & null entry inside skip array
            object partialChild = Activator.CreateInstance(trunkType)!;
            FieldInfo dxField = trunkType.GetField("dx")!;
            FieldInfo widthlossField = branchType.GetField("widthloss")!;
            FieldInfo branchQtyField = branchType.GetField("branchQuantity")!;
            FieldInfo dzField = trunkType.GetField("dz")!;

            dxField.SetValue(partialChild, 0.123f);
            widthlossField.SetValue(partialChild, 0.456f);
            NatFloat keptQty = NatFloat.createUniform(99f, 0f);
            branchQtyField.SetValue(partialChild, keptQty);

            trunkInherit.Invoke(partialChild, [parentTrunk, new string[] { null!, "dx", "widthloss", "branchQuantity" }]);
            Assert.Equal(0.123f, (float)dxField.GetValue(partialChild)!);
            Assert.Equal(0.456f, (float)widthlossField.GetValue(partialChild)!);
            Assert.Same(keptQty, branchQtyField.GetValue(partialChild));
            Assert.Equal(expectedValues["dz"], dzField.GetValue(partialChild));

            // 3. Direct TreeGenBranch.InheritFrom + null parent guard
            object parentBranch = Activator.CreateInstance(branchType)!;
            object childBranch = Activator.CreateInstance(branchType)!;
            FieldInfo widthMulField = branchType.GetField("widthMultiplier")!;
            widthMulField.SetValue(parentBranch, 3.75f);
            widthMulField.SetValue(childBranch, 1.25f);

            branchInherit.Invoke(childBranch, [null, null]);
            Assert.Equal(1.25f, (float)widthMulField.GetValue(childBranch)!);

            branchInherit.Invoke(childBranch, [parentBranch, Array.Empty<string>()]);
            Assert.Equal(3.75f, (float)widthMulField.GetValue(childBranch)!);

            trunkInherit.Invoke(partialChild, [null, null]);
            Assert.Equal(0.123f, (float)dxField.GetValue(partialChild)!);
        });
    }

    private static object CreateDistinctValue(Type fieldType, int seed)
    {
        if (fieldType == typeof(float)) return 10f + seed * 0.25f;
        if (fieldType == typeof(int)) return 100 + seed;
        if (fieldType == typeof(bool)) return true;
        if (fieldType == typeof(NatFloat)) return NatFloat.createUniform(seed + 1f, 0.1f);
        if (fieldType == typeof(EvolvingNatFloat)) return EvolvingNatFloat.createIdentical(seed + 2f);
        throw new NotSupportedException($"Unexpected TreeGen field type: {fieldType.FullName}");
    }

    private static List<string> CalledMethodNames(MethodDefinition method)
    {
        return method.Body.Instructions
            .Where(i => i.OpCode.Code is Code.Call or Code.Callvirt or Code.Newobj && i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name)
            .ToList();
    }

    private static HashSet<string> ReferencedTypeNames(MethodDefinition method)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (VariableDefinition v in method.Body.Variables)
        {
            names.Add(v.VariableType.FullName);
        }
        foreach (Instruction ins in method.Body.Instructions)
        {
            if (ins.Operand is MemberReference mr && mr.DeclaringType != null)
            {
                names.Add(mr.DeclaringType.FullName);
            }
        }
        return names;
    }

    private static ICoreAPI CreateFakeCoreApi(
        EnumAppSide side,
        ITreeAttribute worldConfig,
        Dictionary<AssetLocation, FakeAsset> assets,
        List<IAsset> patchAssets,
        Dictionary<(string Domain, string Path), int> getManyCalls,
        List<string> errors)
    {
        ILogger logger = CreateProxy<ILogger>((method, args) =>
        {
            if (method.Name == "Error" && args is { Length: > 0 })
            {
                errors.Add(args[0]?.ToString() ?? string.Empty);
            }
            return null;
        });

        IWorldAccessor world = CreateProxy<IWorldAccessor>((method, _) => method.Name switch
        {
            "get_Config" => worldConfig,
            "get_Logger" => logger,
            _ => null,
        });

        IModLoader modLoader = CreateProxy<IModLoader>((method, _) => method.Name switch
        {
            "get_Mods" => Array.Empty<Mod>(),
            _ => null,
        });

        IAssetManager assetManager = CreateProxy<IAssetManager>((method, args) =>
        {
            if (method.Name == "GetMany" && args != null)
            {
                string pathBegins = (string)args[0]!;
                string? domain = args.Length > 1 ? (string?)args[1] : null;
                if (pathBegins == "patches/" && domain == null)
                {
                    return new List<IAsset>(patchAssets);
                }
                var key = (domain ?? "game", pathBegins);
                getManyCalls[key] = getManyCalls.TryGetValue(key, out int count) ? count + 1 : 1;
                return assets.Values
                    .Where(a => (domain == null || a.Location.Domain == domain) && a.Location.Path.StartsWith(pathBegins, StringComparison.Ordinal))
                    .Cast<IAsset>()
                    .ToList();
            }
            if (method.Name == "TryGet" && args is { Length: >= 1 } && args[0] is AssetLocation loc)
            {
                return assets.TryGetValue(loc, out FakeAsset? found) ? found : null;
            }
            return null;
        });

        return CreateProxy<ICoreAPI>((method, _) => method.Name switch
        {
            "get_Side" => side,
            "get_World" => world,
            "get_Logger" => logger,
            "get_ModLoader" => modLoader,
            "get_Assets" => assetManager,
            _ => null,
        });
    }

    private static T CreateProxy<T>(System.Func<MethodInfo, object?[]?, object?> handler) where T : class
    {
        object proxy = DispatchProxy.Create<T, FuncDispatchProxy>()!;
        ((FuncDispatchProxy)proxy).Handler = handler;
        return (T)proxy;
    }

    public class FuncDispatchProxy : DispatchProxy
    {
        internal System.Func<MethodInfo, object?[]?, object?>? Handler;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null) return null;
            object? result = Handler?.Invoke(targetMethod, args);
            if (result == null && targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void))
            {
                return Activator.CreateInstance(targetMethod.ReturnType);
            }
            return result;
        }
    }

    private sealed class PartialWriteThrowingToken : JValue
    {
        public PartialWriteThrowingToken() : base("partial") { }

        public override void WriteTo(JsonWriter writer, params JsonConverter[] converters)
        {
            writer.WriteValue("partial-unflushed-prefix");
            throw new InvalidOperationException("Simulated mid-WriteTo failure");
        }
    }

    private sealed class FakeAsset : IAsset
    {
        private byte[] data;

        public FakeAsset(AssetLocation location, string json)
        {
            Location = location;
            data = Encoding.UTF8.GetBytes(json);
        }

        public bool ThrowOnDataSet { get; set; }
        public string Name => Location.GetName();
        public byte[] Data
        {
            get => data;
            set
            {
                if (ThrowOnDataSet)
                {
                    throw new InvalidOperationException("Simulated serialization write failure");
                }
                data = value;
            }
        }
        public AssetLocation Location { get; }
        public IAssetOrigin Origin { get; set; } = null!;
        public bool IsPatched { get; set; }

        public bool IsLoaded() => true;
        public T ToObject<T>(JsonSerializerSettings? settings = null) =>
            JsonConvert.DeserializeObject<T>(ToText(), settings)!;
        public string ToText() => Encoding.UTF8.GetString(data);
        public BitmapRef ToBitmap(Vintagestory.API.Client.ICoreClientAPI capi) => throw new NotSupportedException();
    }

    private sealed class PatchedModLoadContext : AssemblyLoadContext
    {
        private readonly string modName;
        private readonly string patchedPath;
        private readonly string libDir;

        public PatchedModLoadContext(string modName, string patchedPath, string libDir) : base(isCollectible: true)
        {
            this.modName = modName;
            this.patchedPath = patchedPath;
            this.libDir = libDir;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            if (string.Equals(assemblyName.Name, modName, StringComparison.OrdinalIgnoreCase))
            {
                return LoadFromAssemblyPath(patchedPath);
            }

            try
            {
                return Default.LoadFromAssemblyName(assemblyName);
            }
            catch (FileNotFoundException)
            {
                string libCandidate = Path.Combine(libDir, $"{assemblyName.Name}.dll");
                return File.Exists(libCandidate) ? LoadFromAssemblyPath(libCandidate) : null;
            }
        }
    }
}
