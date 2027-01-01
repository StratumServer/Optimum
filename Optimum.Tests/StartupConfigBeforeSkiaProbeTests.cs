using System;
using System.IO;
using System.Linq;
using System.Reflection;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Vintagestory.API.Config;
using Xunit;

namespace Optimum.Tests;

[Collection("OptimumConfig")]
public sealed class StartupConfigBeforeSkiaProbeTests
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

    private static Type LoadOptimumGuiGpuProbeBackendType()
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string libPath = PatchReader.FindRepositoryFile($"build/VintagestoryLib/bin/{configuration}/net10.0/VintagestoryLib.dll");
        Assembly lib = Assembly.LoadFrom(libPath);
        return lib.GetType("Vintagestory.Client.NoObf.OptimumGuiGpuProbeBackend", throwOnError: true)!;
    }

    private static MethodInfo GetNonPublicStaticMethod(Type type, string name)
    {
        MethodInfo? method = type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);
        return method!;
    }

    private static string GetStringConst(Type type, string name)
    {
        FieldInfo? field = type.GetField(name, BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.NotNull(field);
        return (string)field!.GetRawConstantValue()!;
    }

    [Fact]
    public void ClientProgramPatchOrdersEnsureOptimumDefaultsBeforeScreenManagerStart()
    {
        string patch = File.ReadAllText(PatchReader.FindRepositoryFile("patches/VintagestoryLib/Vintagestory.Client/ClientProgram.cs.patch"));
        int ensureIdx = patch.IndexOf("ClientPlatformWindows.EnsureOptimumDefaults();", StringComparison.Ordinal);
        int startIdx = patch.IndexOf("screenManager.Start(args, rawArgs);", StringComparison.Ordinal);
        Assert.True(ensureIdx >= 0, "ClientProgram.cs.patch must invoke ClientPlatformWindows.EnsureOptimumDefaults()");
        Assert.True(startIdx > ensureIdx, "EnsureOptimumDefaults() must run before screenManager.Start(args, rawArgs)");
    }

    [Fact]
    public void PatchedLibDeliversEarlyConfigLoadAccessibleVisibilityAndProbeFinallyGuard()
    {
        string libPath = ResolveLibAssemblyPath();
        using var lib = AssemblyDefinition.ReadAssembly(libPath);

        TypeDefinition? clientProgram = lib.MainModule.GetType("Vintagestory.Client.ClientProgram");
        TypeDefinition? platformWindows = lib.MainModule.GetType("Vintagestory.Client.NoObf.ClientPlatformWindows");
        TypeDefinition? probeBackend = lib.MainModule.GetType("Vintagestory.Client.NoObf.OptimumGuiGpuProbeBackend");
        TypeDefinition? settings = lib.MainModule.GetType("Vintagestory.Client.NoObf.GuiCompositeSettings");
        Assert.NotNull(clientProgram);
        Assert.NotNull(platformWindows);
        Assert.NotNull(probeBackend);
        Assert.NotNull(settings);

        MethodDefinition ensureDefaults = platformWindows!.Methods.Single(m => m.Name == "EnsureOptimumDefaults" && m.Parameters.Count == 0);
        Assert.True(ensureDefaults.IsStatic && (ensureDefaults.IsAssembly || ensureDefaults.IsPublic),
            "ClientPlatformWindows.EnsureOptimumDefaults must be internal or public static so ClientProgram.Start can call it without MethodAccessException.");

        MethodDefinition startMethod = clientProgram!.Methods.Single(m => m.Name == "Start" && m.Parameters.Count == 2);
        var startCalls = startMethod.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).DeclaringType.Name + "." + ((MethodReference)i.Operand).Name)
            .ToList();

        int ensureIdx = startCalls.IndexOf("ClientPlatformWindows.EnsureOptimumDefaults");
        int screenStartIdx = startCalls.IndexOf("ScreenManager.Start");
        Assert.True(ensureIdx >= 0, "ClientProgram.Start must call ClientPlatformWindows.EnsureOptimumDefaults");
        Assert.True(screenStartIdx > ensureIdx, "EnsureOptimumDefaults must precede ScreenManager.Start in ClientProgram.Start");

        MethodDefinition tryRunOnce = probeBackend!.Methods.Single(m => m.Name == "TryRunOnce");
        var probeCallInstrs = tryRunOnce.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => (Instruction: i, Name: ((MethodReference)i.Operand).Name))
            .ToList();

        int compareExchangeIdx = probeCallInstrs.FindIndex(c => c.Name == "CompareExchange");
        int certifiedIdx = probeCallInstrs.FindIndex(c => c.Name == "MatchesCertifiedDevice");
        int consumeIdx = probeCallInstrs.FindIndex(c => c.Name == "ConsumePreviousProbeCrashBreadcrumb");
        int writeIdx = probeCallInstrs.FindIndex(c => c.Name == "TryWriteProbeBreadcrumb");
        int runProbeIdx = probeCallInstrs.FindIndex(c => c.Name == "RunProbe");
        int clearIdx = probeCallInstrs.FindIndex(c => c.Name == "ClearProbeBreadcrumb");

        Assert.True(compareExchangeIdx >= 0 && certifiedIdx > compareExchangeIdx,
            "TryRunOnce must latch attempted via Interlocked.CompareExchange before MatchesCertifiedDevice.");
        Assert.True(consumeIdx >= 0 && writeIdx > consumeIdx && runProbeIdx > writeIdx && clearIdx > runProbeIdx,
            "TryRunOnce must check any prior crash breadcrumb, write a new breadcrumb before RunProbe, and clear it afterwards.");

        Instruction clearInstr = probeCallInstrs[clearIdx].Instruction;
        Assert.Contains(tryRunOnce.Body.ExceptionHandlers, h =>
            h.HandlerType == ExceptionHandlerType.Finally &&
            h.HandlerStart != null &&
            h.HandlerStart.Offset <= clearInstr.Offset &&
            (h.HandlerEnd == null || clearInstr.Offset < h.HandlerEnd.Offset));

        MethodDefinition tryCreateCandidate = probeBackend.Methods.Single(m => m.Name == "TryCreateCandidateTexture");
        var candidateCallNames = tryCreateCandidate.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name)
            .ToList();
        Assert.True(candidateCallNames.Count(n => n == "SetGuiGpuBackendProbePassed") >= 3,
            "TryCreateCandidateTexture must clear SetGuiGpuBackendProbePassed(false) across its preflight and runtime downgrade paths.");

        MethodDefinition onBackendChanged = settings!.Methods.Single(m => m.Name == "onOptimumGuiRenderBackendChanged");
        var settingsCalls = onBackendChanged.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).Name)
            .ToArray();
        Assert.Contains("ResetProbeAttempt", settingsCalls);
    }

    [Fact]
    public void ProbeCrashBreadcrumbDetectsSameDriverCrashAndClearsAfterConsume()
    {
        Type backend = LoadOptimumGuiGpuProbeBackendType();
        MethodInfo consume = GetNonPublicStaticMethod(backend, "ConsumePreviousProbeCrashBreadcrumb");
        MethodInfo write = GetNonPublicStaticMethod(backend, "TryWriteProbeBreadcrumb");
        MethodInfo clear = GetNonPublicStaticMethod(backend, "ClearProbeBreadcrumb");
        string dirName = GetStringConst(backend, "ProbePendingDirectoryName");
        string fileName = GetStringConst(backend, "ProbePendingFileName");

        string tempDir = Path.Combine(Path.GetTempPath(), "optimum-probe-bc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            const string renderer = "Intel(R) HD Graphics 4600";
            const string version = "4.3.0 - Build 20.19.15.5126";

            Assert.False((bool)consume.Invoke(null, new object?[] { tempDir, renderer, version })!);
            Assert.True((bool)write.Invoke(null, new object?[] { tempDir, renderer, version })!);

            string breadcrumbPath = Path.Combine(tempDir, dirName, fileName);
            Assert.True(File.Exists(breadcrumbPath));

            Assert.True((bool)consume.Invoke(null, new object?[] { tempDir, renderer, version })!);
            Assert.False(File.Exists(breadcrumbPath));

            Assert.False((bool)consume.Invoke(null, new object?[] { tempDir, renderer, version })!);

            Assert.True((bool)write.Invoke(null, new object?[] { tempDir, renderer, version })!);
            clear.Invoke(null, new object?[] { tempDir });
            Assert.False(File.Exists(breadcrumbPath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProbeCrashBreadcrumbDoesNotBlockNewDriverOrDifferentGpu()
    {
        Type backend = LoadOptimumGuiGpuProbeBackendType();
        MethodInfo consume = GetNonPublicStaticMethod(backend, "ConsumePreviousProbeCrashBreadcrumb");
        MethodInfo write = GetNonPublicStaticMethod(backend, "TryWriteProbeBreadcrumb");
        string dirName = GetStringConst(backend, "ProbePendingDirectoryName");
        string fileName = GetStringConst(backend, "ProbePendingFileName");

        string tempDir = Path.Combine(Path.GetTempPath(), "optimum-probe-bc-drv-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            Assert.True((bool)write.Invoke(null, new object?[] { tempDir, "Intel(R) HD Graphics 4600", "4.3.0 - Build 20.19.15.5126" })!);
            Assert.False((bool)consume.Invoke(null, new object?[] { tempDir, "Intel(R) HD Graphics 4600", "4.3.0 - Build 20.19.15.5171" })!);
            Assert.False(File.Exists(Path.Combine(tempDir, dirName, fileName)));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProbeCrashBreadcrumbIgnoresMissingEmptyOrInvalidDataPathWithoutCreatingDirectories()
    {
        Type backend = LoadOptimumGuiGpuProbeBackendType();
        MethodInfo consume = GetNonPublicStaticMethod(backend, "ConsumePreviousProbeCrashBreadcrumb");
        MethodInfo write = GetNonPublicStaticMethod(backend, "TryWriteProbeBreadcrumb");
        MethodInfo clear = GetNonPublicStaticMethod(backend, "ClearProbeBreadcrumb");

        string missingDir = Path.Combine(Path.GetTempPath(), "optimum-probe-missing-" + Guid.NewGuid().ToString("N"));
        Assert.False((bool)write.Invoke(null, new object?[] { null, "r", "v" })!);
        Assert.False((bool)write.Invoke(null, new object?[] { "", "r", "v" })!);
        Assert.False((bool)write.Invoke(null, new object?[] { missingDir, "r", "v" })!);
        Assert.False((bool)write.Invoke(null, new object?[] { "bad\0path", "r", "v" })!);
        Assert.False((bool)consume.Invoke(null, new object?[] { missingDir, "r", "v" })!);
        Assert.False((bool)consume.Invoke(null, new object?[] { "bad\0path", "r", "v" })!);
        clear.Invoke(null, new object?[] { "bad\0path" });
        Assert.False(Directory.Exists(missingDir));
    }

    [Fact]
    public void ProbeCrashBreadcrumbWorksThroughSymlinkedDataPathButRejectsChildSymlinks()
    {
        Type backend = LoadOptimumGuiGpuProbeBackendType();
        MethodInfo consume = GetNonPublicStaticMethod(backend, "ConsumePreviousProbeCrashBreadcrumb");
        MethodInfo write = GetNonPublicStaticMethod(backend, "TryWriteProbeBreadcrumb");
        string dirName = GetStringConst(backend, "ProbePendingDirectoryName");
        string fileName = GetStringConst(backend, "ProbePendingFileName");

        string root = Path.Combine(Path.GetTempPath(), "optimum-probe-sym-" + Guid.NewGuid().ToString("N"));
        string realDataDir = Path.Combine(root, "real-data");
        string linkedDataDir = Path.Combine(root, "linked-data");
        string childDirEscapeRoot = Path.Combine(root, "child-dir-case");
        string childFileEscapeRoot = Path.Combine(root, "child-file-case");
        string outsideDir = Path.Combine(root, "outside");
        Directory.CreateDirectory(realDataDir);
        Directory.CreateDirectory(childDirEscapeRoot);
        Directory.CreateDirectory(Path.Combine(childFileEscapeRoot, dirName));
        Directory.CreateDirectory(outsideDir);
        string outsideFile = Path.Combine(outsideDir, "sentinel.txt");
        File.WriteAllText(outsideFile, "do-not-touch");

        try
        {
            bool symlinksSupported = true;
            try
            {
                Directory.CreateSymbolicLink(linkedDataDir, realDataDir);
                Directory.CreateSymbolicLink(Path.Combine(childDirEscapeRoot, dirName), outsideDir);
                File.CreateSymbolicLink(Path.Combine(childFileEscapeRoot, dirName, fileName), outsideFile);
            }
            catch (IOException)
            {
                symlinksSupported = false;
            }
            catch (UnauthorizedAccessException)
            {
                symlinksSupported = false;
            }

            if (!symlinksSupported) return;

            // Relocated VintagestoryData via junction/symlink must keep crash protection working.
            Assert.True((bool)write.Invoke(null, new object?[] { linkedDataDir, "GPU", "4.6" })!);
            Assert.True((bool)consume.Invoke(null, new object?[] { linkedDataDir, "GPU", "4.6" })!);

            // Symlinked .optimum directory must be rejected without touching outside target.
            Assert.False((bool)write.Invoke(null, new object?[] { childDirEscapeRoot, "GPU", "4.6" })!);
            Assert.False((bool)consume.Invoke(null, new object?[] { childDirEscapeRoot, "GPU", "4.6" })!);
            Assert.False(File.Exists(Path.Combine(outsideDir, fileName)));

            // Symlinked skia-gpu-probe.pending file must be rejected without overwriting or deleting target.
            Assert.False((bool)write.Invoke(null, new object?[] { childFileEscapeRoot, "GPU", "4.6" })!);
            Assert.False((bool)consume.Invoke(null, new object?[] { childFileEscapeRoot, "GPU", "4.6" })!);
            Assert.Equal("do-not-touch", File.ReadAllText(outsideFile));
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ResetProbeAttemptRearmsOneShotLatchWhenGpuRenderingIsNotActive()
    {
        Type backend = LoadOptimumGuiGpuProbeBackendType();
        FieldInfo? attemptedField = backend.GetField("attempted", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(attemptedField);
        MethodInfo resetProbeAttempt = GetNonPublicStaticMethod(backend, "ResetProbeAttempt");

        FieldInfo? probePassedField = typeof(OptimumConfig).GetField("guiGpuBackendProbePassed", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(probePassedField);

        int originalAttempted = (int)attemptedField!.GetValue(null)!;
        int originalProbePassed = (int)probePassedField!.GetValue(null)!;
        try
        {
            probePassedField.SetValue(null, 0);
            attemptedField.SetValue(null, 1);

            resetProbeAttempt.Invoke(null, null);

            Assert.Equal(0, (int)attemptedField.GetValue(null)!);
        }
        finally
        {
            attemptedField.SetValue(null, originalAttempted);
            probePassedField.SetValue(null, originalProbePassed);
        }
    }
}
