#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;
using Cairo;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace Vintagestory.GameContent;

/// <summary>
/// Off-thread Cairo canvas with ping-pong double-buffered texture upload for the profiler window
/// and HUD overlay. Rasterizes on a worker thread into a reusable pixel buffer and uploads the
/// flushed surface via <c>LoadOrUpdateCairoTexture</c> into the idle back texture, avoiding
/// per-redraw Ganesh FBO switches, synchronous GL state/error queries, and LOH buffer churn on
/// the render thread.
/// </summary>
internal sealed class GuiElementOptimumProfilerCanvas<TState> : GuiElement, IThreadPoolWorkItem
{
    public delegate void DrawCanvasAction(Context ctx, double innerWidth, double innerHeight, double guiScale, TState state);

    private readonly struct DrawRequest
    {
        public readonly TState State;
        public readonly int OuterWidth;
        public readonly int OuterHeight;
        public readonly double InnerWidth;
        public readonly double InnerHeight;
        public readonly double GuiScale;

        public DrawRequest(TState state, int outerWidth, int outerHeight, double innerWidth, double innerHeight, double guiScale)
        {
            State = state;
            OuterWidth = outerWidth;
            OuterHeight = outerHeight;
            InnerWidth = innerWidth;
            InnerHeight = innerHeight;
            GuiScale = guiScale;
        }
    }

    private readonly DrawCanvasAction drawCanvas;
    private readonly string fontName;
    private readonly Action? onBoundsComposed;
    private readonly Action<TState>? releaseState;
    private readonly LoadedTexture[] textures;
    private readonly object sync = new();

    private int activeTextureIndex = -1;
    private bool workerRunning;
    private bool disposed;
    private int loggedWorkerError;
    private DrawRequest? pendingRequest;
    private DrawRequest activeRequest;
    private byte[]? activeBuffer;
    private ImageSurface? completedSurface;
    private byte[]? completedBuffer;
    private GCHandle completedPin;
    private byte[]? recycledBuffer;

    public GuiElementOptimumProfilerCanvas(
        ICoreClientAPI capi,
        ElementBounds bounds,
        DrawCanvasAction drawCanvas,
        string? fontName = null,
        Action? onBoundsComposed = null,
        Action<TState>? releaseState = null)
        : base(capi, bounds)
    {
        this.drawCanvas = drawCanvas;
        this.fontName = fontName ?? GuiStyle.StandardFontName;
        this.onBoundsComposed = onBoundsComposed;
        this.releaseState = releaseState;
        textures = new[] { new LoadedTexture(capi), new LoadedTexture(capi) };
    }

    public override void ComposeElements(Context ctxStatic, ImageSurface surfaceStatic)
    {
        Bounds.CalcWorldBounds();
        onBoundsComposed?.Invoke();
    }

    /// <summary>
    /// Schedules a background rasterization for <paramref name="state"/>. When a redraw is already
    /// in flight or waiting for upload, the latest state coalesces in place without starting a
    /// second worker. Must be called on the main thread.
    /// </summary>
    public void RequestRedraw(TState state)
    {
        int outerWidth = Math.Max(1, Bounds.OuterWidthInt);
        int outerHeight = Math.Max(1, Bounds.OuterHeightInt);
        double innerWidth = Math.Max(1.0, Bounds.InnerWidth);
        double innerHeight = Math.Max(1.0, Bounds.InnerHeight);
        double guiScale = RuntimeEnv.GUIScale;

        DrawRequest request = new(state, outerWidth, outerHeight, innerWidth, innerHeight, guiScale);
        bool shouldStart = false;
        DrawRequest? overwritten = null;

        lock (sync)
        {
            if (disposed)
            {
                overwritten = request;
            }
            else if (!workerRunning && completedSurface == null)
            {
                activeRequest = request;
                activeBuffer = recycledBuffer;
                recycledBuffer = null;
                workerRunning = true;
                shouldStart = true;
            }
            else
            {
                overwritten = pendingRequest;
                pendingRequest = request;
            }
        }

        if (overwritten is DrawRequest dropped)
        {
            releaseState?.Invoke(dropped.State);
        }

        if (shouldStart)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
    }

    /// <summary>True while a worker draw is running or a completed surface is awaiting upload.</summary>
    public bool IsBusy
    {
        get
        {
            lock (sync)
            {
                return workerRunning || completedSurface != null;
            }
        }
    }

    public override void RenderInteractiveElements(float deltaTime)
    {
        UploadCompletedSurface();
        if (activeTextureIndex >= 0 && textures[activeTextureIndex].TextureId != 0)
        {
            api.Render.Render2DTexture(textures[activeTextureIndex].TextureId, Bounds);
        }
    }

    public override void OnMouseDownOnElement(ICoreClientAPI api, MouseEvent args)
    {
        // The canvas has no interactive click targets.
    }

    public override void Dispose()
    {
        ImageSurface? leftover;
        GCHandle leftoverPin;
        DrawRequest? droppedPending;
        lock (sync)
        {
            disposed = true;
            droppedPending = pendingRequest;
            pendingRequest = null;
            leftover = completedSurface;
            completedSurface = null;
            completedBuffer = null;
            leftoverPin = completedPin;
            completedPin = default;
            recycledBuffer = null;
        }

        if (droppedPending is DrawRequest pending)
        {
            releaseState?.Invoke(pending.State);
        }

        DisposeSurfaceAndPin(ref leftover, ref leftoverPin);
        textures[0].Dispose();
        textures[1].Dispose();
        activeTextureIndex = -1;
        base.Dispose();
    }

    private void UploadCompletedSurface()
    {
        ImageSurface? surface;
        byte[]? buffer;
        GCHandle pin;
        lock (sync)
        {
            if (disposed || completedSurface == null)
            {
                return;
            }
            surface = completedSurface;
            completedSurface = null;
            buffer = completedBuffer;
            completedBuffer = null;
            pin = completedPin;
            completedPin = default;
        }

        bool sizeMismatch = false;
        try
        {
            int expectedWidth = Math.Max(1, Bounds.OuterWidthInt);
            int expectedHeight = Math.Max(1, Bounds.OuterHeightInt);
            if (surface.Width == expectedWidth && surface.Height == expectedHeight)
            {
                int backIndex = activeTextureIndex < 0 ? 0 : (activeTextureIndex ^ 1);
                LoadedTexture target = textures[backIndex];
                api.Gui.LoadOrUpdateCairoTexture(surface, true, ref target);
                textures[backIndex] = target;
                activeTextureIndex = backIndex;
            }
            else
            {
                sizeMismatch = true;
            }
        }
        finally
        {
            try
            {
                DisposeSurfaceAndPin(ref surface, ref pin);
            }
            finally
            {
                bool startedPending = RecycleAndStartNext(buffer);
                if (sizeMismatch && !startedPending)
                {
                    onBoundsComposed?.Invoke();
                }
            }
        }
    }

    void IThreadPoolWorkItem.Execute()
    {
        DrawRequest request;
        byte[]? buffer;
        lock (sync)
        {
            request = activeRequest;
            activeRequest = default;
            buffer = activeBuffer;
            activeBuffer = null;
        }

        ImageSurface? surface = null;
        GCHandle pin = default;
        try
        {
            int stride = checked(request.OuterWidth * 4);
            int requiredBytes = checked(stride * request.OuterHeight);
            if (buffer == null || buffer.Length != requiredBytes)
            {
                buffer = new byte[requiredBytes];
            }

            // Pin for the full lifetime of the surface so native libcairo cannot observe a moved
            // array, while passing byte[] keeps managed Skia surfaces on the in-place raster path.
            pin = GCHandle.Alloc(buffer, GCHandleType.Pinned);
            surface = new ImageSurface(buffer, Format.Argb32, request.OuterWidth, request.OuterHeight, stride);

            using (var ctx = new Context(surface))
            {
                using var fontOptions = new FontOptions { Antialias = Antialias.Subpixel };
                ctx.FontOptions = fontOptions;
                ctx.SelectFontFace(fontName, FontSlant.Normal, FontWeight.Normal);
                drawCanvas(ctx, request.InnerWidth, request.InnerHeight, request.GuiScale, request.State);
            }

            surface.Flush();

            lock (sync)
            {
                if (disposed)
                {
                    workerRunning = false;
                    return;
                }
                completedSurface = surface;
                completedBuffer = buffer;
                completedPin = pin;
                surface = null;
                pin = default;
                workerRunning = false;
            }
        }
        catch (Exception ex)
        {
            if (Interlocked.Exchange(ref loggedWorkerError, 1) == 0)
            {
                api?.Logger?.Warning("[Optimum] Profiler canvas redraw failed: {0}", ex.Message);
            }

            // Release the surface and pin before recycling buffer or starting another worker.
            DisposeSurfaceAndPin(ref surface, ref pin);
            RecycleAndStartNext(buffer, clearWorkerRunning: true);
        }
        finally
        {
            releaseState?.Invoke(request.State);
            DisposeSurfaceAndPin(ref surface, ref pin);
        }
    }

    private bool RecycleAndStartNext(byte[]? buffer, bool clearWorkerRunning = false)
    {
        bool startNext = false;
        lock (sync)
        {
            if (clearWorkerRunning)
            {
                workerRunning = false;
            }
            if (!disposed)
            {
                if (buffer != null && recycledBuffer == null)
                {
                    recycledBuffer = buffer;
                }
                if (!workerRunning && completedSurface == null && pendingRequest is DrawRequest next)
                {
                    pendingRequest = null;
                    activeRequest = next;
                    activeBuffer = recycledBuffer;
                    recycledBuffer = null;
                    workerRunning = true;
                    startNext = true;
                }
            }
        }

        if (startNext)
        {
            ThreadPool.UnsafeQueueUserWorkItem(this, preferLocal: false);
        }
        return startNext;
    }

    private static void DisposeSurfaceAndPin(ref ImageSurface? surface, ref GCHandle pin)
    {
        try
        {
            surface?.Dispose();
        }
        finally
        {
            surface = null;
            if (pin.IsAllocated)
            {
                pin.Free();
                pin = default;
            }
        }
    }
}

internal static class GuiElementOptimumProfilerCanvas
{
    /// <summary>
    /// Thread-safe Cairo text draw helper. Assumes <c>SelectFontFace</c> and <c>FontOptions</c>
    /// were configured once on <paramref name="ctx"/> before drawing, avoiding per-line
    /// <c>CairoFont.SetupContext</c> mutations and <c>FontOptions</c> allocations.
    /// </summary>
    public static void DrawText(Context ctx, double scaledFontSize, string text, double x, double y, double r, double g, double b, double a)
    {
        ctx.SetFontSize(scaledFontSize);
        ctx.SetSourceRGBA(r, g, b, a);
        ctx.MoveTo(x, y);
        ctx.ShowText(text);
    }
}
