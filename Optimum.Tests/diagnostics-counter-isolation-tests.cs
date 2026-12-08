using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

/// <summary>
/// OptimumDiagnostics.ResetAllCounters zeroes process-wide counters that other test classes record and then assert
/// on, so a class that calls it must run in a collection that has parallelization disabled.
/// </summary>
public sealed class DiagnosticsCounterIsolationTests
{
    [Fact]
    public void TestsThatResetAllDiagnosticsCounters_RunInNonParallelCollections()
    {
        Assembly tests = typeof(DiagnosticsCounterIsolationTests).Assembly;
        HashSet<string> serialCollections = tests.GetTypes()
            .SelectMany(t => t.GetCustomAttributesData())
            .Where(d => d.AttributeType == typeof(CollectionDefinitionAttribute)
                && d.NamedArguments.Any(n => n.MemberName == nameof(CollectionDefinitionAttribute.DisableParallelization) && n.TypedValue.Value is true))
            .Select(d => (string)d.ConstructorArguments[0].Value!)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("OptimumConfig", serialCollections);

        using AssemblyDefinition module = AssemblyDefinition.ReadAssembly(tests.Location);
        var resetters = new SortedSet<string>(StringComparer.Ordinal);
        foreach (TypeDefinition type in module.MainModule.GetTypes())
        {
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
            {
                bool resets = method.Body.Instructions.Any(i =>
                    i.OpCode == OpCodes.Call && i.Operand is MethodReference m
                    && m.DeclaringType.FullName == "Vintagestory.API.Config.OptimumDiagnostics" && m.Name == "ResetAllCounters");
                if (!resets) continue;
                TypeDefinition outer = type;
                while (outer.DeclaringType != null) outer = outer.DeclaringType;
                resetters.Add(outer.FullName);
            }
        }

        Assert.NotEmpty(resetters);
        var unsafeClasses = new List<string>();
        foreach (string name in resetters)
        {
            Type? type = tests.GetType(name.Replace('/', '+'));
            Assert.NotNull(type);
            string? collection = type!.GetCustomAttributesData()
                .FirstOrDefault(d => d.AttributeType == typeof(CollectionAttribute))?
                .ConstructorArguments.FirstOrDefault().Value as string;
            if (collection == null || !serialCollections.Contains(collection)) unsafeClasses.Add($"{name} ({collection ?? "no collection"})");
        }

        Assert.True(unsafeClasses.Count == 0, "These test classes reset every OptimumDiagnostics counter in a parallel collection: " + string.Join(", ", unsafeClasses));
    }
}
