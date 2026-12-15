using System.IO;
using Vintagestory.GameContent;
using Xunit;

namespace Optimum.Tests;

public sealed class OptimumProfilerLimiterTests
{
    private const double Hz60 = 1000.0 / 60;

    // Mean timing inputs with the limiter active. The render thread waits `waitMs` in SwapBuffers, and the
    // rest of the frame outside rendering is game tick and input.
    private static ProfilerVerdictInput Limited(double frame, double cpuRender, double gpuSpan, double waitMs, double intervalMs) =>
        new(frame, cpuRender, frame - cpuRender, gpuSpan, 0, waitMs, frame - cpuRender - waitMs, 0.2, true, "Opaque", 4, "Opaque", gpuSpan * 0.6, intervalMs);

    [Fact]
    public void AGpuThatNeedsMoreThanOneVsyncIntervalIsGpuBoundNotFpsLimited()
    {
        // The report in #877: 60 Hz VSync, GPU about 20 ms, frames snapping to 33 ms, 13 ms of waiting.
        ProfilerVerdict verdict = ProfilerVerdict.Classify(Limited(33, 8, 20, 13, Hz60));

        Assert.Equal("GPU-BOUND", verdict.Category);
        // The reason uses the current culture's decimal separator, as the other verdict reasons do.
        Assert.Matches(@"16[.,]7ms limiter interval \(frame 33[.,]0ms\)", verdict.Reason);
    }

    [Fact]
    public void AGpuThatNeedsMoreThanAnFpsCapIntervalIsGpuBound()
    {
        // A 60 FPS cap and a GPU that needs 20 ms: the cap is not what holds the frame at 24 ms.
        Assert.Equal("GPU-BOUND", ProfilerVerdict.Classify(Limited(24, 6, 20, 4, Hz60)).Category);
    }

    [Fact]
    public void AGpuThatFinishesWithinTheIntervalStillReportsTheLimiter()
    {
        Assert.Equal("FPS LIMIT", ProfilerVerdict.Classify(Limited(16.7, 4, 5, 10, Hz60)).Category);
    }

    [Fact]
    public void AGpuJustOverTheIntervalIsGpuBound()
    {
        Assert.Equal("GPU-BOUND", ProfilerVerdict.Classify(Limited(33, 8, 17, 13, Hz60)).Category);
    }

    [Fact]
    public void AnUnknownIntervalKeepsTheEarlierBehaviour()
    {
        Assert.Equal("FPS LIMIT", ProfilerVerdict.Classify(Limited(33, 8, 20, 13, 0)).Category);
    }

    [Fact]
    public void ACpuThatNeedsMoreThanTheIntervalIsCpuBoundNotFpsLimited()
    {
        // 20 ms of CPU work cannot fit a 16.7 ms interval, so the frame takes 33 ms and waits 13 ms: the CPU
        // sets the pace. The GPU needs only 10 ms.
        ProfilerVerdict verdict = ProfilerVerdict.Classify(Limited(33, 20, 10, 13, Hz60));

        Assert.Equal("CPU-BOUND", verdict.Category);
    }

    [Fact]
    public void ACpuBoundClientUnderVsyncIsNotCalledGpuBoundJustBecauseTheGpuSpanIsLong()
    {
        // The GPU span only tracks CPU submission here: the CPU takes 30 ms of a 33 ms frame.
        Assert.Equal("CPU-BOUND", ProfilerVerdict.Classify(Limited(33, 30, 20, 1, Hz60)).Category);
    }

    [Theory]
    [InlineData(1, 300, 60.0, 16.667)]   // VSync alone, no cap (300 is above the cap range)
    [InlineData(0, 30, 60.0, 33.333)]    // a cap alone
    [InlineData(1, 30, 60.0, 16.667)]    // mode 1 ignores the cap: only VSync limits
    [InlineData(2, 30, 60.0, 33.333)]    // mode 2 applies both and the longer interval wins
    [InlineData(2, 144, 60.0, 16.667)]   // mode 2, the display is slower than the cap
    [InlineData(1, 144, 60.0, 16.667)]
    [InlineData(1, 300, 0.0, 0.0)]       // VSync on but the refresh rate is unknown
    [InlineData(2, 30, 0.0, 0.0)]        // VSync on and the refresh rate unknown: a cap alone is only a lower bound
    [InlineData(2, 144, 0.0, 0.0)]
    [InlineData(1, 30, 0.0, 0.0)]        // mode 1 ignores the cap, and the refresh rate is unknown
    [InlineData(0, 300, 60.0, 0.0)]      // no limiter at all
    [InlineData(0, 10, 60.0, 0.0)]       // 10 and below is not a cap
    public void ComputesTheIntervalTheActiveLimiterAllows(int vsyncMode, int maxFps, double refreshHz, double expectedMs)
    {
        Assert.Equal(expectedMs, ProfilerLimiterInterval.Compute(vsyncMode, maxFps, refreshHz), 3);
    }

    [Fact]
    public void TheSessionPassesTheIntervalFromTheContextIntoTheVerdict()
    {
        string session = File.ReadAllText(PatchReader.FindRepositoryFile("sources/VSEssentials/Systems/Profiler/OptimumProfilerSession.cs"));

        Assert.Contains("ProfilerLimiterInterval.Compute(vsync, maxFps,", session);
        Assert.Contains("context.LimiterIntervalMs);", session);
    }
}
