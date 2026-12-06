#nullable enable
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// BlockAccessorBase.GetDistanceToRainFall allocated a Queue, a HashSet and a Vec3i per visited cell on every
/// call. The shipped Lib runs the same search on pooled arrays. CI runs these tests before patch-il, so they read
/// the compiled fork and the patcher registration instead of VintagestoryLib-patched.dll.
/// </summary>
public sealed class RainDistanceSearchTests
{
    private const string PatchPath = "patches/VintagestoryLib/Vintagestory.Common/BlockAccessorBase.cs.patch";

    [Fact]
    public void Patch_IsCecilOwnedAndItsMethodIsATransplantTarget()
    {
        string program = File.ReadAllText(PatchReader.FindRepositoryFile("Optimum.Patcher/Program.cs"));
        string cecilList = File.ReadAllText(PatchReader.FindRepositoryFile("patches/cecil-owned.list"));
        string patch = PatchReader.ReadPatch(PatchPath);

        Assert.Contains("new(\"Vintagestory.Common.BlockAccessorBase\", \"GetDistanceToRainFall\", 3)", program);
        Assert.Contains(PatchPath, cecilList.Split('\n').Select(line => line.Trim()));
        Assert.Contains("ArrayPool<int>.Shared.Rent", patch);
        Assert.Contains("ArrayPool<bool>.Shared.Rent", patch);
    }

    [Fact]
    public void CompiledFork_SearchesOnPooledArraysAndReturnsThemInAFinally()
    {
        string lib = PatchReader.FindRepositoryFile("build/VintagestoryLib/bin/Release/net10.0/VintagestoryLib.dll");
        using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(lib);
        MethodDefinition method = assembly.MainModule.GetType("Vintagestory.Common.BlockAccessorBase").Methods
            .Single(m => m.Name == "GetDistanceToRainFall" && m.Parameters.Count == 3);

        MethodReference[] calls = method.Body.Instructions
            .Where(i => (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) && i.Operand is MethodReference)
            .Select(i => (MethodReference)i.Operand)
            .ToArray();
        Assert.Equal(2, calls.Count(c => c.DeclaringType.Name == "ArrayPool`1" && c.Name == "Rent"));

        ExceptionHandler handler = Assert.Single(method.Body.ExceptionHandlers);
        Assert.Equal(ExceptionHandlerType.Finally, handler.HandlerType);
        var finallyCalls = method.Body.Instructions
            .SkipWhile(i => i != handler.HandlerStart)
            .TakeWhile(i => i != handler.HandlerEnd)
            .Where(i => i.Operand is MethodReference called && called.DeclaringType.Name == "ArrayPool`1" && called.Name == "Return")
            .ToArray();
        Assert.Equal(2, finallyCalls.Length);

        // The Queue, HashSet and Vec3i of vanilla survive only in the fallback for widths over 4M cells, which
        // returns before the pooled arrays are rented.
        Instruction firstRent = method.Body.Instructions.First(i =>
            i.Operand is MethodReference called && called.DeclaringType.Name == "ArrayPool`1" && called.Name == "Rent");
        Assert.DoesNotContain(
            method.Body.Instructions.SkipWhile(i => i != firstRent),
            i => i.OpCode == OpCodes.Newobj && ((MethodReference)i.Operand).DeclaringType.Name is "Vec3i" or "Queue`1" or "HashSet`1");
    }
}
