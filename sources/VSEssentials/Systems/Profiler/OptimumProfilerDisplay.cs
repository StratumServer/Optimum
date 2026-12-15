#nullable enable
using System;
using System.Runtime.CompilerServices;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Vintagestory.API.Common;
using Vintagestory.API.Config;

namespace Vintagestory.GameContent;

/// <summary>
/// The refresh rate of the primary monitor, for the profiler's VSync interval. GLFW's monitor queries are
/// main-thread only, so <see cref="RefreshHz"/> reads them on the game's main thread
/// (<c>RuntimeEnv.MainThreadId</c>) and returns the last value anywhere else. A window on another monitor
/// can run at a different rate; the primary monitor is the best the profiler can know without the window
/// handle.
/// </summary>
internal static class OptimumProfilerDisplay
{
    private const long RefreshAfterMs = 2000;

    private static double cachedHz;
    private static long cachedAtMs = long.MinValue;
    private static bool failureLogged;

    /// <summary>The refresh rate in hertz, or 0 when it is not known. Re-read every two seconds.</summary>
    public static double RefreshHz()
    {
        if (Environment.CurrentManagedThreadId != RuntimeEnv.MainThreadId)
        {
            return cachedHz;
        }

        long nowMs = Environment.TickCount64;
        if (cachedAtMs != long.MinValue && nowMs - cachedAtMs < RefreshAfterMs)
        {
            return cachedHz;
        }

        cachedAtMs = nowMs;
        try
        {
            cachedHz = PrimaryMonitorRefreshHz();
        }
        catch (Exception ex)
        {
            // GLFW or its native library cannot be used here: the VSync interval stays unknown and the
            // verdict falls back to its earlier rule. Say so once.
            cachedHz = 0;
            if (!failureLogged)
            {
                failureLogged = true;
                TyronThreadPool.Inst.Logger?.Warning("Profiler could not read the display refresh rate: " + ex.GetType().Name + ": " + ex.Message);
            }
        }
        return cachedHz;
    }

    // Kept out of line so the OpenTK windowing types load only when this runs, inside the caller's try.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static unsafe double PrimaryMonitorRefreshHz()
    {
        // The raw GLFW calls read one video mode. OpenTK's Monitors wrapper would also enumerate every mode
        // and query the name, work area and scale of each monitor on every call. GLFW returns null on an
        // error and may report DONT_CARE (-1) for a mode without a rate; both read as unknown.
        Monitor* monitor = GLFW.GetPrimaryMonitor();
        if (monitor == null)
        {
            return 0;
        }
        VideoMode* mode = GLFW.GetVideoMode(monitor);
        return mode == null ? 0 : Math.Max(0, mode->RefreshRate);
    }
}
