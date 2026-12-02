#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Util;
using Xunit;
#if !NO_DONOR
using Mono.Cecil;
using Mono.Cecil.Cil;
using Optimum.Patcher;
#endif

namespace Optimum.Tests;

public sealed class InventoryCraftingGridTests
{
    private sealed class KeyedGridRecipe : GridRecipe
    {
        public string Key { get; }

        public KeyedGridRecipe(string key) => Key = key;

        // Intentionally overrides Equals without overriding GetHashCode to verify
        // OptimumCraftingGridDedup falls back to vanilla ListExtensions.AddIfNotPresent
        // semantics for GridRecipe subclasses.
        public override bool Equals(object? obj) => obj is KeyedGridRecipe other && Key == other.Key;

        public override int GetHashCode() => 1;
    }

    [Fact]
    public void InventoryCraftingGridPatch_KeepsVanillaAddIfNotPresentAnchorWithScopedDedup()
    {
        string patchPath = PatchReader.FindRepositoryFile(
            "patches/VintagestoryLib/Vintagestory.Common/InventoryCraftingGrid.cs.patch");
        Assert.True(File.Exists(patchPath), "InventoryCraftingGrid.cs.patch must exist");
        string patched = PatchReader.ReadPatchedContent(patchPath);

        Assert.Contains("OptimumCraftingGridDedup.Begin(list)", patched);
        Assert.Contains("OptimumCraftingGridDedup.End(dedupScope)", patched);
        Assert.Contains("list.AddIfNotPresent(gridRecipe);", patched);
        Assert.DoesNotContain("HashSet<GridRecipe> seen = new HashSet<GridRecipe>();", patched);
    }

    [Fact]
    public void ListExtensionsPatch_WiresScopedCraftingGridDedupFastPath()
    {
        string patchPath = PatchReader.FindRepositoryFile(
            "patches/VintagestoryApi/Util/ListExtensions.cs.patch");
        Assert.True(File.Exists(patchPath), "ListExtensions.cs.patch must exist");
        string patched = PatchReader.ReadPatchedContent(patchPath);

        Assert.Contains("OptimumCraftingGridDedup.TryAdd(list, item)", patched);
    }

    [Fact]
    public void ScopedDedup_DeduplicatesInOrderAndPreservesCustomEqualsNullsPrePopulatedAndIsolation()
    {
        var r1 = new GridRecipe { Name = new AssetLocation("game", "r1") };
        var r2 = new GridRecipe { Name = new AssetLocation("game", "r2") };
        var r3 = new GridRecipe { Name = new AssetLocation("game", "r3") };

        // 1. Standard O(1) dedup preserves insertion order and skips duplicates.
        var list = new List<GridRecipe>();
        object scope = OptimumCraftingGridDedup.Begin(list);
        try
        {
            list.AddIfNotPresent(r1);
            list.AddIfNotPresent(r2);
            list.AddIfNotPresent(r1);
            list.AddIfNotPresent(r3);
            list.AddIfNotPresent(r2);
        }
        finally
        {
            OptimumCraftingGridDedup.End(scope);
        }
        Assert.Equal(new[] { r1, r2, r3 }, list);

        // 2. Double End is safe and leaves non-scoped calls working normally.
        OptimumCraftingGridDedup.End(scope);
        list.AddIfNotPresent(r1);
        Assert.Equal(3, list.Count);

        // 3. Pre-populated list is seeded before deduplicating.
        var seeded = new List<GridRecipe> { r1 };
        object seededScope = OptimumCraftingGridDedup.Begin(seeded);
        try
        {
            seeded.AddIfNotPresent(r1);
            seeded.AddIfNotPresent(r2);
            seeded.AddIfNotPresent(r2);
        }
        finally
        {
            OptimumCraftingGridDedup.End(seededScope);
        }
        Assert.Equal(new[] { r1, r2 }, seeded);

        // 4. GridRecipe subclass with custom Equals falls back to vanilla equality.
        var customA = new KeyedGridRecipe("same");
        var customB = new KeyedGridRecipe("same");
        var customList = new List<GridRecipe>();
        object customScope = OptimumCraftingGridDedup.Begin(customList);
        try
        {
            customList.AddIfNotPresent(r1);
            customList.AddIfNotPresent(customA);
            customList.AddIfNotPresent(customB);
            customList.AddIfNotPresent(r1);
        }
        finally
        {
            OptimumCraftingGridDedup.End(customScope);
        }
        Assert.Equal(2, customList.Count);
        Assert.Same(r1, customList[0]);
        Assert.Same(customA, customList[1]);

        // 5. Null items fall back to vanilla behavior without throwing.
        var withNull = new List<GridRecipe>();
        object nullScope = OptimumCraftingGridDedup.Begin(withNull);
        try
        {
            withNull.AddIfNotPresent(r1);
            withNull.AddIfNotPresent(null!);
            withNull.AddIfNotPresent(null!);
        }
        finally
        {
            OptimumCraftingGridDedup.End(nullScope);
        }
        Assert.Equal(2, withNull.Count);
        Assert.Same(r1, withNull[0]);
        Assert.Null(withNull[1]);

        // 6. Nested scopes and other lists on another thread stay isolated.
        var outer = new List<GridRecipe>();
        var inner = new List<GridRecipe>();
        var unrelated = new List<GridRecipe>();
        object outerScope = OptimumCraftingGridDedup.Begin(outer);
        try
        {
            outer.AddIfNotPresent(r1);

            object innerScope = OptimumCraftingGridDedup.Begin(inner);
            try
            {
                inner.AddIfNotPresent(r1);
                inner.AddIfNotPresent(r2);
                inner.AddIfNotPresent(r1);

                // Unrelated list inside an active scope falls back cleanly.
                unrelated.AddIfNotPresent(r1);
                unrelated.AddIfNotPresent(r1);
            }
            finally
            {
                OptimumCraftingGridDedup.End(innerScope);
            }

            // Cross-thread list is unaffected by this thread's active scope.
            var otherThreadList = new List<GridRecipe>();
            var worker = new Thread(() =>
            {
                otherThreadList.AddIfNotPresent(r2);
                otherThreadList.AddIfNotPresent(r2);
                otherThreadList.AddIfNotPresent(r3);
            });
            worker.Start();
            worker.Join();
            Assert.Equal(new[] { r2, r3 }, otherThreadList);

            // Outer scope resumed cleanly after inner scope ended.
            outer.AddIfNotPresent(r1);
            outer.AddIfNotPresent(r3);
        }
        finally
        {
            OptimumCraftingGridDedup.End(outerScope);
        }
        Assert.Equal(new[] { r1, r3 }, outer);
        Assert.Equal(new[] { r1, r2 }, inner);
        Assert.Equal(new[] { r1 }, unrelated);

        // 7. Pre-populated list containing a custom GridRecipe subclass falls back cleanly.
        var preSeededCustom = new List<GridRecipe> { customA };
        object preSeededCustomScope = OptimumCraftingGridDedup.Begin(preSeededCustom);
        try
        {
            preSeededCustom.AddIfNotPresent(r1);
            preSeededCustom.AddIfNotPresent(customB);
            preSeededCustom.AddIfNotPresent(r1);
        }
        finally
        {
            OptimumCraftingGridDedup.End(preSeededCustomScope);
        }
        Assert.Equal(2, preSeededCustom.Count);
        Assert.Same(customA, preSeededCustom[0]);
        Assert.Same(r1, preSeededCustom[1]);

        // 8. Exception inside scope still unwinds cleanly without leaking active state.
        var throwingList = new List<GridRecipe>();
        Assert.Throws<InvalidOperationException>((Action)(() =>
        {
            object throwingScope = OptimumCraftingGridDedup.Begin(throwingList);
            try
            {
                throwingList.AddIfNotPresent(r1);
                throw new InvalidOperationException("simulated ingredient check failure");
            }
            finally
            {
                OptimumCraftingGridDedup.End(throwingScope);
            }
        }));
        throwingList.AddIfNotPresent(r1);
        throwingList.AddIfNotPresent(r2);
        Assert.Equal(new[] { r1, r2 }, throwingList);

        // 9. Non-GridRecipe types bypass dedup cleanly.
        var ints = new List<int>();
        ints.AddIfNotPresent(7);
        ints.AddIfNotPresent(7);
        ints.AddIfNotPresent(9);
        Assert.Equal(new[] { 7, 9 }, ints);
    }

#if !NO_DONOR
    [Fact]
    public void FindMatchingRecipe_PreservesHandbookOptimizerTranspilerAnchorsAndDedupScope()
    {
        string[] candidatePaths =
        {
            Path.Combine(AppContext.BaseDirectory, "VintagestoryLib.dll"),
            PatchReader.FindRepositoryFile("build/VintagestoryLib/bin/Release/net10.0/VintagestoryLib.dll"),
            PatchReader.FindRepositoryFile("build/VintagestoryLib/bin/Release/net10.0/VintagestoryLib-patched.dll"),
        };

        int checkedCount = 0;
        foreach (string assemblyPath in candidatePaths.Distinct(StringComparer.Ordinal))
        {
            if (!File.Exists(assemblyPath)) continue;
            checkedCount++;

            using var assembly = AssemblyDefinition.ReadAssembly(assemblyPath);
            var type = assembly.MainModule.GetType("Vintagestory.Common.InventoryCraftingGrid");
            Assert.NotNull(type);

            var method = type!.Methods.SingleOrDefault(m => m.Name == "FindMatchingRecipe" && m.Parameters.Count == 0);
            Assert.NotNull(method);
            Assert.True(method!.HasBody);

            var instructions = method.Body.Instructions;

            // Anchor 1: ItemSlot.get_Itemstack followed immediately by a stloc* instruction.
            int itemstackIdx = -1;
            for (int i = 0; i < instructions.Count; i++)
            {
                if (instructions[i].Operand is MethodReference mr &&
                    mr.Name == "get_Itemstack" &&
                    mr.DeclaringType.FullName == "Vintagestory.API.Common.ItemSlot")
                {
                    itemstackIdx = i;
                    break;
                }
            }
            Assert.True(itemstackIdx >= 0 && itemstackIdx + 1 < instructions.Count,
                $"{assemblyPath}: ItemSlot.get_Itemstack anchor missing.");
            Assert.True(IsStloc(instructions[itemstackIdx + 1].OpCode),
                $"{assemblyPath}: instruction after ItemSlot.get_Itemstack must be stloc*, got {instructions[itemstackIdx + 1].OpCode}.");

            // Anchor 2: Exactly one generic call to ListExtensions.AddIfNotPresent<GridRecipe>.
            var addIfNotPresentCalls = instructions
                .Where(inst =>
                    inst.Operand is GenericInstanceMethod gim &&
                    gim.Name == "AddIfNotPresent" &&
                    gim.DeclaringType.FullName == "Vintagestory.API.Util.ListExtensions" &&
                    gim.GenericArguments.Count == 1 &&
                    gim.GenericArguments[0].FullName == "Vintagestory.API.Common.GridRecipe")
                .ToList();
            Assert.Single(addIfNotPresentCalls);

            // Anchor 3: Exactly one OrderedDictionary<IRecipeIngredientBase, List<IRecipeBase>>.GetEnumerator() followed by stloc*.
            var enumeratorIndices = new List<int>();
            for (int i = 0; i < instructions.Count; i++)
            {
                if (instructions[i].Operand is MethodReference mr &&
                    mr.Name == "GetEnumerator" &&
                    mr.DeclaringType.FullName.StartsWith("System.Collections.Generic.OrderedDictionary`2<Vintagestory.API.Common.IRecipeIngredientBase,", StringComparison.Ordinal))
                {
                    enumeratorIndices.Add(i);
                }
            }
            Assert.Single(enumeratorIndices);
            Assert.True(IsStloc(instructions[enumeratorIndices[0] + 1].OpCode),
                $"{assemblyPath}: instruction after OrderedDictionary.GetEnumerator must be stloc*.");

            // Scoped dedup lifecycle: OptimumCraftingGridDedup.Begin + End inside a finally block.
            Assert.Contains(instructions, inst =>
                inst.Operand is MethodReference mr &&
                mr.Name == "Begin" &&
                mr.DeclaringType.FullName == "Vintagestory.API.Config.OptimumCraftingGridDedup");
            Assert.Contains(instructions, inst =>
                inst.Operand is MethodReference mr &&
                mr.Name == "End" &&
                mr.DeclaringType.FullName == "Vintagestory.API.Config.OptimumCraftingGridDedup");
            Assert.Contains(method.Body.ExceptionHandlers, eh => eh.HandlerType == ExceptionHandlerType.Finally);

            Assert.Empty(IlStackVerifier.VerifyMethod(method));
        }

        Assert.True(checkedCount > 0, "Expected at least one built VintagestoryLib assembly to verify.");
    }

    [Fact]
    public void PatchListExtensionsDedup_IsIdempotentAndPassesIlVerification()
    {
        string vanillaApiPath = PatchReader.FindRepositoryFile(".vanilla/win-x64/runtime-donors/VintagestoryAPI.dll");
        string contractsPath = PatchReader.FindRepositoryFile("bin/Release/net10.0/Optimum.Api.Contracts.dll");
        if (!File.Exists(vanillaApiPath) || !File.Exists(contractsPath)) return;

        using var vanilla = AssemblyDefinition.ReadAssembly(vanillaApiPath);
        using var contracts = AssemblyDefinition.ReadAssembly(contractsPath);

        Assert.Equal(1, ApiPatcher.PatchListExtensionsDedup(vanilla.MainModule, contracts.MainModule));
        Assert.Equal(1, ApiPatcher.PatchListExtensionsDedup(vanilla.MainModule, contracts.MainModule));

        var listExt = vanilla.MainModule.GetType("Vintagestory.API.Util.ListExtensions");
        Assert.NotNull(listExt);
        var addIfNotPresent = listExt!.Methods.Single(m =>
            m.IsStatic && m.Name == "AddIfNotPresent" && m.Parameters.Count == 2 && m.GenericParameters.Count == 1);

        Assert.Empty(IlStackVerifier.VerifyMethod(addIfNotPresent));
        Assert.Equal(
            1,
            addIfNotPresent.Body.Instructions.Count(ins =>
                ins.OpCode == OpCodes.Call &&
                ins.Operand is MethodReference mr &&
                mr.Name == "TryAdd" &&
                mr.DeclaringType.FullName == "Vintagestory.API.Config.OptimumCraftingGridDedup"));
    }

    private static bool IsStloc(OpCode op) =>
        op == OpCodes.Stloc_0 || op == OpCodes.Stloc_1 || op == OpCodes.Stloc_2 ||
        op == OpCodes.Stloc_3 || op == OpCodes.Stloc_S || op == OpCodes.Stloc;
#endif
}
