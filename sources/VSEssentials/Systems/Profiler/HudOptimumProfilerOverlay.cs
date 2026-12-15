#nullable enable
using System;
using Cairo;
using Vintagestory.API.Client;

namespace Vintagestory.GameContent;

/// <summary>
/// Compact non-focusable Unreal stat-unit style HUD overlay displaying live FPS, 1% low,
/// frametime sparkline (240 frames), CPU vs GPU span, GC/locks, and bottleneck verdict.
/// Rasterizes its Cairo canvas off the render thread at 6 Hz into a double-buffered texture
/// so the overlay itself does not distort profiling.
/// </summary>
public sealed class HudOptimumProfilerOverlay : HudElement
{
    private const double RedrawIntervalSec = 1.0 / 6.0;
    private const double LabelFontSize = 12.0;
    private const double SmallFontSize = 10.5;

    private readonly OptimumProfilerService service;
    private readonly OptimumProfilerSession session;
    private readonly string fontName;
    private double accumSec;

    public HudOptimumProfilerOverlay(ICoreClientAPI capi, OptimumProfilerService service, OptimumProfilerSession session) : base(capi)
    {
        this.service = service;
        this.session = session;
        fontName = GuiStyle.StandardFontName;
    }

    public override bool Focusable => false;
    public override double DrawOrder => 0.85;

    private GuiElementOptimumProfilerCanvas<ProfilerSnapshotInput>? HudCanvas =>
        SingleComposer?.GetElement("hudCanvas") as GuiElementOptimumProfilerCanvas<ProfilerSnapshotInput>;

    public override void OnGuiOpened()
    {
        base.OnGuiOpened();
        Compose();
    }

    public override void OnGuiClosed()
    {
        base.OnGuiClosed();
        service.OnHudClosed();
        capi.Event.EnqueueMainThreadTask(() =>
        {
            if (!IsOpened()) ClearComposers();
        }, "optimum-profiler-hud-close");
    }

    private void Compose()
    {
        // Assigning SingleComposer does not dispose the previous composer or its textures.
        ClearComposers();
        ElementBounds drawBounds = ElementBounds.Fixed(0, 0, 344, 176);
        ElementBounds bgBounds = ElementBounds.Fill.WithFixedPadding(8);
        bgBounds.BothSizing = ElementSizing.FitToChildren;
        ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog
            .WithAlignment(EnumDialogArea.RightTop)
            .WithFixedAlignmentOffset(-12, 12);

        SingleComposer = capi.Gui.CreateCompo("optimumprofilerhud", dialogBounds)
            .AddShadedDialogBG(bgBounds, withTitleBar: false, alpha: 0.78f)
            .BeginChildElements(bgBounds)
                .AddInteractiveElement(
                    new GuiElementOptimumProfilerCanvas<ProfilerSnapshotInput>(
                        capi,
                        drawBounds,
                        DrawCanvas,
                        fontName,
                        RequestHudRedraw,
                        static input => input.Return()),
                    "hudCanvas")
            .EndChildElements()
            .Compose();

        RequestHudRedraw();
    }

    private void RequestHudRedraw()
    {
        GuiElementOptimumProfilerCanvas<ProfilerSnapshotInput>? canvas = HudCanvas;
        if (canvas == null)
        {
            return;
        }
        accumSec = 0;
        canvas.RequestRedraw(session.CaptureSnapshotInput(includeMarkers: false, includeRuntimeTypes: false));
    }

    public override void OnRenderGUI(float deltaTime)
    {
        if (!IsOpened())
        {
            return;
        }

        accumSec += deltaTime;
        if (accumSec >= RedrawIntervalSec)
        {
            GuiElementOptimumProfilerCanvas<ProfilerSnapshotInput>? canvas = HudCanvas;
            if (canvas != null && !canvas.IsBusy)
            {
                RequestHudRedraw();
            }
        }

        base.OnRenderGUI(deltaTime);
    }

    private static void DrawCanvas(Context ctx, double width, double height, double guiScale, ProfilerSnapshotInput snapshotInput)
    {
        ctx.Operator = Operator.Clear;
        ctx.Paint();
        ctx.Operator = Operator.Over;

        OptimumProfilerSnapshot snapshot = OptimumProfilerSession.BuildSnapshot(snapshotInput);
        double labelSize = LabelFontSize * guiScale;
        double smallSize = SmallFontSize * guiScale;
        double pad = 6.0 * guiScale;
        double y = 14.0 * guiScale;

        // Header line: FPS + 1% Low + Bottleneck badge
        string header = $"{snapshot.AvgFps:F1} FPS  (1% {snapshot.Low1Fps:F1})";
        DrawText(ctx, labelSize, header, pad, y, 0.95, 0.97, 1.0, 1.0);

        (double br, double bg, double bb) = snapshot.Verdict.Category switch
        {
            "GPU-BOUND" => (0.95, 0.45, 0.35),
            "CPU-BOUND" => (0.35, 0.78, 0.98),
            "GC STALL" => (0.98, 0.76, 0.25),
            "FPS LIMIT" => (0.75, 0.75, 0.80),
            "PRESENT-BOUND" => (0.85, 0.55, 0.95),
            _ => (0.45, 0.92, 0.52),
        };
        DrawText(ctx, smallSize, snapshot.Verdict.Category, width - 96.0 * guiScale, y, br, bg, bb, 1.0);

        y += 17.0 * guiScale;
        string sub = $"Frame {snapshot.FrameDist.Mean:F1}ms (P95 {snapshot.FrameDist.P95:F1}) | CPU {snapshot.CpuRenderMeanMs:F1} | GPU {snapshot.GpuSpanDist.Mean:F1}ms";
        DrawText(ctx, smallSize, sub, pad, y, 0.85, 0.88, 0.92, 1.0);

        y += 15.0 * guiScale;
        string mem = $"Alloc {snapshot.AllocMbPerSec:F1} MB/s | GC {snapshot.Gen0Count}/{snapshot.Gen1Count}/{snapshot.Gen2Count} | Locks {snapshot.LockContentionsPerSec:F0}/s";
        DrawText(ctx, smallSize, mem, pad, y, 0.80, 0.85, 0.90, 1.0);

        if (snapshot.IsRecording)
        {
            y += 14.0 * guiScale;
            string rec = $"REC {snapshot.RecordingElapsedSec:F1}s / {snapshot.RecordingTargetSec:F0}s";
            DrawText(ctx, smallSize, rec, pad, y, 0.98, 0.35, 0.35, 1.0);
        }

        // Sparkline box
        double gx = pad;
        double gy = y + 10.0 * guiScale;
        double gw = Math.Max(40.0, width - pad * 2.0);
        double gh = Math.Max(36.0, height - gy - pad);

        ctx.SetSourceRGBA(0.06, 0.08, 0.11, 0.85);
        ctx.Rectangle(gx, gy, gw, gh);
        ctx.Fill();

        double maxMs = 40.0;
        for (int i = 0; i < snapshot.RecentFrameMs.Length; i++)
        {
            if (snapshot.RecentFrameMs[i] > maxMs) maxMs = Math.Min(120.0, snapshot.RecentFrameMs[i]);
        }

        // 16.6ms (60 FPS) and 33.3ms (30 FPS) reference lines
        DrawHorizontalRef(ctx, gx, gy, gw, gh, 16.67, maxMs, 0.25, 0.78, 0.45, 0.55);
        DrawHorizontalRef(ctx, gx, gy, gw, gh, 33.33, maxMs, 0.95, 0.72, 0.22, 0.55);

        double[] frames = snapshot.RecentFrameMs;
        if (frames.Length >= 2)
        {
            ctx.LineWidth = Math.Max(1.0, 1.4 * guiScale);
            ctx.SetSourceRGBA(0.35, 0.85, 0.98, 0.95);
            for (int i = 0; i < frames.Length; i++)
            {
                double x = gx + (i / (double)Math.Max(1, frames.Length - 1)) * gw;
                double clamped = Math.Clamp(frames[i], 0.0, maxMs);
                double py = gy + gh - (clamped / maxMs) * gh;
                if (i == 0) ctx.MoveTo(x, py);
                else ctx.LineTo(x, py);
            }
            ctx.Stroke();
        }
    }

    private static void DrawHorizontalRef(Context ctx, double gx, double gy, double gw, double gh, double targetMs, double maxMs, double r, double g, double b, double a)
    {
        if (targetMs > maxMs) return;
        double py = gy + gh - (targetMs / maxMs) * gh;
        ctx.LineWidth = 1.0;
        ctx.SetSourceRGBA(r, g, b, a);
        ctx.MoveTo(gx, py);
        ctx.LineTo(gx + gw, py);
        ctx.Stroke();
    }

    private static void DrawText(Context ctx, double scaledFontSize, string text, double x, double y, double r, double g, double b, double a)
    {
        GuiElementOptimumProfilerCanvas.DrawText(ctx, scaledFontSize, text, x, y, r, g, b, a);
    }
}
