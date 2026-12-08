using System;
using System.IO;
using Xunit;

namespace Optimum.Tests;

public sealed class BlockAnvilTests
{
    [Fact]
    public void BlockAnvilPatch_ProvidesSinglePassPrewarming()
    {
        string patchPath = PatchReader.FindRepositoryFile(
            "patches/VSSurvivalMod/Block/BlockAnvil.cs.patch");
        Assert.True(File.Exists(patchPath), "BlockAnvil.cs.patch must exist");
        string patched = PatchReader.ReadPatchedContent(patchPath);

        Assert.Contains("PrewarmAnvilInteractions", patched);
        Assert.Contains("BuildInteractions", patched);
        Assert.Contains("workableByTier[t]", patched);
        Assert.Contains("cache[\"anvilBlockInteractions\" + t]", patched);
    }

    [Fact]
    public void BlockAnvilPatch_DefersPrewarmingToLevelFinalizeAndGuardsExceptions()
    {
        string patchPath = PatchReader.FindRepositoryFile(
            "patches/VSSurvivalMod/Block/BlockAnvil.cs.patch");
        Assert.True(File.Exists(patchPath), "BlockAnvil.cs.patch must exist");
        string patched = PatchReader.ReadPatchedContent(patchPath);

        Assert.Contains("capi.ObjectCache[\"optimumAnvilPrewarmHooked\"] = true;", patched);
        Assert.Contains("capi.Event.LevelFinalize += () => PrewarmAnvilInteractions(capi);", patched);
        Assert.Contains("cache[\"optimumAnvilInteractionsPrewarmed\"] = true;", patched);
        Assert.Contains("workable.GetRequiredAnvilTier(stack)", patched);
        Assert.Contains("catch", patched);
        Assert.DoesNotContain("s_prewarmed", patched);
        Assert.DoesNotContain("s_prewarmLock", patched);
    }
}
