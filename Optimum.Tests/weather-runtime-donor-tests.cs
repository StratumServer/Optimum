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

    [Fact]
    public void WeatherSimulationParticles_InvalidatesWithin32BlocksWithoutZeroOverflow()
    {
        var particles = (WeatherSimulationParticles)RuntimeHelpers.GetUninitializedObject(typeof(WeatherSimulationParticles));
        MethodInfo onBlockChanged = typeof(WeatherSimulationParticles).GetMethod(
            "OnBlockChanged",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        MethodInfo resetCache = typeof(WeatherSimulationParticles).GetMethod(
            "ResetHeightMapCache",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.NotNull(onBlockChanged);
        Assert.NotNull(resetCache);

        // Standing at X=0, Z=0 after reset must never throw OverflowException on block changes.
        resetCache.Invoke(particles, null);
        int genAfterReset = (int)GetField(particles, "optimumHeightmapGeneration");
        onBlockChanged.Invoke(particles, new object?[] { new BlockPos(0, 100, 0, 0), null });
        Assert.Equal(genAfterReset + 1, (int)GetField(particles, "optimumHeightmapGeneration"));
        Assert.False((bool)GetField(particles, "optimumHeightmapCenterValid"));

        // Mark valid at (0, 0): block change outside 32 blocks keeps cache valid.
        SetField(particles, "optimumLastHeightmapCenterX", 0);
        SetField(particles, "optimumLastHeightmapCenterZ", 0);
        SetField(particles, "optimumHeightmapCenterValid", true);
        int genValid = (int)GetField(particles, "optimumHeightmapGeneration");

        onBlockChanged.Invoke(particles, new object?[] { new BlockPos(40, 100, 0, 0), null });
        Assert.True((bool)GetField(particles, "optimumHeightmapCenterValid"));
        Assert.Equal(genValid, (int)GetField(particles, "optimumHeightmapGeneration"));

        // Block change within 32 blocks invalidates and increments generation.
        onBlockChanged.Invoke(particles, new object?[] { new BlockPos(32, 100, -32, 0), null });
        Assert.False((bool)GetField(particles, "optimumHeightmapCenterValid"));
        Assert.Equal(genValid + 1, (int)GetField(particles, "optimumHeightmapGeneration"));

        // Null BlockPos is ignored safely.
        onBlockChanged.Invoke(particles, new object?[] { null, null });
    }

    [Fact]
    public void WeatherSystemClient_DisposeDisposesParticlesWithoutThrowing()
    {
        var client = (WeatherSystemClient)RuntimeHelpers.GetUninitializedObject(typeof(WeatherSystemClient));
        var particles = (WeatherSimulationParticles)RuntimeHelpers.GetUninitializedObject(typeof(WeatherSimulationParticles));
        SetField(particles, "optimumHeightmapCenterValid", true);
        client.simParticles = particles;

        client.Dispose();
        Assert.False((bool)GetField(particles, "optimumHeightmapCenterValid"));
    }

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

        // 1. WeatherSimulationParticles: fields, helper methods, Initialize, asyncParticleSpawn, SpawnRainParticles
        TypeDefinition? wsp = mod.GetType("Vintagestory.GameContent.WeatherSimulationParticles");
        Assert.NotNull(wsp);
        Assert.Contains(wsp!.Fields, f => f.Name == "optimumLastHeightmapCenterX");
        Assert.Contains(wsp.Fields, f => f.Name == "optimumLastHeightmapCenterZ");
        Assert.Contains(wsp.Fields, f => f.Name == "optimumHeightmapCenterValid");
        Assert.Contains(wsp.Fields, f => f.Name == "optimumHeightmapGeneration");
        Assert.Contains(wsp.Fields, f => f.Name == "optimumCachedHeightmapGeneration");
        Assert.Contains(wsp.Methods, m => m.Name == "OnBlockChanged" && m.Parameters.Count == 2);
        Assert.Contains(wsp.Methods, m => m.Name == "ResetHeightMapCache" && m.Parameters.Count == 0);
        Assert.Contains(wsp.Methods, m => m.Name == "Dispose" && m.Parameters.Count == 0);

        MethodDefinition initMethod = wsp.Methods.Single(m => m.Name == "Initialize" && m.Parameters.Count == 0);
        var initCalls = initMethod.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).FullName)
            .ToList();
        Assert.Contains(initCalls, c => c.Contains("WeatherSimulationParticles::ResetHeightMapCache()"));
        Assert.Contains(initCalls, c => c.Contains("add_BlockChanged"));
        Assert.Contains(initCalls, c => c.Contains("add_LeaveWorld"));
        Assert.Contains(initCalls, c => c.Contains("System.Array::Clear("));

        MethodDefinition asyncSpawn = wsp.Methods.Single(m => m.Name == "asyncParticleSpawn" && m.Parameters.Count == 2);
        var asyncSpawnFields = asyncSpawn.Body.Instructions
            .Where(i => i.Operand is FieldReference)
            .Select(i => ((FieldReference)i.Operand).Name)
            .ToList();
        var asyncSpawnCalls = asyncSpawn.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).FullName)
            .ToList();
        Assert.Contains("optimumHeightmapGeneration", asyncSpawnFields);
        Assert.Contains("optimumCachedHeightmapGeneration", asyncSpawnFields);
        Assert.Contains("optimumHeightmapCenterValid", asyncSpawnFields);
        Assert.Contains(asyncSpawnCalls, c => c.Contains("System.Threading.Volatile::Read"));
        Assert.Contains(asyncSpawnCalls, c => c.Contains("System.Threading.Volatile::Write"));
        Assert.Contains(asyncSpawnCalls, c => c.Contains("System.Threading.Interlocked::MemoryBarrier"));

        MethodDefinition spawnRain = wsp.Methods.Single(m => m.Name == "SpawnRainParticles" && m.Parameters.Count == 6);
        var spawnRainNewObjs = spawnRain.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Newobj && i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).DeclaringType.FullName)
            .ToList();
        Assert.DoesNotContain("Vintagestory.API.MathTools.Vec3f", spawnRainNewObjs);

        // 2. WeatherSystemClient: Dispose calls simParticles.Dispose(), OnRenderFrame has wind throttle
        TypeDefinition? wsc = mod.GetType("Vintagestory.GameContent.WeatherSystemClient");
        Assert.NotNull(wsc);
        MethodDefinition wscDispose = wsc!.Methods.Single(m => m.Name == "Dispose" && m.Parameters.Count == 0);
        var disposeCalls = wscDispose.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).FullName)
            .ToList();
        Assert.Contains(disposeCalls, c => c.Contains("WeatherSimulationParticles::Dispose()"));

        MethodDefinition wscRender = wsc.Methods.Single(m => m.Name == "OnRenderFrame" && m.Parameters.Count == 2);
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
