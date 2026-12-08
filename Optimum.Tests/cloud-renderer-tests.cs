using System;
using System.IO;
using Xunit;

namespace Optimum.Tests;

public sealed class CloudRendererTests
{
    [Theory]
    [InlineData("patches/VSEssentials/Systems/Weather/CloudRenderer.cs.patch")]
    [InlineData("patches/runtime/VSEssentials/Vintagestory/GameContent/CloudRenderer.cs.patch")]
    public void CloudRendererPatch_DecouplesCloudDistanceAndAvoidsRedundantRebuilds(string relativePatchPath)
    {
        string patchPath = PatchReader.FindRepositoryFile(relativePatchPath);
        Assert.True(File.Exists(patchPath), $"{relativePatchPath} must exist");
        string patched = PatchReader.ReadPatchedContent(patchPath);

        // Verify cloud view distance clamp
        Assert.Contains("public const int MaxCloudViewDistance = 512;", patched);
        Assert.Contains("public const int MaxCloudDistance = 8 * MaxCloudViewDistance;", patched);
        Assert.Contains("int effectiveDistance = Math.Min(viewDistance, MaxCloudDistance);", patched);
        Assert.Contains("CloudTileLength = GameMath.Clamp(effectiveDistance /", patched);

        // Verify redundant rebuild avoidance
        Assert.Contains("if (lastViewDistance >= MaxCloudViewDistance && newValue >= MaxCloudViewDistance)", patched);
        Assert.Contains("lastViewDistance = newValue;", patched);
        Assert.Contains("requireTileRebuild = true;", patched);
    }
}
