using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Cairo;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Optimum.Patcher;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Xunit;

namespace Optimum.Tests;

// Issue #737: HUD mods assign GuiElementDynamicText.Text and call RecomposeText(false) on every tick or frame
// even when text, font styling, bounds, padding, and GUI scale are unchanged.
[Collection("GUI metrics")]
public sealed class GuiDynamicTextSameStateTests
{
    private const string PatchPath = "patches/VintagestoryApi/Client/UI/Elements/Impl/Interactive/Text/GuiElementDynamicText.cs.patch";

    [Fact]
    public void Patch_SkipsUnchangedState_AndInvalidatesOnForceRedrawAndDispose()
    {
        string patched = PatchReader.ReadPatch(PatchPath);
        Assert.Contains("private object optimumComposedStamp;", patched);
        Assert.Contains("OptimumApiBridge.DynamicTextCanSkipRecompose(", patched);
        Assert.Contains("OptimumApiBridge.DynamicTextCaptureStamp(", patched);
        Assert.Contains("OptimumApiBridge.DynamicTextInvalidateStamp(", patched);
        Assert.Contains("if (forceRedraw) OptimumApiBridge.DynamicTextInvalidateStamp(optimumComposedStamp);", patched);

        string patcher = File.ReadAllText(PatchReader.FindRepositoryFile("Optimum.Patcher/api-patcher.cs"));
        Assert.Contains("PatchGuiDynamicTextSameState(", patcher);
        Assert.Contains("if (guiDynamicTextPatches != 5)", patcher);
    }

    [Fact]
    public void PatchGuiDynamicTextSameState_GuardsRecomposeText_StampsSyncUpload_AndPassesIlVerification()
    {
        string? vanillaApiPath = FindVanillaApi();
        if (vanillaApiPath == null) return;

        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string contractsPath = PatchReader.FindRepositoryFile($"bin/{configuration}/net10.0/Optimum.Api.Contracts.dll");

        using var vanilla = AssemblyDefinition.ReadAssembly(vanillaApiPath);
        using var contracts = AssemblyDefinition.ReadAssembly(contractsPath);

        Assert.Equal(5, ApiPatcher.PatchGuiDynamicTextSameState(vanilla.MainModule, contracts.MainModule));
        Assert.Empty(IlStackVerifier.VerifyModule(vanilla.MainModule));

        var dynamicText = vanilla.MainModule.GetType("Vintagestory.API.Client.GuiElementDynamicText")!;
        Assert.Contains(dynamicText.Fields, f => f.Name == "optimumComposedStamp" && f.FieldType.MetadataType == MetadataType.Object && f.IsPrivate);

        var recompose = dynamicText.Methods.Single(m => m.Name == "RecomposeText" && m.Parameters.Count == 1);
        var instructions = recompose.Body.Instructions.ToList();
        int skipIdx = instructions.FindIndex(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "DynamicTextCanSkipRecompose");
        int earlyRetIdx = instructions.FindIndex(skipIdx, i => i.OpCode == OpCodes.Ret);
        int generateIdx = instructions.FindIndex(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "generateTexture");
        int captureIdx = instructions.FindIndex(i => i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "DynamicTextCaptureStamp");

        Assert.True(skipIdx > 0, "RecomposeText must call DynamicTextCanSkipRecompose at entry.");
        Assert.True(earlyRetIdx > skipIdx && earlyRetIdx < generateIdx, "RecomposeText must return early before recomposing.");
        Assert.True(captureIdx > generateIdx, "RecomposeText must capture the updated stamp after synchronous generateTexture.");

        // Async main-thread callback must invalidate the stamp after generateTexture so a late upload into a reused
        // TextureId cannot leave a stale synchronous stamp behind.
        var asyncCallback = dynamicText.NestedTypes
            .SelectMany(t => t.Methods)
            .Single(m => m.HasBody && m.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "generateTexture"));
        var asyncInstrs = asyncCallback.Body.Instructions.ToList();
        int asyncGenIdx = asyncInstrs.FindIndex(i => i.Operand is MethodReference mr && mr.Name == "generateTexture");
        int asyncInvIdx = asyncInstrs.FindIndex(i => i.Operand is MethodReference mr && mr.Name == "DynamicTextInvalidateStamp");
        Assert.True(asyncInvIdx > asyncGenIdx, "Async callback must invalidate optimumComposedStamp after generateTexture.");

        var setNewText = dynamicText.Methods.Single(m => m.Name == "SetNewText" && m.Parameters.Count == 4);
        Assert.Contains(setNewText.Body.Instructions.Take(8), i =>
            i.OpCode == OpCodes.Call && i.Operand is MethodReference mr && mr.Name == "DynamicTextInvalidateStamp");

        var dispose = dynamicText.Methods.Single(m => m.Name == "Dispose" && m.Parameters.Count == 0);
        Assert.Contains(dispose.Body.Instructions.Take(5), i =>
            i.OpCode == OpCodes.Stfld && i.Operand is FieldReference fr && fr.Name == "optimumComposedStamp");
    }

    [Fact]
    public void DynamicTextStamp_SkipsIdenticalState_ReusesStampInPlace_AndInvalidatesOnEveryMutatedInput()
    {
        float originalScale = RuntimeEnv.GUIScale;
        string originalLocale = Lang.CurrentLocale;
        try
        {
            RuntimeEnv.GUIScale = 1.0f;
            Lang.ChangeLanguage("en");

            var bounds = ElementBounds.Fixed(0, 0, 120, 32);
            bounds.CalcWorldBounds();

            var color = new double[] { 1.0, 1.0, 1.0, 1.0 };
            var strokeColor = new double[] { 0.0, 0.0, 0.0, 0.5 };
            var font = new CairoFont(16.0, "Sans", color, strokeColor)
                .WithWeight(FontWeight.Bold)
                .WithSlant(FontSlant.Normal)
                .WithOrientation(EnumTextOrientation.Center)
                .WithStroke(strokeColor, 2.0)
                .WithLineHeightMultiplier(1.1);

            var texture = new LoadedTexture(null!) { TextureId = 42, Width = 120, Height = 32 };

            // Initial null stamp never skips.
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                null, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));

            object? stamp = OptimumApiBridge.DynamicTextCaptureStamp(
                null, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture);
            Assert.NotNull(stamp);

            // Identical state skips.
            Assert.True(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));

            // Re-capturing reuses the same stamp object in place (zero steady-state allocation).
            object? reused = OptimumApiBridge.DynamicTextCaptureStamp(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture);
            Assert.Same(stamp, reused);

            // 1. Text changes (including empty string).
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:35", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));

            // 2. GUI scale changes.
            RuntimeEnv.GUIScale = 1.25f;
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            RuntimeEnv.GUIScale = 1.0f;

            // 3. Layout flags / orientation / padding / bounds.
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", true, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Left, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 4f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));

            bounds.fixedWidth = 140;
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            bounds.fixedWidth = 120;

            // 4. In-place CairoFont mutation (GuiDialogBlockEntityFirepit pattern).
            font.WithFontSize(12f);
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            font.WithFontSize(16f);

            // 5. FontWeight, Slant, Fontname, StrokeWidth, LineHeightMultiplier, RenderTwice.
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)FontWeight.Normal, (int)font.Slant, texture));
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)FontSlant.Italic, texture));

            font.Fontname = "Serif";
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            font.Fontname = "Sans";

            font.StrokeWidth = 0.0;
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            font.StrokeWidth = 2.0;

            font.LineHeightMultiplier = 1.3;
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            font.LineHeightMultiplier = 1.1;

            font.RenderTwice = true;
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            font.RenderTwice = false;

            // 6. In-place array element mutation of Color and StrokeColor.
            color[3] = 0.5;
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            color[3] = 1.0;

            strokeColor[3] = 0.25;
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            strokeColor[3] = 0.5;

            // 7. Locale switch (e.g. en -> ja changes LineBreakBehavior in TextDrawUtil.LineizeCore).
            Lang.ChangeLanguage("ja");
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            Lang.ChangeLanguage("en");

            // 8. TextureId zero, externally replaced, resized, or Disposed.
            texture.Width = 100;
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            texture.Width = 120;

            texture.Height = 24;
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            texture.Height = 32;

            texture.TextureId = 0;
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            texture.TextureId = 99;
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            texture.TextureId = 42;
            Assert.True(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));

            // 9. In-place invalidation (forceRedraw / async callback) forces recomposition while preserving stamp reuse.
            OptimumApiBridge.DynamicTextInvalidateStamp(stamp);
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
            object? afterInvalidate = OptimumApiBridge.DynamicTextCaptureStamp(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture);
            Assert.Same(stamp, afterInvalidate);
            Assert.True(OptimumApiBridge.DynamicTextCanSkipRecompose(
                afterInvalidate, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));

            FieldInfo disposedField = typeof(LoadedTexture).GetField("disposed", BindingFlags.Instance | BindingFlags.NonPublic)!;
            disposedField.SetValue(texture, true);
            Assert.False(OptimumApiBridge.DynamicTextCanSkipRecompose(
                stamp, "12:34", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));

            // Empty string also skips cleanly once composed.
            disposedField.SetValue(texture, false);
            object? emptyStamp = OptimumApiBridge.DynamicTextCaptureStamp(
                stamp, "", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture);
            Assert.Same(stamp, emptyStamp);
            Assert.True(OptimumApiBridge.DynamicTextCanSkipRecompose(
                emptyStamp, "", false, EnumTextOrientation.Center, 0f, bounds, font, (int)font.FontWeight, (int)font.Slant, texture));
        }
        finally
        {
            RuntimeEnv.GUIScale = originalScale;
            Lang.ChangeLanguage(originalLocale);
        }
    }

    private static string? FindVanillaApi()
    {
        foreach (string relative in new[]
        {
            ".vanilla/win-x64/runtime-donors/VintagestoryAPI.dll",
            ".vanilla/win-x64/vintagestory/VintagestoryAPI.dll",
        })
        {
            try
            {
                return PatchReader.FindRepositoryFile(relative);
            }
            catch (FileNotFoundException)
            {
            }
        }

        return null;
    }
}
