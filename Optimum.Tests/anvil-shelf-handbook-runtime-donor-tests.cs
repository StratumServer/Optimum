#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Newtonsoft.Json.Linq;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// Issue #835: verifies that BlockAnvil prewarming, BlockShelf zero-alloc interaction help,
/// CollectibleBehaviorHandbookTextAndExtraInfo category/grid-recipe caches, and GuiElementFlatList
/// visible-index viewport jumping are shipped in ModPatcher's runtime-patched VSSurvivalMod.dll
/// and preserve vanilla parity.
/// </summary>
[Collection("GUI metrics")]
public sealed class AnvilShelfHandbookRuntimeDonorTests
{
    private static string RepoRoot()
    {
        return Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(PatchReader.FindRepositoryFile("Optimum.Patcher/mod-patcher.cs"))!,
            ".."));
    }

    private static string? TryFindPatchedSurvivalDll()
    {
        string candidate = Path.Combine(RepoRoot(), ".build", "runtime-mods", "VSSurvivalMod.dll");
        return File.Exists(candidate) ? candidate : null;
    }

    private static readonly Lazy<Assembly?> ShippedSurvivalAssembly = new(() =>
    {
        string? dllPath = TryFindPatchedSurvivalDll();
        if (dllPath == null) return null;
        var alc = new PatchedSurvivalLoadContext(dllPath);
        return alc.LoadFromAssemblyPath(dllPath);
    });

    [Fact]
    public void ShippedVSSurvivalModDll_ContainsAllAnvilShelfAndHandbookRuntimeOptimizations()
    {
        string? dllPath = TryFindPatchedSurvivalDll();
        if (dllPath == null)
        {
            return;
        }

        using var asm = AssemblyDefinition.ReadAssembly(dllPath);
        ModuleDefinition mod = asm.MainModule;

        // Helper types injected into VSSurvivalMod.
        Assert.NotNull(mod.GetType("Vintagestory.GameContent.OptimumAnvilInteractionCallbacks"));
        Assert.NotNull(mod.GetType("Vintagestory.GameContent.OptimumShelfInteractionCallbacks"));
        Assert.NotNull(mod.GetType("Vintagestory.GameContent.OptimumHandbookCategoryCache"));
        Assert.NotNull(mod.GetType("Vintagestory.GameContent.OptimumHandbookGridRecipeCache"));
        Assert.NotNull(mod.GetType("Vintagestory.GameContent.OptimumHandbookDetailOpener"));

        // 1. BlockAnvil: single-pass prewarm, cached interaction key, per-API ObjectCache guard, no static mutable state.
        TypeDefinition? anvil = mod.GetType("Vintagestory.GameContent.BlockAnvil");
        Assert.NotNull(anvil);
        Assert.Contains(anvil!.Fields, f => f.Name == "optimumInteractionCacheKey");
        Assert.Contains(anvil.Methods, m => m.Name == "PrewarmAnvilInteractions" && m.Parameters.Count == 1);
        Assert.Contains(anvil.Methods, m => m.Name == "BuildInteractions" && m.Parameters.Count == 3);
        Assert.DoesNotContain(anvil.Fields, f => f.Name == "s_prewarmed" || f.Name == "s_prewarmLock");

        MethodDefinition anvilLoaded = anvil.Methods.Single(m => m.Name == "OnLoaded" && m.Parameters.Count == 1);
        Assert.Contains(anvilLoaded.Body.Instructions, i => i.Operand is string s && s == "optimumAnvilPrewarmHooked");
        Assert.Contains(anvilLoaded.Body.Instructions, i => i.Operand is MethodReference mr && mr.FullName.Contains("add_LevelFinalize"));

        MethodDefinition anvilHelp = anvil.Methods.Single(m => m.Name == "GetPlacedBlockInteractionHelp" && m.Parameters.Count == 3);
        Assert.Contains(anvilHelp.Body.Instructions, i => i.Operand is MethodReference mr && mr.Name == "PrewarmAnvilInteractions");

        // 2. BlockShelf: zero-LINQ callbacks via OptimumShelfInteractionCallbacks, zero-copy fast return.
        TypeDefinition? shelf = mod.GetType("Vintagestory.GameContent.BlockShelf");
        Assert.NotNull(shelf);
        MethodDefinition shelfLoaded = shelf!.Methods.Single(m => m.Name == "OnLoaded" && m.Parameters.Count == 1);
        Assert.Contains(shelfLoaded.Body.Instructions, i => i.Operand is MethodReference mr && mr.DeclaringType.Name == "OptimumShelfInteractionCallbacks");
        Assert.DoesNotContain(shelfLoaded.Body.Instructions, i => i.Operand is MethodReference mr && mr.DeclaringType.FullName == "System.Linq.Enumerable");

        TypeDefinition shelfCallbacks = mod.GetType("Vintagestory.GameContent.OptimumShelfInteractionCallbacks")!;
        foreach (MethodDefinition cb in shelfCallbacks.Methods.Where(m => m.HasBody))
        {
            Assert.DoesNotContain(cb.Body.Instructions, i => i.Operand is MethodReference mr && mr.DeclaringType.FullName == "System.Linq.Enumerable");
        }

        // 3. CollectibleBehaviorHandbookTextAndExtraInfo: category & grid recipe caches + detail opener.
        TypeDefinition? handbook = mod.GetType("Vintagestory.GameContent.CollectibleBehaviorHandbookTextAndExtraInfo");
        Assert.NotNull(handbook);
        Assert.Contains(handbook!.Methods, m => m.Name == "getOrCreateHandbookCategoryCache" && m.Parameters.Count == 2);
        Assert.Contains(handbook.Methods, m => m.Name == "getOrCreateGridRecipesByOutput" && m.Parameters.Count == 1);
        Assert.Contains(handbook.Methods, m => m.Name == "addGridRecipeCandidate" && m.Parameters.Count == 4);

        MethodDefinition getInfo = handbook.Methods.Single(m => m.Name == "GetHandbookInfo" && m.Parameters.Count == 4);
        Assert.Contains(getInfo.Body.Instructions, i => i.Operand is MethodReference mr && mr.Name == "getOrCreateHandbookCategoryCache");

        MethodDefinition obtainedThrough = handbook.Methods.Single(m => m.Name == "addObtainedThroughInfo" && m.Parameters.Count == 7);
        Assert.Contains(obtainedThrough.Body.Instructions, i => i.Operand is MethodReference mr && mr.Name == "getOrCreateHandbookCategoryCache");
        Assert.Contains(obtainedThrough.Body.Instructions, i => i.Operand is MethodReference mr && mr.DeclaringType.Name == "OptimumHandbookDetailOpener");

        MethodDefinition createdBy = handbook.Methods.Single(m => m.Name == "addCreatedByInfo" && m.Parameters.Count == 11);
        Assert.Contains(createdBy.Body.Instructions, i => i.Operand is MethodReference mr && mr.Name == "getOrCreateGridRecipesByOutput");

        // 4. GuiElementFlatList: visibleIndices + EnsureVisibleIndices + no LINQ in CalcTotalHeight.
        TypeDefinition? flatList = mod.GetType("Vintagestory.GameContent.GuiElementFlatList");
        Assert.NotNull(flatList);
        Assert.Contains(flatList!.Fields, f => f.Name == "visibleIndices");
        Assert.Contains(flatList.Fields, f => f.Name == "lastElementsRef");
        Assert.Contains(flatList.Fields, f => f.Name == "lastElementsCount");
        Assert.Contains(flatList.Methods, m => m.Name == "EnsureVisibleIndices" && m.Parameters.Count == 0);

        MethodDefinition calcHeight = flatList.Methods.Single(m => m.Name == "CalcTotalHeight" && m.Parameters.Count == 0);
        Assert.DoesNotContain(calcHeight.Body.Instructions, i => i.Operand is MethodReference mr && mr.DeclaringType.FullName == "System.Linq.Enumerable");

        foreach (string methodName in new[] { "OnMouseUpOnElement", "EachVisibleElem", "RenderInteractiveElements" })
        {
            MethodDefinition method = flatList.Methods.Single(m => m.Name == methodName);
            Assert.Contains(method.Body.Instructions, i => i.Operand is MethodReference mr && mr.Name == "EnsureVisibleIndices");
        }
    }

    [Fact]
    public void AssembledRuntimeDonor_BlockAnvil_PrewarmsOncePerSessionHandlesErrorsAndAvoidsPerFrameCopy()
    {
        Assembly? asm = ShippedSurvivalAssembly.Value;
        if (asm == null)
        {
            return;
        }

        Type anvilType = asm.GetType("Vintagestory.GameContent.BlockAnvil", throwOnError: true)!;
        Type coreSystemType = asm.GetType("Vintagestory.GameContent.SurvivalCoreSystem", throwOnError: true)!;
        Type workableIface = asm.GetType("Vintagestory.GameContent.IAnvilWorkable", throwOnError: true)!;
        Type hammerType = asm.GetType("Vintagestory.GameContent.ItemHammer", throwOnError: true)!;

        // Build SurvivalCoreSystem.metalsByCode with copper (tier 1) and steel (tier 4).
        object coreSystem = RuntimeHelpers.GetUninitializedObject(coreSystemType);
        var metals = new Dictionary<string, MetalPropertyVariant>
        {
            ["copper"] = new MetalPropertyVariant { Tier = 1 },
            ["steel"] = new MetalPropertyVariant { Tier = 4 },
        };
        coreSystemType.GetField("metalsByCode")!.SetValue(coreSystem, metals);

        // Build hammer item and two IAnvilWorkable items (one normal tier 3, one throwing in GetRequiredAnvilTier).
        Item hammer = (Item)RuntimeHelpers.GetUninitializedObject(hammerType);
        hammer.Code = new AssetLocation("game", "hammer-copper");
        hammer.CollectibleBehaviors = Array.Empty<CollectibleBehavior>();

        Item normalWorkable = CreateWorkableItem(workableIface, "ingot-iron", requiredTier: 3, throwOnTier: false);
        Item throwingWorkable = CreateWorkableItem(workableIface, "ingot-broken", requiredTier: 0, throwOnTier: true);

        var items = new List<Item> { hammer, normalWorkable, throwingWorkable };

        int levelFinalizeSubscribers = 0;
        Action? levelFinalizeHandlers = null;
        var cache = new Dictionary<string, object>();

        IClientEventAPI eventApi = HighImpactBugFixRegressionTests.StubProxy<IClientEventAPI>.Create((method, args) =>
        {
            if (method.Name == "add_LevelFinalize" && args[0] is Action handler)
            {
                levelFinalizeSubscribers++;
                levelFinalizeHandlers += handler;
            }
            return null!;
        });
        IClientWorldAccessor world = HighImpactBugFixRegressionTests.StubProxy<IClientWorldAccessor>.Create((method, _) => method.Name switch
        {
            "get_Items" => items,
            _ => null!,
        });
        IModLoader modLoader = HighImpactBugFixRegressionTests.StubProxy<IModLoader>.Create((method, _) =>
            method.Name == "GetModSystem" && method.IsGenericMethod ? coreSystem : null!);
        ICoreClientAPI capi = HighImpactBugFixRegressionTests.StubProxy<ICoreClientAPI>.Create((method, _) => method.Name switch
        {
            "get_Side" => EnumAppSide.Client,
            "get_ObjectCache" => cache,
            "get_Event" => eventApi,
            "get_World" => world,
            "get_ModLoader" => modLoader,
            _ => null!,
        });

        // Calling OnLoaded on two anvil variants must subscribe LevelFinalize only once.
        FieldInfo apiField = typeof(CollectibleObject).GetField("api", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Block copperAnvil = (Block)Activator.CreateInstance(anvilType)!;
        copperAnvil.Code = new AssetLocation("game", "anvil-copper");
        copperAnvil.Variant = new Vintagestory.API.Util.RelaxedReadOnlyDictionary<string, string>(new Dictionary<string, string> { ["metal"] = "copper" });
        copperAnvil.BlockBehaviors = Array.Empty<BlockBehavior>();
        apiField.SetValue(copperAnvil, capi);
        copperAnvil.OnLoaded(capi);

        Block steelAnvil = (Block)Activator.CreateInstance(anvilType)!;
        steelAnvil.Code = new AssetLocation("game", "anvil-steel");
        steelAnvil.Variant = new Vintagestory.API.Util.RelaxedReadOnlyDictionary<string, string>(new Dictionary<string, string> { ["metal"] = "steel" });
        steelAnvil.BlockBehaviors = Array.Empty<BlockBehavior>();
        apiField.SetValue(steelAnvil, capi);
        steelAnvil.OnLoaded(capi);

        Assert.Equal(1, levelFinalizeSubscribers);
        Assert.False(cache.ContainsKey("optimumAnvilInteractionsPrewarmed"));

        // Firing LevelFinalize prewarms tiers 0..10 in a single pass.
        levelFinalizeHandlers?.Invoke();

        Assert.True(cache.ContainsKey("optimumAnvilInteractionsPrewarmed"));
        for (int t = 0; t <= 10; t++)
        {
            Assert.True(cache.ContainsKey("anvilBlockInteractions" + t), $"Missing prewarmed tier {t}");
        }

        var tier1 = (WorldInteraction[])cache["anvilBlockInteractions1"];
        var tier4 = (WorldInteraction[])cache["anvilBlockInteractions4"];
        // Tier 1 gets only the throwing item (defaulted to tier 0), NOT the tier-3 iron ingot.
        Assert.Single(tier1[1].Itemstacks);
        Assert.Equal("game:ingot-broken", tier1[1].Itemstacks[0].Collectible.Code.ToString());
        // Tier 4 gets both the tier-3 iron ingot and the defaulted tier-0 item.
        Assert.Equal(2, tier4[1].Itemstacks.Length);
        // Both get the copper hammer.
        Assert.Single(tier1[2].Itemstacks);
        Assert.Equal("game:hammer-copper", tier1[2].Itemstacks[0].Collectible.Code.ToString());

        // GetPlacedBlockInteractionHelp returns the exact cached array when base has no extra interactions.
        WorldInteraction[] help1 = copperAnvil.GetPlacedBlockInteractionHelp(world, new BlockSelection(), null!);
        Assert.Same(tier1, help1);

        // Second client session (fresh ObjectCache) has no stale static state from the first session.
        var cache2 = new Dictionary<string, object>();
        int sub2 = 0;
        IClientEventAPI eventApi2 = HighImpactBugFixRegressionTests.StubProxy<IClientEventAPI>.Create((method, _) =>
        {
            if (method.Name == "add_LevelFinalize") sub2++;
            return null!;
        });
        ICoreClientAPI capi2 = HighImpactBugFixRegressionTests.StubProxy<ICoreClientAPI>.Create((method, _) => method.Name switch
        {
            "get_Side" => EnumAppSide.Client,
            "get_ObjectCache" => cache2,
            "get_Event" => eventApi2,
            "get_World" => world,
            "get_ModLoader" => modLoader,
            _ => null!,
        });
        Block secondSessionAnvil = (Block)Activator.CreateInstance(anvilType)!;
        secondSessionAnvil.Code = new AssetLocation("game", "anvil-copper");
        secondSessionAnvil.Variant = new Vintagestory.API.Util.RelaxedReadOnlyDictionary<string, string>(new Dictionary<string, string> { ["metal"] = "copper" });
        secondSessionAnvil.BlockBehaviors = Array.Empty<BlockBehavior>();
        secondSessionAnvil.OnLoaded(capi2);
        Assert.Equal(1, sub2);
    }

    [Fact]
    public void AssembledRuntimeDonor_BlockShelf_MatchesVanillaForCrockPotAndEmptyWithoutAllocating()
    {
        Assembly? asm = ShippedSurvivalAssembly.Value;
        if (asm == null)
        {
            return;
        }

        Type shelfType = asm.GetType("Vintagestory.GameContent.BlockShelf", throwOnError: true)!;
        Type beShelfType = asm.GetType("Vintagestory.GameContent.BlockEntityShelf", throwOnError: true)!;
        Type crockType = asm.GetType("Vintagestory.GameContent.BlockCrock", throwOnError: true)!;
        Type potType = asm.GetType("Vintagestory.GameContent.BlockCookedContainer", throwOnError: true)!;

        var bowl = new DummyItem("bowl-burned", """{ "mealContainer": true, "shelvable": true }""");
        var beeswax = new DummyItem("beeswax", """{ "canSealCrock": true }""");
        var cheese = new DummyItem("cheese", """{ "shelvable": true }""");

        Block crockBlock = (Block)RuntimeHelpers.GetUninitializedObject(crockType);
        crockBlock.Code = new AssetLocation("game", "crock-burned");
        crockBlock.Attributes = new JsonObject(JToken.Parse("""{ "shelvable": true }"""));
        crockBlock.CollectibleBehaviors = Array.Empty<CollectibleBehavior>();

        Block potBlock = (Block)RuntimeHelpers.GetUninitializedObject(potType);
        potBlock.Code = new AssetLocation("game", "claypot-cooked");
        potBlock.Attributes = new JsonObject(JToken.Parse("""{ "shelvable": true }"""));
        potBlock.CollectibleBehaviors = Array.Empty<CollectibleBehavior>();

        var collectibles = new List<CollectibleObject> { bowl, beeswax, cheese };
        BlockEntity? activeShelfBe = null;

        IBlockAccessor blockAccessor = HighImpactBugFixRegressionTests.StubProxy<IBlockAccessor>.Create((method, _) =>
            method.Name == "GetBlockEntity" ? activeShelfBe! : null!);
        ILandClaimAPI claims = HighImpactBugFixRegressionTests.StubProxy<ILandClaimAPI>.Create((method, _) =>
            method.Name == "TestAccess" ? EnumWorldAccessResponse.Granted : null!);
        IWorldAccessor world = HighImpactBugFixRegressionTests.StubProxy<IWorldAccessor>.Create((method, _) => method.Name switch
        {
            "get_Collectibles" => collectibles,
            "get_BlockAccessor" => blockAccessor,
            "get_Claims" => claims,
            _ => null!,
        });
        var cache = new Dictionary<string, object>();
        ICoreAPI api = HighImpactBugFixRegressionTests.StubProxy<ICoreAPI>.Create((method, _) => method.Name switch
        {
            "get_Side" => EnumAppSide.Client,
            "get_ObjectCache" => cache,
            "get_World" => world,
            _ => null!,
        });

        Block shelf = (Block)Activator.CreateInstance(shelfType)!;
        shelf.Code = new AssetLocation("game", "shelf-oak");
        shelf.BlockBehaviors = Array.Empty<BlockBehavior>();
        shelf.OnLoaded(api);

        var interactions = (WorldInteraction[])cache["shelfInteractions"];
        Assert.Equal(4, interactions.Length);

        // Fast return avoids per-frame array allocation when base has no extra interactions.
        var selection = new BlockSelection { Position = new BlockPos(1, 2, 3, 0), SelectionBoxIndex = 0 };
        WorldInteraction[] help = shelf.GetPlacedBlockInteractionHelp(world, selection, null!);
        Assert.Same(interactions, help);

        // Case 1: Shelf holds a BlockCrock (inherits BlockCookedContainerBase) -> BOTH bowl and beeswax match use!
        BlockEntity crockShelfBe = (BlockEntity)Activator.CreateInstance(beShelfType)!;
        var crockInv = (InventoryBase)beShelfType.GetProperty("Inventory")!.GetValue(crockShelfBe)!;
        crockInv[0].Itemstack = new ItemStack(crockBlock);
        activeShelfBe = crockShelfBe;

        ItemStack[]? crockUse = interactions[0].GetMatchingStacks(interactions[0], selection, null);
        Assert.NotNull(crockUse);
        Assert.Equal(2, crockUse!.Length);
        Assert.Contains(crockUse, s => s.Collectible == bowl);
        Assert.Contains(crockUse, s => s.Collectible == beeswax);
        // Slot 1 in same quadrant is still free, so shift-place applies and non-shift-place does not.
        Assert.Null(interactions[1].GetMatchingStacks(interactions[1], selection, null));
        Assert.NotNull(interactions[2].GetMatchingStacks(interactions[2], selection, null));

        // Case 2: Shelf holds a cooking pot (BlockCookedContainer, NOT BlockCrock) -> ONLY meal containers match use!
        BlockEntity potShelfBe = (BlockEntity)Activator.CreateInstance(beShelfType)!;
        var potInv = (InventoryBase)beShelfType.GetProperty("Inventory")!.GetValue(potShelfBe)!;
        potInv[0].Itemstack = new ItemStack(potBlock);
        activeShelfBe = potShelfBe;

        ItemStack[]? potUse = interactions[0].GetMatchingStacks(interactions[0], selection, null);
        Assert.NotNull(potUse);
        Assert.Single(potUse!);
        Assert.Same(bowl, potUse[0].Collectible);

        // Case 3: Empty shelf -> use is null, non-shift place returns shelvable stacks, shift place is null.
        BlockEntity emptyShelfBe = (BlockEntity)Activator.CreateInstance(beShelfType)!;
        activeShelfBe = emptyShelfBe;

        Assert.Null(interactions[0].GetMatchingStacks(interactions[0], selection, null));
        ItemStack[]? emptyPlace = interactions[1].GetMatchingStacks(interactions[1], selection, null);
        Assert.NotNull(emptyPlace);
        Assert.Equal(2, emptyPlace!.Length); // bowl + cheese (shelvable)
        Assert.Null(interactions[2].GetMatchingStacks(interactions[2], selection, null));
    }

    [Fact]
    public void AssembledRuntimeDonor_HandbookCaches_SeparateClassIdsAndInvalidateWhenInputsChange()
    {
        Assembly? asm = ShippedSurvivalAssembly.Value;
        if (asm == null)
        {
            return;
        }

        Type behaviorType = asm.GetType("Vintagestory.GameContent.CollectibleBehaviorHandbookTextAndExtraInfo", throwOnError: true)!;
        MethodInfo getCategoryCache = behaviorType.GetMethod("getOrCreateHandbookCategoryCache", BindingFlags.Static | BindingFlags.NonPublic)!;
        MethodInfo getGridCache = behaviorType.GetMethod("getOrCreateGridRecipesByOutput", BindingFlags.Static | BindingFlags.NonPublic)!;

        // Block ID 42 and Item ID 42 share numeric Id but differ in EnumItemClass.
        var droppedBlock = new DummyBlock("stone-granite", id: 42);
        var droppedItem = new DummyItem("flint", id: 42);
        var sourceBlock = new DropStubBlock("ore-granite", id: 100, new[]
        {
            new BlockDropItemStack { ResolvedItemstack = new ItemStack(droppedBlock) },
            new BlockDropItemStack { ResolvedItemstack = new ItemStack(droppedItem) },
        });
        var stacksA = new[] { new ItemStack(sourceBlock) };
        var stacksB = new[] { new ItemStack(droppedBlock) };

        var recipes = new List<GridRecipe>
        {
            new GridRecipe
            {
                ShowInCreatedBy = true,
                Output = new CraftingRecipeIngredient { ResolvedItemStack = new ItemStack(droppedItem) },
                ResolvedIngredients = Array.Empty<CraftingRecipeIngredient>(),
            },
            new GridRecipe
            {
                ShowInCreatedBy = false,
                Output = new CraftingRecipeIngredient { ResolvedItemStack = new ItemStack(droppedBlock) },
                ResolvedIngredients = Array.Empty<CraftingRecipeIngredient>(),
            },
        };

        var cache = new Dictionary<string, object>();
        IClientWorldAccessor world = HighImpactBugFixRegressionTests.StubProxy<IClientWorldAccessor>.Create((method, _) => method.Name switch
        {
            "get_GridRecipes" => recipes,
            _ => null!,
        });
        ICoreClientAPI capi = HighImpactBugFixRegressionTests.StubProxy<ICoreClientAPI>.Create((method, _) => method.Name switch
        {
            "get_ObjectCache" => cache,
            "get_World" => world,
            _ => null!,
        });

        object cat1 = getCategoryCache.Invoke(null, new object[] { capi, stacksA })!;
        object cat2 = getCategoryCache.Invoke(null, new object[] { capi, stacksA })!;
        Assert.Same(cat1, cat2);

        var breakMap = (Dictionary<long, List<KeyValuePair<ItemStack, ItemStack>>>)cat1.GetType().GetField("BreakBlocksByDroppedId")!.GetValue(cat1)!;
        long blockKey = ((long)(int)EnumItemClass.Block << 32) | 42u;
        long itemKey = ((long)(int)EnumItemClass.Item << 32) | 42u;
        Assert.True(breakMap.ContainsKey(blockKey));
        Assert.True(breakMap.ContainsKey(itemKey));
        Assert.Single(breakMap[blockKey]);
        Assert.Single(breakMap[itemKey]);

        // Passing a different allStacks array must rebuild instead of returning stale entries.
        object cat3 = getCategoryCache.Invoke(null, new object[] { capi, stacksB })!;
        Assert.NotSame(cat1, cat3);

        // Grid recipe index includes ShowInCreatedBy=true output, excludes ShowInCreatedBy=false, and rebuilds on count change.
        var grid1 = (Dictionary<long, List<GridRecipe>>)getGridCache.Invoke(null, new object[] { capi })!;
        var grid2 = (Dictionary<long, List<GridRecipe>>)getGridCache.Invoke(null, new object[] { capi })!;
        Assert.Same(grid1, grid2);
        Assert.True(grid1.ContainsKey(itemKey));
        Assert.False(grid1.ContainsKey(blockKey));

        recipes.Add(new GridRecipe
        {
            ShowInCreatedBy = true,
            Output = new CraftingRecipeIngredient { ResolvedItemStack = new ItemStack(droppedBlock) },
            ResolvedIngredients = Array.Empty<CraftingRecipeIngredient>(),
        });
        var grid3 = (Dictionary<long, List<GridRecipe>>)getGridCache.Invoke(null, new object[] { capi })!;
        Assert.NotSame(grid1, grid3);
        Assert.True(grid3.ContainsKey(blockKey));
    }

    [Fact]
    public void AssembledRuntimeDonor_GuiElementFlatList_RendersOnlyViewportClicksExactIndexAndHandlesAllHidden()
    {
        Assembly? asm = ShippedSurvivalAssembly.Value;
        if (asm == null)
        {
            return;
        }

        Type flatListType = asm.GetType("Vintagestory.GameContent.GuiElementFlatList", throwOnError: true)!;
        Type flatItemIface = asm.GetType("Vintagestory.GameContent.IFlatListItem", throwOnError: true)!;

        // Create 1,000 items where every even index is visible (500 visible rows).
        IList elements = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(flatItemIface))!;
        int renderCount = 0;
        int visibleChecks = 0;
        var visibleFlags = new bool[1000];
        for (int i = 0; i < 1000; i++)
        {
            int idx = i;
            visibleFlags[i] = (i % 2 == 0);
            elements.Add(CreateFlatListItem(flatItemIface, () =>
            {
                visibleChecks++;
                return visibleFlags[idx];
            }, () => renderCount++));
        }

        int clickedIndex = -1;
        int mouseX = 50;
        int mouseY = 120;

        IInputAPI inputApi = HighImpactBugFixRegressionTests.StubProxy<IInputAPI>.Create((method, _) => method.Name switch
        {
            "get_MouseX" => mouseX,
            "get_MouseY" => mouseY,
            _ => null!,
        });
        IRenderAPI renderApi = HighImpactBugFixRegressionTests.StubProxy<IRenderAPI>.Create((_, _) => null!);
        IGuiAPI guiApi = HighImpactBugFixRegressionTests.StubProxy<IGuiAPI>.Create((_, _) => null!);
        var profiler = new FrameProfilerUtil(_ => { });
        IClientWorldAccessor world = HighImpactBugFixRegressionTests.StubProxy<IClientWorldAccessor>.Create((method, _) => method.Name switch
        {
            "get_FrameProfiler" => profiler,
            _ => null!,
        });
        ICoreClientAPI capi = HighImpactBugFixRegressionTests.StubProxy<ICoreClientAPI>.Create((method, _) => method.Name switch
        {
            "get_Input" => inputApi,
            "get_Render" => renderApi,
            "get_Gui" => guiApi,
            "get_World" => world,
            _ => null!,
        });

        float previousScale = RuntimeEnv.GUIScale;
        RuntimeEnv.GUIScale = 2.0f;
        try
        {
            var parentBounds = ElementBounds.Fixed(0, 0, 300, 400).WithEmptyParent();
            parentBounds.CalcWorldBounds();
            var bounds = ElementBounds.Fixed(0, 0, 300, 400).WithParent(parentBounds);
            bounds.CalcWorldBounds();

            object flatList = RuntimeHelpers.GetUninitializedObject(flatListType);
            typeof(GuiElement).GetField("api", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(flatList, capi);
            typeof(GuiElement).GetField("Bounds", BindingFlags.Instance | BindingFlags.Public)!.SetValue(flatList, bounds);
            flatListType.GetField("Elements")!.SetValue(flatList, elements);
            flatListType.GetField("unscaledCellSpacing")!.SetValue(flatList, 5);
            flatListType.GetField("unscaledCellHeight")!.SetValue(flatList, 40);
            flatListType.GetField("unscalledYPad")!.SetValue(flatList, 8);
            flatListType.GetField("onLeftClick")!.SetValue(flatList, new Action<int>(idx => clickedIndex = idx));
            flatListType.GetField("hoverOverlayTexture", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(flatList, new LoadedTexture(capi));

            var insideBounds = new ElementBounds().WithFixedPadding(5).WithEmptyParent();
            // Scroll down by 200 visible rows (200 * 45 = 9000 unscaled px) at 2x HiDPI scale.
            insideBounds.fixedY = -200.0 * 45.0;
            insideBounds.CalcWorldBounds();
            double cellStep = GuiElement.scaled(45);
            flatListType.GetField("insideBounds")!.SetValue(flatList, insideBounds);

            MethodInfo calcTotalHeight = flatListType.GetMethod("CalcTotalHeight")!;
            MethodInfo renderMethod = flatListType.GetMethod("RenderInteractiveElements")!;
            MethodInfo mouseUpMethod = flatListType.GetMethod("OnMouseUpOnElement")!;

            calcTotalHeight.Invoke(flatList, null);
            renderCount = 0;
            visibleChecks = 0;
            renderMethod.Invoke(flatList, new object[] { 0.016f });

            // Viewport is 400 unscaled px (800 scaled px, +-50px padding -> ~10 rows), must NOT touch all 1,000 items.
            Assert.InRange(renderCount, 5, 25);
            Assert.InRange(visibleChecks, 5, 30);

            // Click on visible row v = 202 (which corresponds to Elements index 404).
            double ypad = GuiElement.scaled(8);
            double targetY = 5.0 + bounds.absY + insideBounds.absY + 202.0 * cellStep - ypad + 10.0;
            mouseX = (int)(bounds.absX + 20);
            mouseY = (int)Math.Round(targetY);
            flatListType.GetField("wasMouseDownOnElement", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(flatList, true);
            var mouseEvent = new MouseEvent(mouseX, mouseY, EnumMouseButton.Left, 0);
            mouseUpMethod.Invoke(flatList, new object[] { capi, mouseEvent });
            Assert.Equal(404, clickedIndex);
            Assert.True(mouseEvent.Handled);

            // Hide every element and call CalcTotalHeight: subsequent RenderInteractiveElements must stay O(1) (0 Visible checks).
            Array.Fill(visibleFlags, false);
            calcTotalHeight.Invoke(flatList, null);
            visibleChecks = 0;
            renderCount = 0;
            renderMethod.Invoke(flatList, new object[] { 0.016f });
            Assert.Equal(0, renderCount);
            Assert.Equal(0, visibleChecks);
        }
        finally
        {
            RuntimeEnv.GUIScale = previousScale;
        }
    }

    private static Item CreateWorkableItem(Type workableIface, string codePath, int requiredTier, bool throwOnTier)
    {
        // Build a lightweight proxy implementing IAnvilWorkable via DispatchProxy and attach it through Collectible.GetCollectibleInterface override.
        MethodInfo createMethod = typeof(HighImpactBugFixRegressionTests.StubProxy<>)
            .MakeGenericType(workableIface)
            .GetMethod("Create", BindingFlags.Public | BindingFlags.Static)!;

        System.Func<MethodInfo, object[], object> handler = (method, _) =>
        {
            if (method.Name == "GetRequiredAnvilTier")
            {
                if (throwOnTier) throw new InvalidOperationException("broken modded item");
                return requiredTier;
            }
            return null!;
        };
        object workableProxy = createMethod.Invoke(null, new object[] { handler })!;
        return new WorkableStubItem(codePath, workableIface, workableProxy);
    }

    private static object CreateFlatListItem(Type flatItemIface, System.Func<bool> getVisible, Action onRender)
    {
        MethodInfo createMethod = typeof(HighImpactBugFixRegressionTests.StubProxy<>)
            .MakeGenericType(flatItemIface)
            .GetMethod("Create", BindingFlags.Public | BindingFlags.Static)!;

        System.Func<MethodInfo, object[], object> handler = (method, _) =>
        {
            if (method.Name == "get_Visible") return getVisible();
            if (method.Name == "RenderListEntryTo") { onRender(); return null!; }
            return null!;
        };
        return createMethod.Invoke(null, new object[] { handler })!;
    }

    private sealed class WorkableStubItem : Item
    {
        private readonly Type workableType;
        private readonly object workableInstance;

        public WorkableStubItem(string codePath, Type workableType, object workableInstance)
        {
            Code = new AssetLocation("game", codePath);
            this.workableType = workableType;
            this.workableInstance = workableInstance;
        }

        public override T GetCollectibleInterface<T>() where T : class
        {
            return typeof(T) == workableType ? (T)workableInstance : base.GetCollectibleInterface<T>();
        }

        public override List<ItemStack> GetHandBookStacks(ICoreClientAPI capi)
        {
            return new List<ItemStack> { new ItemStack(this) };
        }
    }

    private sealed class DummyItem : Item
    {
        public DummyItem(string codePath, string? jsonAttributes = null, int id = 1)
        {
            Code = new AssetLocation("game", codePath);
            ItemId = id;
            if (jsonAttributes != null)
            {
                Attributes = new JsonObject(JToken.Parse(jsonAttributes));
            }
        }
    }

    private sealed class DummyBlock : Block
    {
        public DummyBlock(string codePath, int id = 1)
        {
            Code = new AssetLocation("game", codePath);
            BlockId = id;
            BlockBehaviors = Array.Empty<BlockBehavior>();
        }

        public override BlockDropItemStack[] GetDropsForHandbook(ItemStack handbookStack, IPlayer forPlayer) => Array.Empty<BlockDropItemStack>();
    }

    private sealed class DropStubBlock : Block
    {
        private readonly BlockDropItemStack[] drops;

        public DropStubBlock(string codePath, int id, BlockDropItemStack[] drops)
        {
            Code = new AssetLocation("game", codePath);
            BlockId = id;
            BlockBehaviors = Array.Empty<BlockBehavior>();
            this.drops = drops;
        }

        public override BlockDropItemStack[] GetDropsForHandbook(ItemStack handbookStack, IPlayer forPlayer) => drops;
    }

    private sealed class PatchedSurvivalLoadContext : AssemblyLoadContext
    {
        private readonly string patchedPath;

        public PatchedSurvivalLoadContext(string patchedPath) : base(isCollectible: false)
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
