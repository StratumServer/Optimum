using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Optimum.Tests;

// Tessellation workers share Block instances. ShapeTesselator.TesselateShape assigns its out argument before it appends the
// shape elements, so a cached mesh field passed as that out argument is visible to other workers while it is half built (#824).
// Each cached mesh must be built on a local and published with Volatile.Write once it is complete.
public sealed class SharedBlockMeshCacheTests
{
    private static readonly (string Type, string Field)[] CachedMeshFields =
    [
        ("Vintagestory.GameContent.BlockLiquidContainerTopOpened", "origcontainermesh"),
        ("Vintagestory.GameContent.BlockBarrel", "sealedMeshCached"),
        ("Vintagestory.GameContent.BlockBarrel", "unsealedMeshCached"),
        ("Vintagestory.GameContent.BlockBerryBush", "prunedmeshes"),
        ("Vintagestory.GameContent.BlockCrop", "onFarmLandMesh"),
        ("Vintagestory.GameContent.BlockSlabSnowRemove", "groundSnowedMesh"),
    ];

    [Fact]
    public void SourceBuild_SharedBlockMeshCaches_ArePublishedOnlyWhenComplete()
    {
        string dll = Path.Combine(RepoRoot(), "bin/Release/net10.0/VSSurvivalMod.dll");
        if (!File.Exists(dll))
        {
            dll = Path.Combine(AppContext.BaseDirectory, "VSSurvivalMod.dll");
        }
        Assert.True(File.Exists(dll), $"Missing VSSurvivalMod.dll at {dll}");

        AssertCachesArePublishedOnlyWhenComplete(dll);
    }

    [Fact]
    public void AssembledRuntimeDonor_SharedBlockMeshCaches_ArePublishedOnlyWhenComplete()
    {
        string root = RepoRoot();
        string vanillaPath = Path.Combine(root, ".vanilla/win-x64/runtime-donors/Mods/VSSurvivalMod.dll");
        string compiledPath = Path.Combine(root, ".build/runtime-donors/VSSurvivalMod/bin/Release/net10.0/VSSurvivalMod.dll");
        if (!File.Exists(vanillaPath) || !File.Exists(compiledPath))
        {
            return;
        }

        string tempOut = Path.Combine(Path.GetTempPath(), $"optimum_mesh_cache_824_{Guid.NewGuid():N}.dll");
        try
        {
            Assert.True(Optimum.Patcher.ModPatcher.Patch("vssurvivalmod", vanillaPath, compiledPath, tempOut));
            AssertCachesArePublishedOnlyWhenComplete(tempOut);
        }
        finally
        {
            if (File.Exists(tempOut)) File.Delete(tempOut);
        }
    }

    [Fact]
    public void VanillaAssembly_SharedBlockMeshCacheCheck_FlagsTheOutArgumentRace()
    {
        // Guards the check itself: unpatched VSSurvivalMod passes these fields as TesselateShape's out argument.
        string vanillaPath = Path.Combine(RepoRoot(), ".vanilla/win-x64/runtime-donors/Mods/VSSurvivalMod.dll");
        if (!File.Exists(vanillaPath))
        {
            return;
        }

        var failure = Assert.ThrowsAny<Xunit.Sdk.XunitException>(() => AssertCachesArePublishedOnlyWhenComplete(vanillaPath));
        Assert.Contains("TesselateShape", failure.Message);
    }

    private static void AssertCachesArePublishedOnlyWhenComplete(string assemblyPath)
    {
        using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(assemblyPath);
        foreach ((string typeName, string fieldName) in CachedMeshFields)
        {
            TypeDefinition? type = assembly.MainModule.GetType(typeName);
            Assert.NotNull(type);
            Assert.Contains(type!.Fields, field => field.Name == fieldName);

            int publishes = 0;
            foreach (MethodDefinition method in type.Methods.Where(method => method.HasBody))
            {
                foreach (Instruction instruction in method.Body.Instructions)
                {
                    if (instruction.Operand is not FieldReference field || field.Name != fieldName ||
                        field.DeclaringType.FullName != typeName)
                    {
                        continue;
                    }

                    string site = $"{typeName}.{method.Name} ({fieldName})";
                    // A plain store publishes the reference before the caller finishes filling it, or without ordering.
                    Assert.False(instruction.OpCode.Code == Code.Stfld, $"{site} stores the field without Volatile.Write");
                    if (instruction.OpCode.Code != Code.Ldflda)
                    {
                        continue;
                    }

                    // The field's address may only reach Volatile.Read or Volatile.Write, never TesselateShape's out argument.
                    MethodReference? consumer = ConsumingCall(instruction);
                    Assert.True(consumer?.DeclaringType.FullName == "System.Threading.Volatile",
                        $"{site} passes the field by reference to {consumer?.FullName ?? "nothing"}");
                    if (consumer!.Name == "Write") publishes++;
                }
            }

            Assert.True(publishes > 0, $"{typeName} never publishes {fieldName} with Volatile.Write");
        }
    }

    // Follows the evaluation stack from the instruction that pushed the field address to the call that pops it. The
    // arguments evaluated in between (for example new Vec3f(Shape.rotateX, ...)) push and pop their own values first.
    private static MethodReference? ConsumingCall(Instruction instruction)
    {
        int depth = 1;
        for (Instruction? next = instruction.Next; next != null; next = next.Next)
        {
            if (next.OpCode.FlowControl is FlowControl.Branch or FlowControl.Cond_Branch or FlowControl.Return or FlowControl.Throw)
            {
                return null;
            }

            int pops, pushes;
            if (next.Operand is MethodReference method && next.OpCode.Code is Code.Call or Code.Callvirt or Code.Newobj)
            {
                bool newobj = next.OpCode.Code == Code.Newobj;
                pops = method.Parameters.Count + (method.HasThis && !newobj ? 1 : 0);
                pushes = newobj || method.ReturnType.MetadataType != MetadataType.Void ? 1 : 0;
                if (pops >= depth)
                {
                    return newobj ? null : method;
                }
            }
            else
            {
                pops = PopCount(next.OpCode.StackBehaviourPop);
                pushes = PushCount(next.OpCode.StackBehaviourPush);
                if (pops >= depth)
                {
                    return null;
                }
            }
            depth += pushes - pops;
        }
        return null;
    }

    private static int PopCount(StackBehaviour behaviour) => behaviour switch
    {
        StackBehaviour.Pop0 => 0,
        StackBehaviour.Pop1 or StackBehaviour.Popi or StackBehaviour.Popref => 1,
        StackBehaviour.Pop1_pop1 or StackBehaviour.Popi_pop1 or StackBehaviour.Popi_popi or StackBehaviour.Popi_popi8 or
            StackBehaviour.Popi_popr4 or StackBehaviour.Popi_popr8 or StackBehaviour.Popref_pop1 or StackBehaviour.Popref_popi => 2,
        StackBehaviour.Popi_popi_popi or StackBehaviour.Popref_popi_popi or StackBehaviour.Popref_popi_popi8 or
            StackBehaviour.Popref_popi_popr4 or StackBehaviour.Popref_popi_popr8 or StackBehaviour.Popref_popi_popref => 3,
        _ => int.MaxValue,
    };

    private static int PushCount(StackBehaviour behaviour) => behaviour switch
    {
        StackBehaviour.Push0 => 0,
        StackBehaviour.Push1_push1 => 2,
        _ => 1,
    };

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
}
