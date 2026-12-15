#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using Vintagestory.API.Common;

namespace Vintagestory.GameContent;

/// <summary>
/// Names the class that owns a compiler generated allocation type. The runtime's allocation sample
/// reports a nested type by its bare name, so <c>&lt;&gt;c__DisplayClass17_0</c> can belong to any
/// class whose 18th method has a closure. One instance indexes the non-framework assemblies loaded when
/// it was created (the game and its mods), on a pool thread so no snapshot ever waits for it. The sample also
/// carries the address of the allocated type's method table; that address equals <c>Type.TypeHandle.Value</c>
/// and is only compared as an integer, never dereferenced, so the exact class is found. A generic
/// instantiation has its own address, so its row lists the generic classes that declare the name; a type the
/// index does not hold keeps its bare name, because naming a class that may not be its owner would mislead.
/// Without an address (zero) every class that declares the name is listed. Until the index is ready,
/// <see cref="Describe"/> returns the bare name. The index keeps strings and integers only, so it does not
/// hold an assembly in memory.
/// </summary>
internal sealed class OptimumProfilerTypeNames
{
    private const int MaxOwnersShown = 3;
    private const int MaxCapturesShown = 5;

    private readonly record struct Owner(long Handle, bool Generic, string Declaring, string Captures);

    private Dictionary<string, Owner[]>? index;
    private int indexing;
    private volatile bool released;

    /// <summary>Starts building the index on a pool thread. Safe to call more than once.</summary>
    public void StartIndexing()
    {
        if (!released && Interlocked.Exchange(ref indexing, 1) == 0)
        {
            TyronThreadPool.QueueTask(BuildLoadedIndex, "optimumProfilerTypeNames");
        }
    }

    /// <summary>Drops the index. A build in flight finishes and is discarded.</summary>
    public void Release()
    {
        released = true;
        Interlocked.Exchange(ref index, null);
    }

    /// <summary>
    /// Describes a runtime type name, or returns it unchanged when it is not resolved. A non-zero
    /// <paramref name="typeId"/> is the sampled type's method table address.
    /// </summary>
    public string Describe(string runtimeTypeName, long typeId = 0)
    {
        TryDescribe(runtimeTypeName, typeId, out string label);
        return label;
    }

    /// <summary>
    /// Like <see cref="Describe"/>, and reports whether the label is final: false while the index is not
    /// ready, so a caller that caches labels does not cache a bare name that would later resolve.
    /// </summary>
    public bool TryDescribe(string runtimeTypeName, long typeId, out string label)
    {
        if (!IsCompilerGenerated(runtimeTypeName))
        {
            label = runtimeTypeName;
            return true;
        }

        Dictionary<string, Owner[]>? ready = Volatile.Read(ref index);
        if (ready == null)
        {
            label = runtimeTypeName;
            return false;
        }

        label = Describe(runtimeTypeName, typeId, ready);
        return true;
    }

    /// <summary>Describes a runtime type name against the given types. Builds a fresh index on every call.</summary>
    internal static string Describe(string runtimeTypeName, IEnumerable<Type> types, long typeId = 0) =>
        IsCompilerGenerated(runtimeTypeName) ? Describe(runtimeTypeName, typeId, BuildIndex(types)) : runtimeTypeName;

    /// <summary>
    /// True for the names the compiler generates for closures, iterators and the like. The profiler's own
    /// "&lt;unknown&gt;" and "&lt;other&gt;" are not.
    /// </summary>
    internal static bool IsCompilerGenerated(string name) =>
        name.Length > 1 && name[0] == '<' && name != "<unknown>" && name != "<other>";

    private void BuildLoadedIndex()
    {
        Dictionary<string, Owner[]> built;
        try
        {
            built = BuildIndex(TypesOf(AppDomain.CurrentDomain.GetAssemblies()));
        }
        catch (Exception)
        {
            // A diagnostics helper must never take the game down from a pool thread: publish an empty
            // index so names stay bare instead of failing again on every snapshot.
            built = new Dictionary<string, Owner[]>(StringComparer.Ordinal);
        }

        // Publish first and then check the flag, so a Release that lands in between still wins. The
        // exchange is a full fence, which keeps the read of the flag from moving before the publish.
        Interlocked.Exchange(ref index, built);
        if (released)
        {
            Interlocked.Exchange(ref index, null);
        }
    }

    private static string Describe(string runtimeTypeName, long typeId, Dictionary<string, Owner[]> index)
    {
        int suffixStart = runtimeTypeName.IndexOf('[');
        string bareName = StripArity(suffixStart < 0 ? runtimeTypeName : runtimeTypeName.Substring(0, suffixStart));
        string suffix = suffixStart < 0 ? "" : runtimeTypeName.Substring(suffixStart);

        if (!index.TryGetValue(bareName, out Owner[]? owners) || owners.Length == 0)
        {
            return runtimeTypeName;
        }

        if (typeId != 0)
        {
            // The exact class, when the sampled address is one the index holds.
            foreach (Owner exact in owners)
            {
                if (exact.Handle == typeId)
                {
                    return $"{bareName}{suffix} (in {exact.Declaring}{(exact.Captures.Length == 0 ? "" : ", captures " + exact.Captures)})";
                }
            }

            // Otherwise only a generic instantiation can belong to an indexed class.
            owners = owners.Where(o => o.Generic).ToArray();
            if (owners.Length == 0)
            {
                return runtimeTypeName;
            }
        }

        if (owners.Length == 1)
        {
            Owner only = owners[0];
            return $"{bareName}{suffix} (in {only.Declaring}{(only.Captures.Length == 0 ? "" : ", captures " + only.Captures)})";
        }

        string shown = string.Join("; ", owners.Take(MaxOwnersShown)
            .Select(o => o.Captures.Length == 0 ? o.Declaring : $"{o.Declaring} captures {o.Captures}"));
        string lead = owners.Length > MaxOwnersShown ? $"one of {owners.Length} classes, first {MaxOwnersShown}" : $"one of {owners.Length} classes";
        return $"{bareName}{suffix} ({lead}: {shown})";
    }

    private static IEnumerable<Type> TypesOf(IEnumerable<Assembly> assemblies)
    {
        string runtimeDirectory = RuntimeDirectory();
        foreach (Assembly assembly in assemblies)
        {
            Type?[] types;
            try
            {
                // A collectible assembly can unload and have its type addresses reused, so it is not indexed.
                if (assembly.IsDynamic || assembly.IsCollectible || IsFramework(assembly, runtimeDirectory))
                {
                    continue;
                }
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types;
            }
            catch (Exception ex)
            {
                // One assembly that cannot be read must not blank the index for the others.
                TyronThreadPool.Inst.Logger?.Warning("Profiler type names skipped an assembly: " + ex.Message);
                continue;
            }

            foreach (Type? type in types)
            {
                if (type != null)
                {
                    yield return type;
                }
            }
        }
    }

    private static string RuntimeDirectory()
    {
        string? directory = Path.GetDirectoryName(typeof(object).Assembly.Location);
        return string.IsNullOrEmpty(directory) ? "" : Path.TrimEndingDirectorySeparator(directory) + Path.DirectorySeparatorChar;
    }

    private static bool IsFramework(Assembly assembly, string runtimeDirectory)
    {
        if (runtimeDirectory.Length == 0)
        {
            return false;
        }

        try
        {
            return assembly.Location.StartsWith(runtimeDirectory,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
        }
        catch (NotSupportedException)
        {
            return false;
        }
    }

    private static Dictionary<string, Owner[]> BuildIndex(IEnumerable<Type> types)
    {
        var grouped = new Dictionary<string, List<Owner>>(StringComparer.Ordinal);
        foreach (Type type in types)
        {
            try
            {
                // A type whose enclosing type or dependencies cannot load throws here; it is skipped.
                if (!type.IsNested || type.Name.Length == 0 || type.Name[0] != '<' || type.Name == "<>c")
                {
                    continue;
                }

                string key = StripArity(type.Name);
                if (!grouped.TryGetValue(key, out List<Owner>? list))
                {
                    grouped[key] = list = new List<Owner>();
                }
                list.Add(new Owner(type.TypeHandle.Value.ToInt64(), type.ContainsGenericParameters, DeclaringName(type), Captures(type)));
            }
            catch (Exception)
            {
                // Skipped, as above: one odd type must not cost the index its other entries.
            }
        }

        var index = new Dictionary<string, Owner[]>(grouped.Count, StringComparer.Ordinal);
        foreach ((string key, List<Owner> list) in grouped)
        {
            list.Sort(static (a, b) => string.CompareOrdinal(a.Declaring, b.Declaring));
            index[key] = list.ToArray();
        }
        return index;
    }

    private static string DeclaringName(Type nested) => StripArity(nested.DeclaringType?.FullName ?? nested.Name);

    /// <summary>The variables a closure captures, sorted, or nothing for any other generated type.</summary>
    private static string Captures(Type nested)
    {
        if (!nested.Name.Contains("DisplayClass", StringComparison.Ordinal))
        {
            return "";
        }

        return string.Join(", ", nested
            .GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly)
            .Select(f => f.Name == "<>4__this" ? "this" : f.Name)
            .Where(n => n.Length > 0 && n[0] != '<' && !n.Contains('$'))
            .OrderBy(n => n, StringComparer.Ordinal)
            .Take(MaxCapturesShown));
    }

    /// <summary>Removes generic arity marks such as <c>`1</c>, which would also close a markdown code span.</summary>
    private static string StripArity(string name)
    {
        if (name.IndexOf('`') < 0)
        {
            return name;
        }

        var stripped = new StringBuilder(name.Length);
        for (int i = 0; i < name.Length; i++)
        {
            if (name[i] != '`')
            {
                stripped.Append(name[i]);
                continue;
            }
            while (i + 1 < name.Length && char.IsAsciiDigit(name[i + 1]))
            {
                i++;
            }
        }
        return stripped.ToString();
    }
}
