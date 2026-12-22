using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Xunit;

namespace Optimum.Tests;

public sealed class UpdateCheckerPatchDeliveryTests
{
    private static string ResolveLibAssemblyPath()
    {
        string programCs = PatchReader.FindRepositoryFile("Optimum.Patcher/Program.cs");
        string repoRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(programCs)!, ".."));
        string[] candidates =
        {
            Path.Combine(repoRoot, "build", "VintagestoryLib", "bin", "Release", "net10.0", "VintagestoryLib-patched.dll"),
            Path.Combine(repoRoot, "build", "VintagestoryLib", "bin", "Debug", "net10.0", "VintagestoryLib-patched.dll"),
            Path.Combine(repoRoot, "build", "VintagestoryLib", "bin", "Release", "net10.0", "VintagestoryLib.dll"),
            Path.Combine(repoRoot, "build", "VintagestoryLib", "bin", "Debug", "net10.0", "VintagestoryLib.dll"),
            Path.Combine(AppContext.BaseDirectory, "VintagestoryLib.dll"),
        };
        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException("Neither VintagestoryLib-patched.dll nor donor VintagestoryLib.dll was found.");
    }

    [Fact]
    public void LibInjectsUpdateTypesAndRegistersRefreshBeforeReadingSnapshot()
    {
        string patcherProgram = File.ReadAllText(PatchReader.FindRepositoryFile("Optimum.Patcher/Program.cs"));
        Assert.Contains("\"Optimum.OptimumUpdateChecker\"", patcherProgram);
        Assert.Contains("\"Optimum.OptimumUpdateUi\"", patcherProgram);
        Assert.Contains("\"Optimum.Update.UpdateCheckResult\"", patcherProgram);

        string libPath = ResolveLibAssemblyPath();
        using var lib = AssemblyDefinition.ReadAssembly(libPath);

        TypeDefinition checker = lib.MainModule.GetType("Optimum.OptimumUpdateChecker");
        TypeDefinition ui = lib.MainModule.GetType("Optimum.OptimumUpdateUi");
        TypeDefinition checkResult = lib.MainModule.GetType("Optimum.Update.UpdateCheckResult");
        TypeDefinition stager = lib.MainModule.GetType("Optimum.Update.OverlayStager");
        TypeDefinition mainMenu = lib.MainModule.GetType("Vintagestory.Client.GuiCompositeMainMenuLeft");

        Assert.NotNull(checker);
        Assert.NotNull(ui);
        Assert.NotNull(checkResult);
        Assert.NotNull(stager);
        Assert.NotNull(mainMenu);

        // Verify volatile snapshot field and coherent TryGetAvailableUpdate reader exist.
        FieldDefinition? snapshotField = checker!.Fields.SingleOrDefault(f => f.Name == "snapshot");
        Assert.NotNull(snapshotField);
        Assert.IsType<RequiredModifierType>(snapshotField!.FieldType);
        Assert.Equal("System.Runtime.CompilerServices.IsVolatile", ((RequiredModifierType)snapshotField.FieldType).ModifierType.FullName);

        // Verify ReadRunningGameVersion reads VintagestoryAPI.dll metadata via reflection instead of const inlining alone.
        MethodDefinition readVersion = checker.Methods.Single(m => m.Name == "ReadRunningGameVersion");
        var readVersionCalls = readVersion.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name)
            .ToArray();
        Assert.Contains("GetField", readVersionCalls);
        Assert.Contains("GetRawConstantValue", readVersionCalls);

        // Verify GuiCompositeMainMenuLeft.Compose registers SetRefresh before reading the update snapshot or MenuHtml.
        MethodDefinition compose = mainMenu!.Methods.Single(m => m.Name == "Compose");
        var callNames = compose.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name)
            .ToList();
        int setRefreshIndex = callNames.IndexOf("SetRefresh");
        int snapshotIndex = callNames.IndexOf("TryGetAvailableUpdate");
        int menuHtmlIndex = callNames.IndexOf("MenuHtml");
        Assert.True(setRefreshIndex >= 0, "Compose must call OptimumUpdateUi.SetRefresh");
        Assert.True(snapshotIndex > setRefreshIndex, "SetRefresh must precede TryGetAvailableUpdate to avoid losing mid-compose refreshes");
        Assert.True(menuHtmlIndex > snapshotIndex, "MenuHtml must use the snapshot read from TryGetAvailableUpdate");

        // Verify MenuHtml handles terminal failures without a retry link and reads updater state coherently.
        MethodDefinition menuHtml = ui!.Methods.Single(m => m.Name == "MenuHtml");
        var menuHtmlCalls = menuHtml.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name)
            .ToArray();
        var menuHtmlStrings = menuHtml.Body.Instructions
            .Where(i => i.OpCode == OpCodes.Ldstr && i.Operand is string)
            .Select(i => (string)i.Operand)
            .ToArray();
        Assert.Contains("GetUiState", menuHtmlCalls);
        Assert.Contains("IsTerminal", menuHtmlCalls);
        Assert.Contains("optimum-update-unsupported-game", menuHtmlStrings);
    }

    [Fact]
    public void LocalizationDefinesUnsupportedGameUpdateKey()
    {
        string en = File.ReadAllText(PatchReader.FindRepositoryFile("sources/lang/en.json"));
        string ptBr = File.ReadAllText(PatchReader.FindRepositoryFile("sources/lang/pt-br.json"));
        Assert.Contains("\"optimum-update-unsupported-game\"", en);
        Assert.Contains("\"optimum-update-unsupported-game\"", ptBr);
    }
}
