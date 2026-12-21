using System.IO;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// Coverage tests for the shader reload lifecycle in OptimumMapPageRenderer.
/// Validates that the renderer subscribes to shader reload events and recreates
/// its program when the engine triggers ReloadShaders(), which disposes all
/// registered shader programs.
/// </summary>
public sealed class MapShaderReloadCoverageTests
{
    [Fact]
    public void PageRendererSubscribesToReloadShaderEvent()
    {
        string source = Read("sources/VSEssentials/Systems/WorldMap/ChunkLayer/OptimumMapPageRenderer.cs");

        Assert.Contains("_capi.Event.ReloadShader += OnReloadShader", source);
    }

    [Fact]
    public void PageRendererUnsubscribesOnDispose()
    {
        string source = Read("sources/VSEssentials/Systems/WorldMap/ChunkLayer/OptimumMapPageRenderer.cs");

        Assert.Contains("_capi.Event.ReloadShader -= OnReloadShader", source);
    }

    [Fact]
    public void OnReloadShaderRecreatesTheProgram()
    {
        string source = Read("sources/VSEssentials/Systems/WorldMap/ChunkLayer/OptimumMapPageRenderer.cs");

        Assert.Contains("private bool OnReloadShader()", source);
        Assert.Contains("_shader?.Dispose();", source);
        Assert.Contains("CreateShader();", source);
        Assert.Contains("return _shaderReady;", source);
    }

    [Fact]
    public void OnReloadShaderSkipsWhenDisposed()
    {
        string source = Read("sources/VSEssentials/Systems/WorldMap/ChunkLayer/OptimumMapPageRenderer.cs");

        Assert.Contains("if (_disposed) return true;", source);
    }

    [Fact]
    public void ReadyPropertyChecksShaderDisposedState()
    {
        string source = Read("sources/VSEssentials/Systems/WorldMap/ChunkLayer/OptimumMapPageRenderer.cs");

        Assert.Contains("_shaderReady && _shader != null && !_shader.Disposed", source);
        Assert.Contains("_instanceVboId != 0", source);
    }

    [Fact]
    public void ExternalShaderCompatibilityDisablesThePageCacheFallback()
    {
        string config = Read("sources/VintagestoryApi/Config/OptimumConfig.cs");
        string pageCache = Read("sources/VSEssentials/Systems/WorldMap/ChunkLayer/OptimumMapPageCache.cs");
        string patch = PatchReader.ReadPatch(
            "patches/runtime/VSEssentials/Vintagestory/GameContent/ChunkMapLayer.cs.patch");

        Assert.Contains("EffectiveMapPageCache", config);
        Assert.Contains("!OptimumConfig.EffectiveMapPageCache", pageCache);
        Assert.Contains("OptimumConfig.EffectiveMapPageCache", patch);
    }

    [Fact]
    public void ChunkMapLayerRendersAllComponentsAfterInstancedPass()
    {
        string patch = PatchReader.ReadPatch(
            "patches/runtime/VSEssentials/Vintagestory/GameContent/ChunkMapLayer.cs.patch");

        // The instanced pass renders pages as a background layer at Z=50.01.
        // All loaded MultiChunkMapComponent instances render afterward at Z=50
        // (in front) so Harmony patches from mods like TerraTag still fire.
        Assert.Contains("pageRenderer.EndFrame(capi.Render.FrameWidth, capi.Render.FrameHeight);", patch);
        Assert.Contains("foreach (KeyValuePair<FastVec2i, MultiChunkMapComponent> item in loadedMapData)", patch);
        Assert.Contains("item.Value.Render(mapElem, dt);", patch);

        // Confirm no selective skip (old coverage-based culling removed)
        Assert.DoesNotContain("allCovered", patch);
        Assert.DoesNotContain("coveredPages", patch);
    }

    [Fact]
    public void MapPageCacheKeepsGpuResourcesAliveAcrossCloseAndReopen()
    {
        string patch = PatchReader.ReadPatch(
            "patches/runtime/VSEssentials/Vintagestory/GameContent/ChunkMapLayer.cs.patch");
        string modPatcher = Read("Optimum.Patcher/mod-patcher.cs");

        Assert.Contains("if (!OptimumConfig.EffectiveMapPageCache)", patch);
        Assert.Contains("pageCache?.FlushPendingGpuEvictions(pageTextureArray);", patch);
        Assert.Contains("if (OptimumConfig.EffectiveMapPageCache && pageRenderer != null && pageRenderer.Ready", patch);
        Assert.Contains("private void DisposeMapPageCacheResources()", patch);
        Assert.Contains("\"DisposeMapPageCacheResources\"", modPatcher);
        Assert.Contains("new(\"Vintagestory.GameContent.ChunkMapLayer\", \"Dispose\", 0)", modPatcher);

        int closeIdx = patch.IndexOf("public override void OnMapClosedClient()", System.StringComparison.Ordinal);
        int disposeIdx = patch.IndexOf("public override void Dispose()", System.StringComparison.Ordinal);
        Assert.True(closeIdx >= 0 && disposeIdx > closeIdx);
        string closeBody = patch.Substring(closeIdx, disposeIdx - closeIdx);
        Assert.DoesNotContain("pageRenderer?.Dispose();", closeBody);
        Assert.DoesNotContain("pageTextureArray?.Dispose();", closeBody);
        Assert.DoesNotContain("ClearPendingGpuUploads()", closeBody);
    }

    [Fact]
    public void PageRendererUsesOrphanedSubDataAndCleansUpOnCtorFailure()
    {
        string source = Read("sources/VSEssentials/Systems/WorldMap/ChunkLayer/OptimumMapPageRenderer.cs");

        Assert.Contains("GL.BufferData((BufferTarget)GL_ARRAY_BUFFER, capacityBytes, IntPtr.Zero, (BufferUsageHint)GL_DYNAMIC_DRAW);", source);
        Assert.Contains("GL.BufferSubData((BufferTarget)GL_ARRAY_BUFFER, IntPtr.Zero, byteSize, data);", source);
        Assert.Contains("ShouldGrowInstanceVbo(byteSize, capacityBytes)", source);
        Assert.Contains("catch\n        {\n            Dispose();\n            throw;\n        }", source);

        Assert.False(Vintagestory.GameContent.OptimumMapPageRenderer.ShouldGrowInstanceVbo(0, 2560));
        Assert.False(Vintagestory.GameContent.OptimumMapPageRenderer.ShouldGrowInstanceVbo(2560, 2560));
        Assert.True(Vintagestory.GameContent.OptimumMapPageRenderer.ShouldGrowInstanceVbo(2565, 2560));
    }

    private static string Read(string relativePath)
    {
        return File.ReadAllText(PatchReader.FindRepositoryFile(relativePath));
    }
}
