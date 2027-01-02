using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Vintagestory.API.MathTools;
using Vintagestory.GameContent;
using Xunit;

namespace Optimum.Tests;

public sealed class WeatherRuntimeDonorTests
{
    private static string RepoRoot()
    {
        return Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(PatchReader.FindRepositoryFile("Optimum.Patcher/mod-patcher.cs"))!,
            ".."));
    }

    private static string? TryFindPatchedEssentialsDll()
    {
        string candidate = Path.Combine(RepoRoot(), ".build", "runtime-mods", "VSEssentials.dll");
        return File.Exists(candidate) ? candidate : null;
    }

    private static object GetField(object target, string name)
    {
        FieldInfo? field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return field!.GetValue(target)!;
    }

    private static void SetField(object target, string name, object? value)
    {
        FieldInfo? field = target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field!.SetValue(target, value);
    }

    [Fact]
    public void CloudRenderer_ClampsCloudDistanceAndSkipsRedundantRebuildsAboveMax()
    {
        var renderer = (CloudRenderer)RuntimeHelpers.GetUninitializedObject(typeof(CloudRenderer));
        SetField(renderer, "rand", new Random(12345));
        renderer.CloudTileSize = 50;

        // Above MaxCloudViewDistance (512): 8 * 1024 = 8192 clamped to MaxCloudDistance (4096) -> 81 tiles.
        renderer.InitCloudTiles(8 * 1024);
        Assert.Equal(81, renderer.CloudTileLength);
        Assert.Equal(81 * 81, renderer.QuantityCloudTiles);
        Assert.Equal(1024, (int)GetField(renderer, "lastViewDistance"));

        MethodInfo onViewDistChanged = typeof(CloudRenderer).GetMethod(
            "OnViewDistanceChanged",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.NotNull(onViewDistChanged);

        // Moving between two distances >= MaxCloudViewDistance must NOT trigger a rebuild.
        SetField(renderer, "requireTileRebuild", false);
        onViewDistChanged.Invoke(renderer, new object[] { 768 });
        Assert.False((bool)GetField(renderer, "requireTileRebuild"));
        Assert.Equal(768, (int)GetField(renderer, "lastViewDistance"));

        // Dropping below MaxCloudViewDistance MUST trigger a rebuild.
        onViewDistChanged.Invoke(renderer, new object[] { 384 });
        Assert.True((bool)GetField(renderer, "requireTileRebuild"));
        Assert.Equal(384, (int)GetField(renderer, "lastViewDistance"));

        // Raising from below MaxCloudViewDistance to above MUST trigger a rebuild.
        SetField(renderer, "requireTileRebuild", false);
        onViewDistChanged.Invoke(renderer, new object[] { 640 });
        Assert.True((bool)GetField(renderer, "requireTileRebuild"));
        Assert.Equal(640, (int)GetField(renderer, "lastViewDistance"));
    }

    // VS 1.23 upstreamed WeatherSimulationParticles heightmap invalidation and Dispose.

    [Fact]
    public void ShippedVSEssentialsDll_ContainsAllWeatherAndCloudRuntimeOptimizations()
    {
        string? dllPath = TryFindPatchedEssentialsDll();
        if (dllPath == null)
        {
            return;
        }

        using var asm = AssemblyDefinition.ReadAssembly(dllPath);
        ModuleDefinition mod = asm.MainModule;

        // 1. WeatherSystemClient: OnRenderFrame has wind throttle
        TypeDefinition? wsc = mod.GetType("Vintagestory.GameContent.WeatherSystemClient");
        Assert.NotNull(wsc);
        MethodDefinition wscRender = wsc!.Methods.Single(m => m.Name == "OnRenderFrame" && m.Parameters.Count == 2);
        var renderFields = wscRender.Body.Instructions
            .Where(i => i.Operand is FieldReference)
            .Select(i => ((FieldReference)i.Operand).Name)
            .ToList();
        var renderCalls = wscRender.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).FullName)
            .ToList();
        Assert.Contains("optimumWindAccum", renderFields);
        Assert.Contains("optimumHasWind", renderFields);
        Assert.Contains("WeatherWindThrottle", renderFields);
        Assert.Contains("WeatherWindThrottleEnabled", renderFields);
        Assert.Contains(renderCalls, c => c.Contains("GetRainMapHeightAt"));

        // 3. CloudRenderer: constants, lastViewDistance, InitCloudTiles clamp, OnViewDistanceChanged skip
        TypeDefinition? cr = mod.GetType("Vintagestory.GameContent.CloudRenderer");
        Assert.NotNull(cr);
        FieldDefinition? maxVdField = cr!.Fields.SingleOrDefault(f => f.Name == "MaxCloudViewDistance");
        FieldDefinition? maxDistField = cr.Fields.SingleOrDefault(f => f.Name == "MaxCloudDistance");
        Assert.NotNull(maxVdField);
        Assert.NotNull(maxDistField);
        Assert.Equal(512, maxVdField!.Constant);
        Assert.Equal(4096, maxDistField!.Constant);
        Assert.Contains(cr.Fields, f => f.Name == "lastViewDistance");

        MethodDefinition initClouds = cr.Methods.Single(m => m.Name == "InitCloudTiles" && m.Parameters.Count == 1);
        Assert.Contains(initClouds.Body.Instructions, i => i.Operand is FieldReference fr && fr.Name == "lastViewDistance");
        Assert.Contains(initClouds.Body.Instructions, i => i.Operand is MethodReference mr && mr.FullName.Contains("System.Math::Min(System.Int32,System.Int32)"));

        MethodDefinition onVdChanged = cr.Methods.Single(m => m.Name == "OnViewDistanceChanged" && m.Parameters.Count == 1);
        Assert.Contains(onVdChanged.Body.Instructions, i => i.Operand is FieldReference fr && fr.Name == "lastViewDistance");
    }
}
