#nullable enable
using System;
using System.Collections.Generic;
using Cairo;
using Vintagestory.API.Client;

namespace Vintagestory.GameContent;

/// <summary>
/// On-demand tabbed profiler window (Pipeline, Optimum Systems, GC & Locks, World & GPU,
/// Record & Export). Rasterizes Cairo telemetry off the render thread at 4 Hz into a
/// double-buffered canvas texture and shuts down the underlying session on close when no
/// HUD overlay or active recording remains.
/// </summary>
public sealed class GuiDialogOptimumProfiler : GuiDialog
{
    private const double RedrawIntervalSec = 0.25;
    private const double TitleFontSize = 13.5;
    private const double BodyFontSize = 11.5;
    private const double SmallFontSize = 10.5;

    private readonly record struct CanvasState(ProfilerSnapshotInput SnapshotInput, int ActiveTab);

    private readonly OptimumProfilerService service;
    private readonly OptimumProfilerSession session;
    private readonly string fontName;

    private int activeTab;
    private double accumSec;

    public GuiDialogOptimumProfiler(ICoreClientAPI capi, OptimumProfilerService service, OptimumProfilerSession session)
        : base(capi)
    {
        this.service = service;
        this.session = session;
        fontName = GuiStyle.StandardFontName;
    }

    public override string ToggleKeyCombinationCode => null!;

    private GuiElementOptimumProfilerCanvas<CanvasState>? TabCanvas =>
        SingleComposer?.GetElement("tabCanvas") as GuiElementOptimumProfilerCanvas<CanvasState>;

    public override void OnGuiOpened()
    {
        base.OnGuiOpened();
        session.SetDetailsWanted(TabShowsCensusDetails(activeTab));
        Compose();
    }

    public override void OnGuiClosed()
    {
        base.OnGuiClosed();
        service.OnDialogClosed();
        // Defer disposal off mouse-click dispatch so title-bar close does not mutate interactiveElements mid-iteration.
        capi.Event.EnqueueMainThreadTask(() =>
        {
            if (!IsOpened()) ClearComposers();
        }, "optimum-profiler-dialog-close");
    }

    private void Compose()
    {
        // Assigning SingleComposer does not dispose the previous composer or its textures.
        ClearComposers();
        ElementBounds bgBounds = ElementBounds.Fill.WithFixedPadding(GuiStyle.ElementToDialogPadding);
        bgBounds.BothSizing = ElementSizing.FitToChildren;

        ElementBounds container = ElementBounds.Fixed(0, 30, 760, 500);
        bgBounds.WithChild(container);

        ElementBounds tabBounds = ElementBounds.Fixed(0, 30, 760, 28);
        ElementBounds btnBar = ElementBounds.Fixed(0, 64, 760, 28);
        ElementBounds canvasBounds = ElementBounds.Fixed(0, 98, 760, 428);

        GuiTab[] tabs =
        {
            new() { DataInt = 0, Name = "Pipeline" },
            new() { DataInt = 1, Name = "Optimum" },
            new() { DataInt = 2, Name = "GC & Locks" },
            new() { DataInt = 3, Name = "World & GPU" },
            new() { DataInt = 4, Name = "Record & Export" },
        };

        ElementBounds dialogBounds = ElementStdBounds.AutosizedMainDialog
            .WithAlignment(EnumDialogArea.CenterMiddle);

        SingleComposer = capi.Gui.CreateCompo("optimumprofilerwindow", dialogBounds)
            .AddShadedDialogBG(bgBounds)
            .AddDialogTitleBar("Optimum Integrated Profiler", OnTitleBarClose)
            .BeginChildElements(bgBounds)
                .AddHorizontalTabs(tabs, tabBounds, OnTabChanged, CairoFont.WhiteDetailText(), CairoFont.WhiteDetailText(), "tabs")
                .AddSmallButton(session.IsHudOpen ? "HUD: ON" : "HUD: OFF", OnToggleHudClicked, btnBar.FlatCopy().WithFixedWidth(95), EnumButtonStyle.Small, "btnHud")
                .AddSmallButton(session.GlCountersEnabled ? "Overdraw: ON" : "Overdraw: OFF", OnToggleGlCountersClicked, btnBar.FlatCopy().WithFixedPosition(104, 64).WithFixedWidth(122), EnumButtonStyle.Small, "btnGl")
                .AddSmallButton("Record 10s", OnRecord10Clicked, btnBar.FlatCopy().WithFixedPosition(234, 64).WithFixedWidth(105), EnumButtonStyle.Small, "btnRec10")
                .AddSmallButton("Snapshot", OnSnapshotClicked, btnBar.FlatCopy().WithFixedPosition(347, 64).WithFixedWidth(95), EnumButtonStyle.Small, "btnSnap")
                .AddSmallButton("Reset", OnResetClicked, btnBar.FlatCopy().WithFixedPosition(450, 64).WithFixedWidth(75), EnumButtonStyle.Small, "btnReset")
                .AddInteractiveElement(
                    new GuiElementOptimumProfilerCanvas<CanvasState>(
                        capi,
                        canvasBounds,
                        DrawTabCanvas,
                        fontName,
                        RequestTabRedraw,
                        static state => state.SnapshotInput.Return()),
                    "tabCanvas")
            .EndChildElements()
            .Compose();

        SingleComposer.GetHorizontalTabs("tabs")?.SetValue(activeTab, false);
        RequestTabRedraw();
    }

    private void RequestTabRedraw()
    {
        GuiElementOptimumProfilerCanvas<CanvasState>? canvas = TabCanvas;
        if (canvas == null)
        {
            return;
        }
        accumSec = 0;
        bool needsGcDetails = TabShowsGcDetails(activeTab);
        canvas.RequestRedraw(new CanvasState(session.CaptureSnapshotInput(needsGcDetails, needsGcDetails), activeTab));
    }

    private void OnTitleBarClose()
    {
        TryClose();
    }

    private void OnTabChanged(int tabIdx)
    {
        activeTab = Math.Clamp(tabIdx, 0, 4);
        session.SetDetailsWanted(TabShowsCensusDetails(activeTab));
        RequestTabRedraw();
    }

    /// <summary>The Optimum and World tabs show the detailed census; the others do not need it.</summary>
    private static bool TabShowsCensusDetails(int tab) => tab is 1 or 3;

    /// <summary>Only the GC & Locks tab displays FrameProfiler markers and sampled allocation types.</summary>
    private static bool TabShowsGcDetails(int tab) => tab == 2;

    private bool OnToggleHudClicked()
    {
        service.ToggleHud();
        RecomposeAfterClick();
        return true;
    }

    private bool OnToggleGlCountersClicked()
    {
        service.ToggleGlCounters();
        RecomposeAfterClick();
        return true;
    }

    /// <summary>
    /// The click is dispatched while the composer iterates its elements, so disposing it here
    /// would modify that collection; rebuild the button labels on the next main-thread task.
    /// </summary>
    private void RecomposeAfterClick() => capi.Event.EnqueueMainThreadTask(() =>
    {
        if (IsOpened()) Compose();
    }, "optimum-profiler-dialog");

    private bool OnRecord10Clicked()
    {
        service.StartRecording(10);
        return true;
    }

    private bool OnSnapshotClicked()
    {
        service.ExportSnapshot();
        RequestTabRedraw();
        return true;
    }

    private bool OnResetClicked()
    {
        service.ResetCounters();
        RequestTabRedraw();
        return true;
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
            GuiElementOptimumProfilerCanvas<CanvasState>? canvas = TabCanvas;
            if (canvas != null && !canvas.IsBusy)
            {
                RequestTabRedraw();
            }
        }

        base.OnRenderGUI(deltaTime);
    }

    private void DrawTabCanvas(Context ctx, double width, double height, double guiScale, CanvasState state)
    {
        ctx.Operator = Operator.Clear;
        ctx.Paint();
        ctx.Operator = Operator.Over;

        ctx.SetSourceRGBA(0.05, 0.07, 0.10, 0.85);
        ctx.Rectangle(0, 0, width, height);
        ctx.Fill();

        OptimumProfilerSnapshot snapshot = OptimumProfilerSession.BuildSnapshot(state.SnapshotInput);
        double pad = 10.0 * guiScale;
        double y = 18.0 * guiScale;

        string topLine = $"{snapshot.AvgFps:F1} FPS (1% {snapshot.Low1Fps:F1}) | Frame {snapshot.FrameDist.Mean:F1}ms (P95 {snapshot.FrameDist.P95:F1}) | GPU {snapshot.GpuSpanDist.Mean:F1}ms | {snapshot.Verdict.Category}";
        DrawText(ctx, TitleFontSize * guiScale, Truncate(topLine, 92), pad, y, 0.96, 0.97, 1.0, 1.0);
        y += 22.0 * guiScale;

        switch (state.ActiveTab)
        {
            case 0:
                DrawPipelineTab(ctx, snapshot, pad, y, width, guiScale);
                break;
            case 1:
                DrawOptimumTab(ctx, snapshot, pad, y, guiScale);
                break;
            case 2:
                DrawGcLocksTab(ctx, snapshot, pad, y, guiScale);
                break;
            case 3:
                DrawWorldTab(ctx, snapshot, pad, y, guiScale);
                break;
            case 4:
                DrawExportTab(ctx, snapshot, pad, y, guiScale);
                break;
        }
    }

    private static void DrawPipelineTab(Context ctx, OptimumProfilerSnapshot snapshot, double x, double y, double width, double guiScale)
    {
        double bodySize = BodyFontSize * guiScale;
        double smallSize = SmallFontSize * guiScale;

        DrawText(ctx, bodySize, $"Stage Breakdown (GPU ms green / CPU ms blue), CPU render {snapshot.CpuRenderMeanMs:F1}ms of {snapshot.FrameDist.Mean:F1}ms", x, y, 0.78, 0.86, 0.96, 1.0);
        y += 18.0 * guiScale;

        double maxMs = 1.0;
        for (int i = 0; i < snapshot.StageGpuMeansMs.Length; i++)
        {
            maxMs = Math.Max(maxMs, snapshot.StageGpuMeansMs[i].Value);
            if (i < snapshot.StageCpuMeansMs.Length) maxMs = Math.Max(maxMs, snapshot.StageCpuMeansMs[i].Value);
        }

        double barX = x + 105.0 * guiScale;
        double maxBarW = Math.Max(80.0, width - barX - 175.0 * guiScale);
        double rowStep = 22.0 * guiScale;

        for (int i = 0; i < snapshot.StageGpuMeansMs.Length; i++)
        {
            string label = snapshot.StageGpuMeansMs[i].Key;
            double gpu = snapshot.StageGpuMeansMs[i].Value;
            double cpu = i < snapshot.StageCpuMeansMs.Length ? snapshot.StageCpuMeansMs[i].Value : 0.0;

            DrawText(ctx, smallSize, label, x, y + 11.0 * guiScale, 0.90, 0.92, 0.95, 1.0);

            ctx.SetSourceRGBA(0.28, 0.82, 0.45, 0.85);
            ctx.Rectangle(barX, y, (gpu / maxMs) * maxBarW, 7.0 * guiScale);
            ctx.Fill();

            ctx.SetSourceRGBA(0.32, 0.72, 0.98, 0.85);
            ctx.Rectangle(barX, y + 8.0 * guiScale, (cpu / maxMs) * maxBarW, 7.0 * guiScale);
            ctx.Fill();

            DrawText(ctx, smallSize, $"GPU {gpu:F2}ms | CPU {cpu:F2}ms", barX + maxBarW + 8.0 * guiScale, y + 11.0 * guiScale, 0.84, 0.86, 0.90, 1.0);
            y += rowStep;
        }

        if (snapshot.GlPrimitivesMean.Length == ProfilerGlCounters.Count)
        {
            y += 10.0 * guiScale;
            DrawText(ctx, bodySize, "GL Hardware Primitives / SamplesPassed (Overdraw)", x, y, 0.98, 0.82, 0.35, 1.0);
            y += 16.0 * guiScale;
            for (int i = 0; i < ProfilerGlCounters.Count; i++)
            {
                DrawText(ctx, smallSize, $"{ProfilerGlCounters.Labels[i],-12}  Prims: {snapshot.GlPrimitivesMean[i],9:N0}   Samples: {snapshot.GlSamplesPassedMean[i],11:N0}", x, y, 0.88, 0.90, 0.94, 1.0);
                y += 16.0 * guiScale;
            }
        }
    }

    private static void DrawOptimumTab(Context ctx, OptimumProfilerSnapshot snapshot, double x, double y, double guiScale)
    {
        double bodySize = BodyFontSize * guiScale;
        double smallSize = SmallFontSize * guiScale;

        DrawText(ctx, bodySize, $"Optimum v{snapshot.Census.OptimumVersion} Active Counters & Summaries", x, y, 0.78, 0.86, 0.96, 1.0);
        y += 18.0 * guiScale;

        int count = Math.Min(12, snapshot.Census.OptimumCounters.Count);
        for (int i = 0; i < count; i++)
        {
            ProfilerOptimumCounterStat counter = snapshot.Census.OptimumCounters[i];
            DrawText(ctx, smallSize, $"{counter.Name,-26} hits={counter.Hits,-8} skips={counter.Skips,-8} ({counter.SkipRatePct:F1}%)", x, y, 0.88, 0.90, 0.94, 1.0);
            y += 15.0 * guiScale;
        }

        if (!string.IsNullOrEmpty(snapshot.Census.ShadowFarRenderersSummary))
        {
            y += 6.0 * guiScale;
            DrawText(ctx, smallSize, Truncate($"ShadowFar renderers: {snapshot.Census.ShadowFarRenderersSummary}", 105), x, y, 0.98, 0.78, 0.38, 1.0);
            y += 15.0 * guiScale;
        }

        int sumMax = Math.Min(5, snapshot.Census.OptimumSummaries.Count);
        for (int i = 0; i < sumMax; i++)
        {
            KeyValuePair<string, string> entry = snapshot.Census.OptimumSummaries[i];
            DrawText(ctx, smallSize, Truncate($"{entry.Key}: {entry.Value.Replace('\n', ' ')}", 105), x, y, 0.76, 0.84, 0.92, 1.0);
            y += 14.0 * guiScale;
        }
    }

    private static void DrawGcLocksTab(Context ctx, OptimumProfilerSnapshot snapshot, double x, double y, double guiScale)
    {
        double bodySize = BodyFontSize * guiScale;
        double smallSize = SmallFontSize * guiScale;
        ProfilerRuntimeSnapshot runtime = snapshot.Runtime;

        DrawText(ctx, bodySize, $"Sampled allocs SOH {runtime.SohBytes / 1048576.0:F1} MB | LOH {runtime.LohBytes / 1048576.0:F1} MB | GC pause {snapshot.GcPausePct:F2}% | Locks {runtime.ContentionCount} ({runtime.ContentionTotalMs:F1}ms, all threads)", x, y, 0.78, 0.86, 0.96, 1.0);
        y += 18.0 * guiScale;

        int topN = Math.Min(10, runtime.TopTypes.Count);
        for (int i = 0; i < topN; i++)
        {
            ProfilerAllocTypeEntry typeEntry = runtime.TopTypes[i];
            DrawText(ctx, smallSize, Truncate($"{typeEntry.SharePct,5:F1}%  {typeEntry.Bytes / 1048576.0,6:F2} MB  (LOH {typeEntry.LohBytes / 1048576.0:F2} MB)  {typeEntry.TypeName}", 98), x, y, 0.90, 0.92, 0.95, 1.0);
            y += 15.0 * guiScale;
        }

        y += 8.0 * guiScale;
        DrawText(ctx, bodySize, "FrameProfiler Top Markers", x, y, 0.98, 0.82, 0.38, 1.0);
        y += 16.0 * guiScale;

        int markerCount = Math.Min(8, snapshot.FrameProfilerMarkers.Count);
        for (int i = 0; i < markerCount; i++)
        {
            ProfilerMarkerStat marker = snapshot.FrameProfilerMarkers[i];
            DrawText(ctx, smallSize, Truncate($"{marker.TotalMs,8:F1} ms  (max {marker.MaxMs:F2} ms, {marker.Calls}x)  {marker.Path}", 98), x, y, 0.80, 0.86, 0.92, 1.0);
            y += 14.0 * guiScale;
        }
    }

    private static void DrawWorldTab(Context ctx, OptimumProfilerSnapshot snapshot, double x, double y, double guiScale)
    {
        double bodySize = BodyFontSize * guiScale;
        double smallSize = SmallFontSize * guiScale;
        ProfilerCensusSnapshot census = snapshot.Census;

        DrawText(ctx, bodySize, $"GL: {Truncate(census.GlRenderer, 72)} ({census.GlVersion})", x, y, 0.78, 0.86, 0.96, 1.0);
        y += 18.0 * guiScale;
        DrawText(ctx, smallSize, $"Chunks: total={census.ChunksTotal}, empty={census.ChunksEmpty}, unpacked={census.ChunksUnpacked}, awaitingTess={census.ChunksAwaitingTessellation}, dirtyQueue={census.DirtyQueueCount}, tess/s={census.ChunksTesselatedPerSecond}", x, y, 0.90, 0.92, 0.95, 1.0);
        y += 15.0 * guiScale;
        DrawText(ctx, smallSize, $"Entities: loaded={census.EntitiesLoaded}, rendered={census.EntitiesRendered}, shadow={census.EntitiesShadowRendered}, animators={census.EntitiesActiveAnimators} | Shaders={census.ShaderCount} (err={census.ShaderLoadErrors}) | GUIs={census.OpenedGuiCount}", x, y, 0.90, 0.92, 0.95, 1.0);
        y += 20.0 * guiScale;

        DrawText(ctx, bodySize, "Chunk MeshDataPools", x, y, 0.98, 0.82, 0.38, 1.0);
        y += 16.0 * guiScale;
        int poolCount = Math.Min(7, census.MeshPools.Count);
        for (int i = 0; i < poolCount; i++)
        {
            ProfilerMeshPoolPassStat pool = census.MeshPools[i];
            DrawText(ctx, smallSize, $"{pool.Pass,-16} pools={pool.PoolCount,2}  verts={pool.UsedVertices,8:N0}/{pool.CapacityVertices,8:N0}  renderedTris={pool.RenderedTris,8:N0}", x, y, 0.86, 0.90, 0.94, 1.0);
            y += 15.0 * guiScale;
        }

        if (census.TopBlockEntities.Count > 0)
        {
            y += 8.0 * guiScale;
            DrawText(ctx, bodySize, "Top BlockEntities", x, y, 0.98, 0.82, 0.38, 1.0);
            y += 16.0 * guiScale;
            int blockEntityCount = Math.Min(6, census.TopBlockEntities.Count);
            for (int i = 0; i < blockEntityCount; i++)
            {
                KeyValuePair<string, int> entry = census.TopBlockEntities[i];
                DrawText(ctx, smallSize, $"{entry.Key,-36} {entry.Value}", x, y, 0.84, 0.88, 0.92, 1.0);
                y += 14.0 * guiScale;
            }
        }
    }

    private static void DrawExportTab(Context ctx, OptimumProfilerSnapshot snapshot, double x, double y, double guiScale)
    {
        double bodySize = BodyFontSize * guiScale;
        double smallSize = SmallFontSize * guiScale;

        DrawText(ctx, bodySize, "Recording & Perfetto Bundle Export", x, y, 0.78, 0.86, 0.96, 1.0);
        y += 22.0 * guiScale;

        string status = snapshot.IsRecording
            ? $"Recording active: {snapshot.RecordingElapsedSec:F1}s / {snapshot.RecordingTargetSec:F0}s"
            : "Idle (click 'Record 10s' or 'Snapshot', or run .optimum profiler record 15)";
        DrawText(ctx, bodySize, status, x, y, snapshot.IsRecording ? 0.98 : 0.85, snapshot.IsRecording ? 0.42 : 0.92, snapshot.IsRecording ? 0.42 : 0.88, 1.0);
        y += 22.0 * guiScale;

        DrawText(ctx, smallSize, "Bundle files written per export:", x, y, 0.88, 0.90, 0.95, 1.0);
        y += 16.0 * guiScale;
        DrawText(ctx, smallSize, "1) trace.perfetto.json.gz  (open directly in https://ui.perfetto.dev)", x, y, 0.80, 0.88, 0.96, 1.0);
        y += 15.0 * guiScale;
        DrawText(ctx, smallSize, "2) summary.json             (hardware, Optimum diagnostics, GL/GC/world stats)", x, y, 0.80, 0.88, 0.96, 1.0);
        y += 15.0 * guiScale;
        DrawText(ctx, smallSize, "3) report.md                (concise issue/PR report)", x, y, 0.80, 0.88, 0.96, 1.0);
        y += 24.0 * guiScale;

        string last = string.IsNullOrEmpty(snapshot.LastExportPath) ? "(none exported yet this session)" : snapshot.LastExportPath;
        DrawText(ctx, smallSize, Truncate($"Last export: {last}", 105), x, y, 0.55, 0.92, 0.65, 1.0);
    }

    private static void DrawText(Context ctx, double scaledFontSize, string text, double x, double y, double r, double g, double b, double a)
    {
        GuiElementOptimumProfilerCanvas.DrawText(ctx, scaledFontSize, text, x, y, r, g, b, a);
    }

    private static string Truncate(string text, int maxLen) => text.Length <= maxLen ? text : text.Substring(0, maxLen - 3) + "...";
}
