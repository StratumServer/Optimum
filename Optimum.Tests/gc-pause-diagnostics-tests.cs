using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Vintagestory.API.Config;
using Xunit;

namespace Optimum.Tests;

[Collection("OptimumConfig")]
public sealed class GcPauseDiagnosticsTests
{
    [Fact]
    public void GcPauseSummary_ContainsExpectedKeys()
    {
        string summary = OptimumDiagnostics.GetGcPauseSummary();
        Assert.Contains("Optimum GC pause:", summary);
        Assert.Contains("totalPauseMs=", summary);
        Assert.Contains("hitches(>16ms)=", summary);
        Assert.Contains("maxPauseMs=", summary);
    }

    [Fact]
    public void RecordGcPauseHitch_UpdatesHitchCountAndMaxPause()
    {
        OptimumDiagnostics.ResetGcPauseDiagnostics();
        try
        {
            Assert.Equal(0, OptimumDiagnostics.GcPauseHitchCount);

            OptimumDiagnostics.RecordGcPauseHitch(25.5, 2, 1024 * 1024 * 128);
            Assert.Equal(1, OptimumDiagnostics.GcPauseHitchCount);
            long maxTicks = OptimumDiagnostics.GcMaxPauseDurationTicks;
            Assert.True(maxTicks > 0);

            double maxMs = maxTicks * 1000.0 / Stopwatch.Frequency;
            Assert.InRange(maxMs, 25.0, 26.0);

            string summary = OptimumDiagnostics.GetGcPauseSummary();
            Assert.Contains("hitches(>16ms)=1", summary);
            Assert.Contains("maxPauseMs=25.5", summary);

            OptimumDiagnostics.ResetGcPauseDiagnostics();
            Assert.Equal(0, OptimumDiagnostics.GcPauseHitchCount);
            Assert.Equal(0, OptimumDiagnostics.GcMaxPauseDurationTicks);
        }
        finally
        {
            OptimumDiagnostics.ResetGcPauseDiagnostics();
        }
    }

    [Fact]
    public void RecordGcPauseHitch_IgnoresNonPositiveAndNonFiniteDurations()
    {
        OptimumDiagnostics.ResetGcPauseDiagnostics();
        try
        {
            OptimumDiagnostics.RecordGcPauseHitch(0.0, 0, 0);
            OptimumDiagnostics.RecordGcPauseHitch(-5.0, 0, 0);
            OptimumDiagnostics.RecordGcPauseHitch(double.NaN, 0, 0);
            OptimumDiagnostics.RecordGcPauseHitch(double.PositiveInfinity, 0, 0);

            Assert.Equal(0, OptimumDiagnostics.GcPauseHitchCount);
            Assert.Equal(0, OptimumDiagnostics.GcMaxPauseDurationTicks);
        }
        finally
        {
            OptimumDiagnostics.ResetGcPauseDiagnostics();
        }
    }

    [Theory]
    [InlineData(1_000_000_000L)] // Linux CLOCK_MONOTONIC (100x TimeSpan.TicksPerSecond)
    [InlineData(10_000_000L)]    // Windows QPC (1x TimeSpan.TicksPerSecond)
    [InlineData(24_000_000L)]    // macOS Apple Silicon mach_absolute_time
    public void RecordObservedGcPauseTimeSpanTicks_ConvertsUnitsAcrossHostFrequencies(long stopwatchFrequency)
    {
        OptimumDiagnostics.ResetGcPauseDiagnostics();
        try
        {
            // 50.0 ms in TimeSpan ticks (10,000 ticks/ms) must register as 50.0 ms and a hitch on every OS frequency.
            long fiftyMsTimeSpanTicks = 50L * TimeSpan.TicksPerMillisecond;
            bool hitched = OptimumDiagnostics.RecordObservedGcPauseTimeSpanTicks(
                fiftyMsTimeSpanTicks,
                OptimumDiagnostics.DefaultGcPauseHitchThresholdMs,
                stopwatchFrequency,
                out double pauseMs);

            Assert.True(hitched);
            Assert.Equal(50.0, pauseMs, precision: 6);
            Assert.Equal(1, OptimumDiagnostics.GcPauseHitchCount);

            long expectedStopwatchTicks = (long)Math.Round(50.0 * stopwatchFrequency / 1000.0);
            Assert.Equal(expectedStopwatchTicks, OptimumDiagnostics.GcMaxPauseDurationTicks);

            double decodedMs = OptimumDiagnostics.GcMaxPauseDurationTicks * 1000.0 / stopwatchFrequency;
            Assert.Equal(50.0, decodedMs, precision: 3);
        }
        finally
        {
            OptimumDiagnostics.ResetGcPauseDiagnostics();
        }
    }

    [Fact]
    public void RecordObservedGcPauseTimeSpanTicks_SubThresholdUpdatesMaxWithoutCountingHitch()
    {
        OptimumDiagnostics.ResetGcPauseDiagnostics();
        try
        {
            long subThresholdTicks = 8L * TimeSpan.TicksPerMillisecond;
            bool hitched = OptimumDiagnostics.RecordObservedGcPauseTimeSpanTicks(
                subThresholdTicks,
                OptimumDiagnostics.DefaultGcPauseHitchThresholdMs,
                Stopwatch.Frequency,
                out double pauseMs);

            Assert.False(hitched);
            Assert.Equal(8.0, pauseMs, precision: 6);
            Assert.Equal(0, OptimumDiagnostics.GcPauseHitchCount);

            double maxMs = OptimumDiagnostics.GcMaxPauseDurationTicks * 1000.0 / Stopwatch.Frequency;
            Assert.InRange(maxMs, 7.99, 8.01);
            Assert.Contains("hitches(>16ms)=0", OptimumDiagnostics.GetGcPauseSummary());
            Assert.Contains("maxPauseMs=8", OptimumDiagnostics.GetGcPauseSummary());
        }
        finally
        {
            OptimumDiagnostics.ResetGcPauseDiagnostics();
        }
    }

    [Fact]
    public void RecordObservedGcPauseTimeSpanTicks_ZeroOrNegativeDeltaNeverCountsAsHitch()
    {
        OptimumDiagnostics.ResetGcPauseDiagnostics();
        try
        {
            Assert.False(OptimumDiagnostics.RecordObservedGcPauseTimeSpanTicks(0L, 0.0, Stopwatch.Frequency, out double zeroMs));
            Assert.Equal(0.0, zeroMs);
            Assert.False(OptimumDiagnostics.RecordObservedGcPauseTimeSpanTicks(-1000L, 0.0, Stopwatch.Frequency, out double negMs));
            Assert.Equal(0.0, negMs);
            Assert.Equal(0, OptimumDiagnostics.GcPauseHitchCount);
            Assert.Equal(0, OptimumDiagnostics.GcMaxPauseDurationTicks);
        }
        finally
        {
            OptimumDiagnostics.ResetGcPauseDiagnostics();
        }
    }

    [Fact]
    public void MsToStopwatchTicks_ClampsOverflowAndRejectsInvalidInputs()
    {
        Assert.Equal(long.MaxValue, OptimumDiagnostics.MsToStopwatchTicks(double.MaxValue, 1_000_000_000L));
        Assert.Equal(long.MaxValue, OptimumDiagnostics.MsToStopwatchTicks(1e18, 1_000_000_000L));
        Assert.Equal(0L, OptimumDiagnostics.MsToStopwatchTicks(double.NaN, 1_000_000_000L));
        Assert.Equal(0L, OptimumDiagnostics.MsToStopwatchTicks(double.PositiveInfinity, 1_000_000_000L));
        Assert.Equal(0L, OptimumDiagnostics.MsToStopwatchTicks(-1.0, 1_000_000_000L));
        Assert.Equal(0L, OptimumDiagnostics.MsToStopwatchTicks(10.0, 0L));
        Assert.Equal(1L, OptimumDiagnostics.MsToStopwatchTicks(1e-9, 10_000_000L));
    }

    [Fact]
    public void RecordObservedGcPauseTimeSpanTicks_IgnoresNegativeAndNonFiniteThresholds()
    {
        OptimumDiagnostics.ResetGcPauseDiagnostics();
        try
        {
            long ticks = 20L * TimeSpan.TicksPerMillisecond;
            Assert.False(OptimumDiagnostics.RecordObservedGcPauseTimeSpanTicks(ticks, -1.0, Stopwatch.Frequency, out double ms1));
            Assert.Equal(20.0, ms1, precision: 6);
            Assert.False(OptimumDiagnostics.RecordObservedGcPauseTimeSpanTicks(ticks, double.NaN, Stopwatch.Frequency, out _));
            Assert.False(OptimumDiagnostics.RecordObservedGcPauseTimeSpanTicks(ticks, double.PositiveInfinity, Stopwatch.Frequency, out _));
            Assert.Equal(0, OptimumDiagnostics.GcPauseHitchCount);
            Assert.True(OptimumDiagnostics.GcMaxPauseDurationTicks > 0);
        }
        finally
        {
            OptimumDiagnostics.ResetGcPauseDiagnostics();
        }
    }

    [Fact]
    public void CheckGcPauseHitch_ReturnsBooleanAndDetails()
    {
        OptimumDiagnostics.ResetGcPauseDiagnostics();
        try
        {
            bool hitched = OptimumDiagnostics.CheckGcPauseHitch(16.0, out double pauseMs, out int gen, out long committed);
            Assert.True(pauseMs >= 0.0);
            Assert.True(gen >= 0);
            Assert.True(committed >= 0);
            Assert.Equal(pauseMs >= 16.0 && pauseMs > 0.0, hitched);
        }
        finally
        {
            OptimumDiagnostics.ResetGcPauseDiagnostics();
        }
    }

    [Fact]
    public void SampleGcPauseFrame_CapturesRealRuntimeGcPauseDelta()
    {
        OptimumDiagnostics.ResetGcPauseDiagnostics();
        try
        {
            long beforeTotalTicks = GC.GetTotalPauseDuration().Ticks;
            // Allocate temporary garbage and force a blocking Gen2 GC so GC.GetTotalPauseDuration advances.
            byte[][] transient = new byte[64][];
            for (int i = 0; i < transient.Length; i++)
            {
                transient[i] = new byte[16384];
            }
            GC.KeepAlive(transient);
            transient = null!;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);

            long afterTotalTicks = GC.GetTotalPauseDuration().Ticks;
            Assert.True(afterTotalTicks > beforeTotalTicks, "Expected forced blocking Gen2 GC to advance GC.GetTotalPauseDuration().");

            bool hitched = OptimumDiagnostics.SampleGcPauseFrame(0.0);
            Assert.True(hitched);
            Assert.Equal(1, OptimumDiagnostics.GcPauseHitchCount);

            double expectedMinMs = (afterTotalTicks - beforeTotalTicks) / (double)TimeSpan.TicksPerMillisecond;
            double recordedMaxMs = OptimumDiagnostics.GcMaxPauseDurationTicks * 1000.0 / Stopwatch.Frequency;
            Assert.True(recordedMaxMs >= expectedMinMs * 0.95,
                $"Recorded maxPauseMs ({recordedMaxMs:F4} ms) should match TimeSpan pause delta ({expectedMinMs:F4} ms) without a 100x Stopwatch.Frequency error.");

            // Immediate follow-up with no GC in between must report no delta (false) and not double-count.
            long pauseBeforeFollowUp = GC.GetTotalPauseDuration().Ticks;
            bool followUp = OptimumDiagnostics.SampleGcPauseFrame(0.0);
            if (GC.GetTotalPauseDuration().Ticks == pauseBeforeFollowUp)
            {
                Assert.False(followUp);
                Assert.Equal(1, OptimumDiagnostics.GcPauseHitchCount);
            }
        }
        finally
        {
            OptimumDiagnostics.ResetGcPauseDiagnostics();
        }
    }

    [Fact]
    public void ResetAllCounters_ResetsGcPauseDiagnostics()
    {
        OptimumDiagnostics.ResetGcPauseDiagnostics();
        try
        {
            OptimumDiagnostics.RecordGcPauseHitch(22.0, 1, 1024);
            Assert.Equal(1, OptimumDiagnostics.GcPauseHitchCount);
            Assert.True(OptimumDiagnostics.GcMaxPauseDurationTicks > 0);

            OptimumDiagnostics.ResetAllCounters();

            Assert.Equal(0, OptimumDiagnostics.GcPauseHitchCount);
            Assert.Equal(0, OptimumDiagnostics.GcMaxPauseDurationTicks);
        }
        finally
        {
            OptimumDiagnostics.ResetGcPauseDiagnostics();
        }
    }

    [Fact]
    public void StutterReport_IncludesGcPauseSummary()
    {
        string report = OptimumDiagnostics.BuildStutterReport(30.0);
        Assert.Contains("Optimum GC pause:", report);
    }

    [Fact]
    public void OptimumStatus_ResetsGcPauseDiagnosticsOnLevelFinalize()
    {
        string source = File.ReadAllText(PatchReader.FindRepositoryFile("sources/VSEssentials/Systems/OptimumStatus.cs"));
        Assert.Contains("api.Event.LevelFinalize += OnLevelFinalizeResetGcPause;", source);
        Assert.Contains("api.Event.RegisterCallback(_ => OptimumDiagnostics.ResetGcPauseDiagnostics(), 0, permittedWhilePaused: true);", source);
    }

    [Fact]
    public void LivePatchedVintagestoryLib_WindowRenderFrameSamplesGcPauseBeforeStutterWatch()
    {
        string buildLibDir = Path.GetDirectoryName(PatchReader.FindRepositoryFile("build/VintagestoryLib/VintagestoryLib.csproj"))!;
        string? donorLib = new[] { "Release", "Debug" }
            .Select(config => Path.GetFullPath(Path.Combine(buildLibDir, "bin", config, "net10.0", "VintagestoryLib.dll")))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        Assert.True(donorLib != null, "Missing compiled donor VintagestoryLib.dll in Release or Debug output.");

        string? vanillaLib = new[]
        {
            ".vanilla/win-x64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/win-x64/vintagestory/VintagestoryLib.dll",
            ".vanilla/linux-x64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/linux-x64/vintagestory/VintagestoryLib.dll",
            ".vanilla/linux-arm64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/linux-arm64/vintagestory/VintagestoryLib.dll",
            ".vanilla/osx-arm64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/osx-arm64/vintagestory/VintagestoryLib.dll",
            ".vanilla/osx-x64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/osx-x64/vintagestory/VintagestoryLib.dll",
        }
            .Select(relativePath => { try { return PatchReader.FindRepositoryFile(relativePath); } catch (FileNotFoundException) { return null; } })
            .FirstOrDefault(path => path != null && File.Exists(path));
        Assert.True(vanillaLib != null, "Missing vanilla baseline VintagestoryLib DLL across known .vanilla RIDs.");

        string tempDir = Path.Combine(Path.GetTempPath(), "optimum-900-il-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string outLib = Path.Combine(tempDir, "VintagestoryLib-patched.dll");
            int exit = Optimum.Patcher.Program.Run(new[] { vanillaLib!, donorLib!, outLib });
            Assert.Equal(0, exit);

            using var libAsm = AssemblyDefinition.ReadAssembly(outLib);
            TypeDefinition? platformType = libAsm.MainModule.GetType("Vintagestory.Client.NoObf.ClientPlatformWindows");
            Assert.NotNull(platformType);

            MethodDefinition? renderFrame = platformType!.Methods.FirstOrDefault(m =>
                !m.IsStatic && m.Name == "window_RenderFrame" && m.Parameters.Count == 1);
            Assert.NotNull(renderFrame);

            var instructions = renderFrame!.Body.Instructions;
            int sampleCallIndex = -1;
            int stutterWatchReadIndex = -1;
            for (int idx = 0; idx < instructions.Count; idx++)
            {
                if (sampleCallIndex < 0
                    && instructions[idx].Operand is MethodReference methodRef
                    && methodRef.DeclaringType.FullName == "Vintagestory.API.Config.OptimumDiagnostics"
                    && methodRef.Name == "SampleGcPauseFrame")
                {
                    sampleCallIndex = idx;
                }

                if (stutterWatchReadIndex < 0
                    && instructions[idx].Operand is FieldReference fieldRef
                    && fieldRef.DeclaringType.FullName == "Vintagestory.API.Config.OptimumDiagnostics"
                    && fieldRef.Name == "StutterWatchEnabled")
                {
                    stutterWatchReadIndex = idx;
                }
            }

            Assert.True(sampleCallIndex >= 0, "Expected window_RenderFrame to call OptimumDiagnostics.SampleGcPauseFrame.");
            Assert.True(stutterWatchReadIndex > sampleCallIndex,
                $"Expected SampleGcPauseFrame (IL index {sampleCallIndex}) to execute before StutterWatchEnabled check (IL index {stutterWatchReadIndex}).");
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
