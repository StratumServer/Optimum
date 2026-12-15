#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.GameContent;
using Xunit;

namespace Optimum.Tests;

[Collection("GUI metrics")]
public sealed class OptimumProfilerCanvasTests
{
    public class CanvasTestProxy : DispatchProxy
    {
        public System.Func<MethodInfo, object?[]?, object?>? Handler { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod == null) return null;
            if (Handler != null) return Handler(targetMethod, args);
            return targetMethod.ReturnType.IsValueType && targetMethod.ReturnType != typeof(void)
                ? Activator.CreateInstance(targetMethod.ReturnType)
                : null;
        }
    }

    private sealed class FakeClientHarness
    {
        public ICoreClientAPI Api { get; }
        public List<(int TextureId, int Width, int Height, bool FlushedCrossThread)> Uploads { get; } = new();
        public List<int> RenderedTextures { get; } = new();
        public List<int> DeletedTextures { get; } = new();
        public List<string> Warnings { get; } = new();

        private int nextTextureId = 100;

        public FakeClientHarness()
        {
            var logger = CreateProxy<ILogger>((method, args) =>
            {
                if (method.Name == "Warning" && args is { Length: > 0 })
                {
                    Warnings.Add(args[0]?.ToString() ?? string.Empty);
                }
                return null;
            });

            var render = CreateProxy<IRenderAPI>((method, args) =>
            {
                if (method.Name == "Render2DTexture" && args is { Length: > 0 } && args[0] is int texId)
                {
                    RenderedTextures.Add(texId);
                }
                else if (method.Name == "GLDeleteTexture" && args is { Length: > 0 } && args[0] is int delId)
                {
                    DeletedTextures.Add(delId);
                }
                return null;
            });

            var gui = CreateProxy<IGuiAPI>((method, args) =>
            {
                if (method.Name == "LoadOrUpdateCairoTexture" && args is { Length: 3 } && args[0] is ImageSurface surface && args[2] is LoadedTexture tex)
                {
                    if (tex.TextureId == 0)
                    {
                        tex.TextureId = Interlocked.Increment(ref nextTextureId);
                    }
                    tex.Width = surface.Width;
                    tex.Height = surface.Height;
                    Uploads.Add((tex.TextureId, surface.Width, surface.Height, surface.IsFlushedCrossThreadSurface));
                }
                return null;
            });

            Api = CreateProxy<ICoreClientAPI>((method, _) => method.Name switch
            {
                "get_Gui" => gui,
                "get_Render" => render,
                "get_Logger" => logger,
                _ => null,
            });
        }

        private static T CreateProxy<T>(System.Func<MethodInfo, object?[]?, object?> handler)
        {
            T proxy = DispatchProxy.Create<T, CanvasTestProxy>()!;
            ((CanvasTestProxy)(object)proxy!).Handler = handler;
            return proxy;
        }
    }

    private static ElementBounds FixedBounds(double w, double h)
    {
        ElementBounds bounds = ElementBounds.Fixed(0, 0, w, h);
        ElementBounds parent = ElementBounds.Fixed(0, 0, w, h);
        bounds.WithParent(parent);
        bounds.CalcWorldBounds();
        return bounds;
    }

    private static void WaitUntil(System.Func<bool> condition, int timeoutMs = 5000)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException("Condition did not become true within timeout.");
            }
            Thread.Sleep(5);
        }
    }

    [Fact]
    public void OffThreadRedrawUploadsFlushedCrossThreadSurfaceIntoPingPongTextures()
    {
        bool previousAutomatic = Surface.AutomaticRecordingEnabled;
        string previousBackend = OptimumConfig.GuiRenderBackend;
        Surface.AutomaticRecordingEnabled = true;
        OptimumConfig.GuiRenderBackend = OptimumConfig.GuiRenderBackendSkiaGpu;
        try
        {
            var harness = new FakeClientHarness();
            int drawCalls = 0;
            int drawThreadId = 0;
            int releasedCount = 0;
            int mainThreadId = Environment.CurrentManagedThreadId;

            using var canvas = new GuiElementOptimumProfilerCanvas<int>(
                harness.Api,
                FixedBounds(120, 60),
                (ctx, width, height, scale, value) =>
                {
                    drawThreadId = Environment.CurrentManagedThreadId;
                    Interlocked.Increment(ref drawCalls);
                    ctx.Operator = Operator.Clear;
                    ctx.Paint();
                    ctx.Operator = Operator.Over;
                    ctx.SetSourceRGBA(0.1, 0.2, 0.3, 0.9);
                    ctx.Rectangle(0, 0, width, height);
                    ctx.Fill();
                    GuiElementOptimumProfilerCanvas.DrawText(ctx, 11.0 * scale, $"v={value}", 4, 14, 1, 1, 1, 1);
                },
                releaseState: _ => Interlocked.Increment(ref releasedCount));

            // First redraw uploads into texture slot 0.
            canvas.RequestRedraw(1);
            WaitUntil(() =>
            {
                canvas.RenderInteractiveElements(0.016f);
                return harness.Uploads.Count == 1;
            });

            // Second redraw uploads into texture slot 1 (ping-pong).
            canvas.RequestRedraw(2);
            WaitUntil(() =>
            {
                canvas.RenderInteractiveElements(0.016f);
                return harness.Uploads.Count == 2;
            });

            // Third redraw reuses texture slot 0 in place with zero texture deletions.
            canvas.RequestRedraw(3);
            WaitUntil(() =>
            {
                canvas.RenderInteractiveElements(0.016f);
                return harness.Uploads.Count == 3;
            });

            Assert.Equal(3, Volatile.Read(ref drawCalls));
            Assert.Equal(3, Volatile.Read(ref releasedCount));
            Assert.NotEqual(mainThreadId, drawThreadId);
            Assert.All(harness.Uploads, upload => Assert.True(upload.FlushedCrossThread));
            Assert.NotEqual(harness.Uploads[0].TextureId, harness.Uploads[1].TextureId);
            Assert.Equal(harness.Uploads[0].TextureId, harness.Uploads[2].TextureId);
            Assert.Empty(harness.DeletedTextures);
        }
        finally
        {
            Surface.AutomaticRecordingEnabled = previousAutomatic;
            OptimumConfig.GuiRenderBackend = previousBackend;
        }
    }

    [Fact]
    public void RapidRedrawRequestsCoalesceAndReleaseOverwrittenStates()
    {
        bool previousAutomatic = Surface.AutomaticRecordingEnabled;
        string previousBackend = OptimumConfig.GuiRenderBackend;
        Surface.AutomaticRecordingEnabled = true;
        OptimumConfig.GuiRenderBackend = OptimumConfig.GuiRenderBackendSkiaGpu;
        try
        {
            var harness = new FakeClientHarness();
            using var firstStarted = new ManualResetEventSlim(false);
            using var allowFirstFinish = new ManualResetEventSlim(false);
            var drawnValues = new List<int>();
            var releasedValues = new List<int>();

            using var canvas = new GuiElementOptimumProfilerCanvas<int>(
                harness.Api,
                FixedBounds(80, 40),
                (ctx, width, height, _, value) =>
                {
                    if (value == 1)
                    {
                        firstStarted.Set();
                        allowFirstFinish.Wait(TimeSpan.FromSeconds(5));
                    }
                    lock (drawnValues) drawnValues.Add(value);
                    ctx.Operator = Operator.Clear;
                    ctx.Paint();
                    ctx.Operator = Operator.Over;
                    ctx.SetSourceRGBA(0, 0, 0, 1);
                    ctx.Rectangle(0, 0, width, height);
                    ctx.Fill();
                },
                releaseState: value => { lock (releasedValues) releasedValues.Add(value); });

            canvas.RequestRedraw(1);
            Assert.True(firstStarted.Wait(TimeSpan.FromSeconds(5)));

            // Queue multiple updates while draw 1 is in flight; only the latest (4) should follow,
            // while overwritten states (2, 3) are deterministically released.
            canvas.RequestRedraw(2);
            canvas.RequestRedraw(3);
            canvas.RequestRedraw(4);
            allowFirstFinish.Set();

            WaitUntil(() =>
            {
                canvas.RenderInteractiveElements(0.016f);
                return harness.Uploads.Count == 2;
            });

            lock (drawnValues)
            {
                Assert.Equal(new[] { 1, 4 }, drawnValues);
            }
            WaitUntil(() => { lock (releasedValues) return releasedValues.Count == 4; });
            lock (releasedValues)
            {
                Assert.Contains(1, releasedValues);
                Assert.Contains(2, releasedValues);
                Assert.Contains(3, releasedValues);
                Assert.Contains(4, releasedValues);
            }
        }
        finally
        {
            Surface.AutomaticRecordingEnabled = previousAutomatic;
            OptimumConfig.GuiRenderBackend = previousBackend;
        }
    }

    [Fact]
    public void StaleDimensionSurfaceIsDiscardedAndTriggersRecomposeRedraw()
    {
        bool previousAutomatic = Surface.AutomaticRecordingEnabled;
        string previousBackend = OptimumConfig.GuiRenderBackend;
        float previousScale = RuntimeEnv.GUIScale;
        Surface.AutomaticRecordingEnabled = true;
        OptimumConfig.GuiRenderBackend = OptimumConfig.GuiRenderBackendSkiaGpu;
        RuntimeEnv.GUIScale = 1.0f;
        try
        {
            var harness = new FakeClientHarness();
            ElementBounds bounds = FixedBounds(100, 50);
            Assert.Equal(100, bounds.OuterWidthInt);
            Assert.Equal(50, bounds.OuterHeightInt);
            int recomposeRequests = 0;

            GuiElementOptimumProfilerCanvas<int>? canvas = null;
            canvas = new GuiElementOptimumProfilerCanvas<int>(
                harness.Api,
                bounds,
                (ctx, width, height, _, _) =>
                {
                    ctx.Operator = Operator.Clear;
                    ctx.Paint();
                    ctx.Operator = Operator.Over;
                    ctx.SetSourceRGBA(0.2, 0.3, 0.4, 1.0);
                    ctx.Rectangle(0, 0, width, height);
                    ctx.Fill();
                },
                onBoundsComposed: () =>
                {
                    Interlocked.Increment(ref recomposeRequests);
                    canvas!.RequestRedraw(2);
                });

            using (canvas)
            {
                // Draw at 1x scale (100x50), then switch GUIScale to 2x (200x100, 4K DPI) before upload runs.
                canvas.RequestRedraw(1);
                WaitUntil(() => canvas.IsBusy);
                Thread.Sleep(50);
                RuntimeEnv.GUIScale = 2.0f;
                bounds.ParentBounds.MarkDirtyRecursive();
                bounds.ParentBounds.CalcWorldBounds();
                bounds.CalcWorldBounds();
                Assert.Equal(200, bounds.OuterWidthInt);
                Assert.Equal(100, bounds.OuterHeightInt);

                WaitUntil(() =>
                {
                    canvas.RenderInteractiveElements(0.016f);
                    return harness.Uploads.Count == 1;
                });

                // Only the 200x100 surface should be uploaded; the stale 100x50 surface was discarded.
                Assert.Equal(200, harness.Uploads[0].Width);
                Assert.Equal(100, harness.Uploads[0].Height);
                Assert.True(Volatile.Read(ref recomposeRequests) >= 1);
            }
        }
        finally
        {
            RuntimeEnv.GUIScale = previousScale;
            Surface.AutomaticRecordingEnabled = previousAutomatic;
            OptimumConfig.GuiRenderBackend = previousBackend;
        }
    }

    [Fact]
    public void DisposeWhileWorkerInFlightDoesNotThrowOrUploadAfterDispose()
    {
        bool previousAutomatic = Surface.AutomaticRecordingEnabled;
        string previousBackend = OptimumConfig.GuiRenderBackend;
        Surface.AutomaticRecordingEnabled = true;
        OptimumConfig.GuiRenderBackend = OptimumConfig.GuiRenderBackendSkiaGpu;
        try
        {
            var harness = new FakeClientHarness();
            using var workerStarted = new ManualResetEventSlim(false);
            using var releaseWorker = new ManualResetEventSlim(false);
            using var workerDone = new ManualResetEventSlim(false);
            int releasedCount = 0;

            var canvas = new GuiElementOptimumProfilerCanvas<int>(
                harness.Api,
                FixedBounds(80, 40),
                (ctx, width, height, _, _) =>
                {
                    workerStarted.Set();
                    releaseWorker.Wait(TimeSpan.FromSeconds(5));
                    ctx.Operator = Operator.Clear;
                    ctx.Paint();
                    ctx.Operator = Operator.Over;
                    ctx.SetSourceRGBA(0, 0, 0, 1);
                    ctx.Rectangle(0, 0, width, height);
                    ctx.Fill();
                    workerDone.Set();
                },
                releaseState: _ => Interlocked.Increment(ref releasedCount));

            canvas.RequestRedraw(1);
            Assert.True(workerStarted.Wait(TimeSpan.FromSeconds(5)));

            // Dispose on the main thread while the worker is still drawing.
            canvas.Dispose();
            releaseWorker.Set();
            Assert.True(workerDone.Wait(TimeSpan.FromSeconds(5)));
            WaitUntil(() => !canvas.IsBusy);

            // Subsequent render or redraw calls after Dispose are silent no-ops and release state immediately.
            canvas.RequestRedraw(2);
            canvas.RenderInteractiveElements(0.016f);

            Assert.Empty(harness.Uploads);
            Assert.Empty(harness.Warnings);
            Assert.Equal(2, Volatile.Read(ref releasedCount));
        }
        finally
        {
            Surface.AutomaticRecordingEnabled = previousAutomatic;
            OptimumConfig.GuiRenderBackend = previousBackend;
        }
    }

    [Fact]
    public void WorkerExceptionDoesNotWedgeSubsequentRedraws()
    {
        bool previousAutomatic = Surface.AutomaticRecordingEnabled;
        string previousBackend = OptimumConfig.GuiRenderBackend;
        Surface.AutomaticRecordingEnabled = true;
        OptimumConfig.GuiRenderBackend = OptimumConfig.GuiRenderBackendSkiaGpu;
        try
        {
            var harness = new FakeClientHarness();
            int attempts = 0;

            using var canvas = new GuiElementOptimumProfilerCanvas<int>(
                harness.Api,
                FixedBounds(80, 40),
                (ctx, width, height, _, _) =>
                {
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        throw new InvalidOperationException("simulated draw failure");
                    }
                    ctx.Operator = Operator.Clear;
                    ctx.Paint();
                    ctx.Operator = Operator.Over;
                    ctx.SetSourceRGBA(0.2, 0.4, 0.6, 1.0);
                    ctx.Rectangle(0, 0, width, height);
                    ctx.Fill();
                });

            canvas.RequestRedraw(1);
            WaitUntil(() => !canvas.IsBusy);
            Assert.Single(harness.Warnings);
            Assert.Empty(harness.Uploads);

            canvas.RequestRedraw(2);
            WaitUntil(() =>
            {
                canvas.RenderInteractiveElements(0.016f);
                return harness.Uploads.Count == 1;
            });

            Assert.Single(harness.Uploads);
        }
        finally
        {
            Surface.AutomaticRecordingEnabled = previousAutomatic;
            OptimumConfig.GuiRenderBackend = previousBackend;
        }
    }

    [Fact]
    public void FullClearPaintOnExposedBufferSkipsRedundantBasePixelCopy()
    {
        bool previousAutomatic = Surface.AutomaticRecordingEnabled;
        Surface.AutomaticRecordingEnabled = true;
        try
        {
            byte[] buffer = new byte[64 * 32 * 4];
            Array.Fill(buffer, (byte)0xAB);

            using var surface = new ImageSurface(buffer, Format.Argb32, 64, 32, 64 * 4);
            using (var ctx = new Context(surface))
            {
                ctx.Operator = Operator.Clear;
                ctx.Paint();
                ctx.Operator = Operator.Over;
                ctx.SetSourceRGBA(1.0, 0.0, 0.0, 1.0);
                ctx.Rectangle(0, 0, 10, 10);
                ctx.Fill();
            }

            using SurfaceRecorderSnapshot snapshot = surface.CaptureRecordedSource();
            Assert.NotNull(snapshot);
            // Exposed buffer pixels were completely replaced by Clear+Paint, so snapshot holds no base copy.
            FieldInfo? pixelsField = typeof(SurfaceRecorderSnapshot).GetField("pixels", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(pixelsField);
            Assert.Null(pixelsField!.GetValue(snapshot));

            // Flushing overwrites the stale 0xAB bytes in-place with transparent + red rectangle.
            surface.Flush();
            Assert.Equal(0, buffer[(20 * 64 + 20) * 4 + 3]);
            Assert.Equal(255, buffer[(2 * 64 + 2) * 4 + 2]); // Red channel in BGRA8888
            Assert.Equal(255, buffer[(2 * 64 + 2) * 4 + 3]); // Alpha
        }
        finally
        {
            Surface.AutomaticRecordingEnabled = previousAutomatic;
        }
    }

    [Fact]
    public void BuildSnapshotFromInputWorksOffThreadWithOptionalDetailsOmitted()
    {
        var samples = new ProfilerFrameSample[4];
        for (int i = 0; i < samples.Length; i++)
        {
            samples[i] = new ProfilerFrameSample
            {
                FrameIndex = i + 1,
                FrameMs = 20.0,
                CpuRenderMs = 2.5,
                OutsideRenderMs = 17.5,
                HasGpu = true,
                GpuSpanMs = 19.2,
                SwapMs = 16.0,
                SleepMs = 0.0,
            };
        }

        var context = new ProfilerSnapshotContext(
            FrameLimiterActive: false,
            LimiterIntervalMs: 0,
            GlCountersEnabled: false,
            IsRecording: false,
            RecordingTruncated: false,
            RecordingElapsedSec: 0,
            RecordingTargetSec: 0,
            LastExportPath: "",
            Instrumentation: "probes, gpu-timestamps",
            Listener: null,
            Markers: Array.Empty<ProfilerMarkerStat>());

        var input = new ProfilerSnapshotInput(samples, new ProfilerCensusSnapshot(), context, samples.Length, pooled: false);
        OptimumProfilerSnapshot snapshot = OptimumProfilerSession.BuildSnapshot(input);
        input.Return();

        Assert.Equal(4, snapshot.TotalFrames);
        Assert.Equal(50.0, snapshot.AvgFps, 1);
        Assert.Equal("GPU-BOUND", snapshot.Verdict.Category);
        Assert.Empty(snapshot.FrameProfilerMarkers);
        Assert.Empty(snapshot.Runtime.TopTypes);
    }

    [Fact]
    public void GpuProbeBackendBypassesFlushedCrossThreadSurfacesInBothUploadRoutes()
    {
        string source = File.ReadAllText(PatchReader.FindRepositoryFile(
            "sources/VintagestoryLib/Vintagestory.Client.NoObf/OptimumGuiGpuProbeBackend.cs"));

        // TryRunOnce skips ContextWasReset once the one-shot probe has run.
        int runOnceStart = source.IndexOf("TryRunOnce(", StringComparison.Ordinal);
        int runOnceAttempted = source.IndexOf("Volatile.Read(ref attempted) != 0", runOnceStart, StringComparison.Ordinal);
        int runOnceReset = source.IndexOf("ContextWasReset(", runOnceStart, StringComparison.Ordinal);
        Assert.True(runOnceAttempted > runOnceStart && runOnceAttempted < runOnceReset);

        // TryCreateCandidateTexture checks IsFlushedCrossThreadSurface before ContextWasReset and GuiSkiaCpuRequested.
        int candStart = source.IndexOf("TryCreateCandidateTexture(", StringComparison.Ordinal);
        int candFlushed = source.IndexOf("if (surface.IsFlushedCrossThreadSurface)", candStart, StringComparison.Ordinal);
        int candReset = source.IndexOf("if (ContextWasReset(out string resetReason))", candStart, StringComparison.Ordinal);
        int candCpu = source.IndexOf("if (Vintagestory.API.Config.OptimumConfig.GuiSkiaCpuRequested)", candStart, StringComparison.Ordinal);
        Assert.True(candFlushed > candStart && candFlushed < candReset && candFlushed < candCpu);

        // TryCreateFastSmallTexture also checks IsFlushedCrossThreadSurface before IsPlainVectorRecording.
        int fastStart = source.IndexOf("TryCreateFastSmallTexture(", StringComparison.Ordinal);
        int fastFlushed = source.IndexOf("if (surface.IsFlushedCrossThreadSurface)", fastStart, StringComparison.Ordinal);
        int fastPlain = source.IndexOf("IsPlainVectorRecording()", fastStart, StringComparison.Ordinal);
        Assert.True(fastFlushed > fastStart && fastFlushed < fastPlain);
    }
}
