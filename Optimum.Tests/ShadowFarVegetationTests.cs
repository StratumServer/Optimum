using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Optimum.Tests;

public sealed class ShadowFarVegetationTests
{
    [Fact]
    public void ChunkRendererPatch_AllModifiedMethodsAndInjectedMembersAreRegisteredInPatcher()
    {
        string cecilList = File.ReadAllText(PatchReader.FindRepositoryFile(Path.Combine("patches", "cecil-owned.list")));
        Assert.Contains("patches/VintagestoryLib/Vintagestory.Client.NoObf/ChunkRenderer.cs.patch", cecilList);

        string programCs = File.ReadAllText(PatchReader.FindRepositoryFile(Path.Combine("Optimum.Patcher", "Program.cs")));
        string[] expectedTargets =
        {
            "\"Vintagestory.Client.NoObf.ChunkRenderer\", \"RenderShadow\", 1",
            "\"Vintagestory.Client.NoObf.ChunkRenderer\", \"RenderOpaque\", 1",
            "\"Vintagestory.Client.NoObf.ChunkRenderer\", \"OnBeforeRenderOpaque\", 1",
            "\"Vintagestory.Client.NoObf.ChunkRenderer\", \"RuntimeAddBlockTextureAtlas\", 1",
            "\"Vintagestory.Client.NoObf.ChunkRenderer\", \"SwapVisibleBuffers\", 0",
            "\"Vintagestory.Client.NoObf.ChunkRenderer\", \"RemoveDataPoolLocations\", 1",
            "\"Vintagestory.Client.NoObf.ChunkRenderer\", \"AddTesselatedChunk\", 2",
        };
        foreach (string target in expectedTargets)
        {
            Assert.Contains(target, programCs);
        }

        string[] expectedInjectedMembers =
        {
            "\"chunkOriginScratch\"",
            "\"centerPoolLocationsScratch\"",
            "\"edgePoolLocationsScratch\"",
            "\"optimumTextureLodBias\"",
            "\"ApplyOptimumTextureLodBias\"",
            "\"ApplyOptimumCustomSamplerLodBias\"",
            "\"ApplyOptimumProgramSamplerLodBias\"",
            "\"optimumTerrainShadowGen\"",
        };
        foreach (string member in expectedInjectedMembers)
        {
            Assert.Contains(member, programCs);
        }
    }

    [Fact]
    public void PatchedVintagestoryLib_TransplantsChunkRendererRenderShadowWithQualityAndConfigGate()
    {
        string? tempPatchedPath = null;
        try
        {
            string patchedPath = ResolveOrBuildPatchedVintagestoryLibPath(out tempPatchedPath);
            using var asm = AssemblyDefinition.ReadAssembly(patchedPath);

            var chunkType = asm.MainModule.GetType("Vintagestory.Client.NoObf.ChunkRenderer");
            Assert.NotNull(chunkType);

            var renderShadow = chunkType!.Methods.Single(m => m.Name == "RenderShadow" && m.Parameters.Count == 1);
            Assert.True(HasShadowFarVegetationGate(renderShadow),
                "Patched ChunkRenderer::RenderShadow must call ClientSettings::get_OptimumShadowFarVegetation and reference OptimumDiagnostics::ShadowFarVegetation.");

            var instrs = renderShadow.Body.Instructions;

            // Verify AmbientManager.ShadowQuality > 1 is checked before ClientSettings.ShadowMapQuality > 1.
            int ambientQualityIdx = FindInstructionIndex(instrs, i =>
                i.OpCode == OpCodes.Ldfld &&
                i.Operand is FieldReference fr &&
                fr.DeclaringType.FullName == "Vintagestory.Client.NoObf.AmbientManager" &&
                fr.Name == "ShadowQuality");
            Assert.True(ambientQualityIdx >= 0, "RenderShadow must check AmbientManager.ShadowQuality.");
            AssertFollowedByGreaterThanOneBranch(instrs, ambientQualityIdx);

            int settingsQualityIdx = FindInstructionIndex(instrs, i =>
                (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                i.Operand is MethodReference mr &&
                mr.DeclaringType.FullName == "Vintagestory.Client.NoObf.ClientSettings" &&
                mr.Name == "get_ShadowMapQuality");
            Assert.True(settingsQualityIdx > ambientQualityIdx,
                "RenderShadow must check ClientSettings.ShadowMapQuality > 1 after AmbientManager.ShadowQuality > 1.");
            AssertFollowedByGreaterThanOneBranch(instrs, settingsQualityIdx);

            // Verify Skip() and Hit() calls and structural control flow around poolsByRenderPass[2] (BlendNoCull).
            int skipIdx = FindInstructionIndex(instrs, i =>
                (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                i.Operand is MethodReference mr &&
                mr.DeclaringType.FullName == "Vintagestory.API.Config.OptimumDiagnostics/HitSkipCounter" &&
                mr.Name == "Skip");
            Assert.True(skipIdx > settingsQualityIdx, "Skip() must follow the config and shadow quality gate.");

            int hitIdx = FindInstructionIndex(instrs, i =>
                (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                i.Operand is MethodReference mr &&
                mr.DeclaringType.FullName == "Vintagestory.API.Config.OptimumDiagnostics/HitSkipCounter" &&
                mr.Name == "Hit");
            Assert.True(hitIdx > skipIdx, "Hit() must live in the else branch after Skip().");

            // Hit() must be conditionally skipped when !isShadowFar (so ShadowNear does not increment Hit()).
            bool hasConditionalBranchBeforeHit = false;
            for (int idx = skipIdx + 1; idx < hitIdx; idx++)
            {
                if (instrs[idx].OpCode == OpCodes.Brfalse || instrs[idx].OpCode == OpCodes.Brfalse_S)
                {
                    if (instrs[idx].Operand is Instruction target && target.Offset > instrs[hitIdx].Offset)
                    {
                        hasConditionalBranchBeforeHit = true;
                        break;
                    }
                }
            }
            Assert.True(hasConditionalBranchBeforeHit, "Hit() must be gated by isShadowFar so ShadowNear does not pollute ShadowFarVegetation hits.");

            // The branch immediately after Skip() must jump past poolsByRenderPass[2] and land before poolsByRenderPass[1].
            Instruction branchAfterSkip = instrs[skipIdx + 1];
            Assert.True(branchAfterSkip.OpCode == OpCodes.Br || branchAfterSkip.OpCode == OpCodes.Br_S,
                $"Expected unconditional branch after Skip(), found {branchAfterSkip.OpCode}.");
            Instruction skipTarget = Assert.IsType<Instruction>(branchAfterSkip.Operand);

            int pass2LoadIdx = FindPoolsByRenderPassLoad(instrs, passIndex: 2, startIndex: hitIdx);
            Assert.True(pass2LoadIdx > hitIdx, "poolsByRenderPass[2] render loop must follow Hit() in the else branch.");
            Assert.True(skipTarget.Offset > instrs[pass2LoadIdx].Offset,
                "Skip() branch must jump past poolsByRenderPass[2] so BlendNoCull is skipped.");

            int pass1LoadIdx = FindPoolsByRenderPassLoad(instrs, passIndex: 1, startIndex: pass2LoadIdx + 1);
            Assert.True(pass1LoadIdx > pass2LoadIdx && instrs[pass1LoadIdx].Offset >= skipTarget.Offset,
                "poolsByRenderPass[1] (OpaqueNoCull) must remain outside the Skip() gate.");

            // RenderOpaque must remain transplanted alongside RenderShadow.
            var renderOpaque = chunkType.Methods.Single(m => m.Name == "RenderOpaque" && m.Parameters.Count == 1);
            Assert.Contains(renderOpaque.Body.Instructions, i =>
                (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
                i.Operand is MethodReference mr &&
                mr.Name == "BeginOpaquePass");
        }
        finally
        {
            if (tempPatchedPath != null && File.Exists(tempPatchedPath))
            {
                try { File.Delete(tempPatchedPath); } catch { }
            }
        }
    }

    [Fact]
    public void VanillaVintagestoryLib_DoesNotContainShadowFarVegetationGate()
    {
        string? vanillaLibPath = FindVanillaVintagestoryLibPath();
        Assert.NotNull(vanillaLibPath);

        using var asm = AssemblyDefinition.ReadAssembly(vanillaLibPath!);
        var chunkType = asm.MainModule.GetType("Vintagestory.Client.NoObf.ChunkRenderer");
        Assert.NotNull(chunkType);

        var renderShadow = chunkType!.Methods.Single(m => m.Name == "RenderShadow" && m.Parameters.Count == 1);
        Assert.False(HasShadowFarVegetationGate(renderShadow),
            "Vanilla ChunkRenderer::RenderShadow should fail the gate check so the IL regression test proves transplanting occurred.");
    }

    private static bool HasShadowFarVegetationGate(MethodDefinition method)
    {
        bool callsConfigGetter = method.Body.Instructions.Any(i =>
            (i.OpCode == OpCodes.Call || i.OpCode == OpCodes.Callvirt) &&
            i.Operand is MethodReference mr &&
            mr.DeclaringType.FullName == "Vintagestory.Client.NoObf.ClientSettings" &&
            mr.Name == "get_OptimumShadowFarVegetation");

        bool loadsDiagnosticsCounter = method.Body.Instructions.Any(i =>
            i.OpCode == OpCodes.Ldsfld &&
            i.Operand is FieldReference fr &&
            fr.DeclaringType.FullName == "Vintagestory.API.Config.OptimumDiagnostics" &&
            fr.Name == "ShadowFarVegetation");

        return callsConfigGetter && loadsDiagnosticsCounter;
    }

    private static int FindInstructionIndex(Mono.Collections.Generic.Collection<Instruction> instrs, Func<Instruction, bool> predicate, int startIndex = 0)
    {
        for (int i = startIndex; i < instrs.Count; i++)
        {
            if (predicate(instrs[i])) return i;
        }
        return -1;
    }

    private static void AssertFollowedByGreaterThanOneBranch(Mono.Collections.Generic.Collection<Instruction> instrs, int loadIdx)
    {
        Assert.True(loadIdx + 2 < instrs.Count, "Expected comparison against constant 1 and conditional branch.");
        Assert.Equal(OpCodes.Ldc_I4_1, instrs[loadIdx + 1].OpCode);
        OpCode br = instrs[loadIdx + 2].OpCode;
        Assert.True(br == OpCodes.Ble || br == OpCodes.Ble_S || br == OpCodes.Bgt || br == OpCodes.Bgt_S,
            $"Expected > 1 / <= 1 branch after ldc.i4.1, found {br}.");
    }

    private static int FindPoolsByRenderPassLoad(Mono.Collections.Generic.Collection<Instruction> instrs, int passIndex, int startIndex)
    {
        OpCode expectedConst = passIndex switch
        {
            1 => OpCodes.Ldc_I4_1,
            2 => OpCodes.Ldc_I4_2,
            _ => throw new ArgumentOutOfRangeException(nameof(passIndex))
        };
        for (int i = startIndex; i + 2 < instrs.Count; i++)
        {
            if (instrs[i].OpCode == OpCodes.Ldfld &&
                instrs[i].Operand is FieldReference fr &&
                fr.Name == "poolsByRenderPass" &&
                instrs[i + 1].OpCode == expectedConst &&
                instrs[i + 2].OpCode == OpCodes.Ldelem_Ref)
            {
                return i;
            }
        }
        return -1;
    }

    private static string? FindVanillaVintagestoryLibPath()
    {
        return new[] { ".vanilla/win-x64/vintagestory/VintagestoryLib.vanilla.dll", ".vanilla/win-x64/vintagestory/VintagestoryLib.dll" }
            .Select(rel => { try { return PatchReader.FindRepositoryFile(rel); } catch (FileNotFoundException) { return null; } })
            .FirstOrDefault(p => p != null && File.Exists(p));
    }

    private static string ResolveOrBuildPatchedVintagestoryLibPath(out string? tempPatchedPath)
    {
        tempPatchedPath = null;
        string buildLibDir = Path.GetDirectoryName(PatchReader.FindRepositoryFile("build/VintagestoryLib/VintagestoryLib.csproj"))!;
        string? compiledLibPath = new[] { "Release", "Debug" }
            .Select(config => Path.GetFullPath(Path.Combine(buildLibDir, "bin", config, "net10.0", "VintagestoryLib.dll")))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        if (compiledLibPath == null)
        {
            throw new FileNotFoundException("Donor VintagestoryLib.dll was not found under build/VintagestoryLib/bin.");
        }
        string? vanillaLibPath = FindVanillaVintagestoryLibPath();
        if (vanillaLibPath == null)
        {
            throw new FileNotFoundException("Vanilla VintagestoryLib.dll not found under .vanilla/win-x64/vintagestory.");
        }
        // Always run Optimum.Patcher live against the current donor and patcher assembly
        // so stale on-disk VintagestoryLib-patched.dll files cannot mask regressions.
        tempPatchedPath = Path.Combine(Path.GetTempPath(), $"optimum-shadowfarveg-patched-{Guid.NewGuid():N}.dll");
        int exitCode = Optimum.Patcher.Program.Run(new[] { vanillaLibPath, compiledLibPath, tempPatchedPath });
        Assert.Equal(0, exitCode);
        return tempPatchedPath;
    }
}
