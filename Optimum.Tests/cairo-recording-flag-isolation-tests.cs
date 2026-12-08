using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

/// <summary>
/// Every Cairo surface reads the process-wide automatic recording flag when it is built, so a test that changes
/// the flag while other tests run makes their surfaces managed-only at random. Such tests must run in a
/// collection that has parallelization disabled.
/// </summary>
public sealed class CairoRecordingFlagIsolationTests
{
    [Fact]
    public void TestsThatChangeAutomaticRecording_RunInNonParallelCollections()
    {
        Assembly tests = typeof(CairoRecordingFlagIsolationTests).Assembly;
        HashSet<string> serialCollections = tests.GetTypes()
            .SelectMany(t => t.GetCustomAttributesData())
            .Where(d => d.AttributeType == typeof(CollectionDefinitionAttribute)
                && d.NamedArguments.Any(n => n.MemberName == nameof(CollectionDefinitionAttribute.DisableParallelization) && n.TypedValue.Value is true))
            .Select(d => (string)d.ConstructorArguments[0].Value!)
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("GUI metrics", serialCollections);

        using AssemblyDefinition module = AssemblyDefinition.ReadAssembly(tests.Location);
        var togglers = new SortedSet<string>(StringComparer.Ordinal);
        foreach (TypeDefinition type in module.MainModule.GetTypes())
        {
            foreach (MethodDefinition method in type.Methods.Where(m => m.HasBody))
            {
                bool toggles = method.Body.Instructions.Any(i =>
                    (i.OpCode == OpCodes.Call && i.Operand is MethodReference m
                        && m.DeclaringType.FullName == "Cairo.Surface" && m.Name == "ConfigureAutomaticRecording")
                    || (i.OpCode == OpCodes.Stsfld && i.Operand is FieldReference f
                        && f.DeclaringType.FullName == "Cairo.Surface" && f.Name == "AutomaticRecordingEnabled"));
                if (!toggles) continue;
                TypeDefinition outer = type;
                while (outer.DeclaringType != null) outer = outer.DeclaringType;
                togglers.Add(outer.FullName);
            }
        }

        Assert.NotEmpty(togglers);
        var unsafeClasses = new List<string>();
        foreach (string name in togglers)
        {
            Type? type = tests.GetType(name.Replace('/', '+'));
            Assert.NotNull(type);
            string? collection = type!.GetCustomAttributesData()
                .FirstOrDefault(d => d.AttributeType == typeof(CollectionAttribute))?
                .ConstructorArguments.FirstOrDefault().Value as string;
            if (collection == null || !serialCollections.Contains(collection)) unsafeClasses.Add($"{name} ({collection ?? "no collection"})");
        }

        Assert.True(unsafeClasses.Count == 0, "These test classes change Surface.AutomaticRecordingEnabled in a parallel collection: " + string.Join(", ", unsafeClasses));
    }
}
