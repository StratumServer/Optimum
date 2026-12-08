using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Cairo;
using SkiaSharp;
using Xunit;
using OpenTK.Graphics.OpenGL;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Vintagestory.API.Config;

namespace Optimum.Tests;

// Asserts exact preparation cache counters, so it shares the non-parallel collection with the other cache tests.
[Collection("GUI metrics")]
public sealed class SkiaIconBurstRegressionTests : IDisposable
{
    private readonly bool originalCacheEnabled = RecordedPreparationCache.Enabled;

    public SkiaIconBurstRegressionTests()
    {
        _ = CairoAPI.Version;
        RecordedPreparationCache.Enabled = true;
        RecordedPreparationCache.Clear();
        RecordedPreparationCache.ResetCounters();
    }

    public void Dispose()
    {
        RecordedPreparationCache.Clear();
        RecordedPreparationCache.ResetCounters();
        RecordedPreparationCache.Enabled = originalCacheEnabled;
    }

    [Fact]
    public void CopySkiaPath_AvoidsLohPathElementArrays_AndPreservesCurvedAndFlattenedPixels()
    {
        static byte[] RenderComplexPath(bool antialias)
        {
            using var surface = ImageSurface.CreateForRecordedGui(Format.Argb32, 96, 96);
            using (var ctx = new Context(surface))
            {
                ctx.Antialias = antialias ? Antialias.Default : Antialias.None;
                ctx.Scale(1.25, 0.9);
                ctx.Translate(4, 6);
                ctx.SetSourceRGBA(0.2, 0.65, 0.9, 0.85);
                ctx.MoveTo(4, 4);
                // 600 cubic segments = 1800 points; legacy PathElement[] (56 B/elem) exceeded 85 KB LOH.
                for (int i = 0; i < 600; i++)
                {
                    double x = 4 + (i % 30) * 2.2;
                    double y = 4 + (i / 30) * 3.5;
                    ctx.CurveTo(x + 0.5, y - 0.5, x + 1.2, y + 0.8, x + 1.8, y + 0.2);
                }
                ctx.ClosePath();
                ctx.FillPreserve();
                ctx.SetSourceRGBA(0.95, 0.3, 0.2, 1.0);
                ctx.LineWidth = 1.5;
                ctx.Stroke();
            }

            using var bitmap = new SKBitmap(96, 96, SKColorType.Bgra8888, SKAlphaType.Premul);
            using (var canvas = new SKCanvas(bitmap))
            {
                Assert.True(surface.TryDrawRecordedCommands(canvas));
            }
            var pixels = new byte[96 * 96 * 4];
            Marshal.Copy(bitmap.GetPixels(), pixels, 0, pixels.Length);
            return pixels;
        }

        RecordedPreparationCache.Enabled = false;
        byte[] uncachedSmooth = RenderComplexPath(antialias: true);
        byte[] uncachedFlat = RenderComplexPath(antialias: false);

        RecordedPreparationCache.Enabled = true;
        RecordedPreparationCache.Clear();
        RecordedPreparationCache.ResetCounters();
        Assert.Equal(uncachedSmooth, RenderComplexPath(antialias: true));
        Assert.Equal(uncachedFlat, RenderComplexPath(antialias: false));

        // Warm measurement on direct CopySkiaPath hit: must not allocate a 90 KB+ PathElement[] on LOH or a 19 KB long[] key.
        var state = new ManagedGraphicsState(Status.Success);
        state.MoveTo(2, 2);
        for (int i = 0; i < 600; i++)
        {
            state.CurveTo(2 + (i % 20), 3 + (i / 20), 4 + (i % 20), 5 + (i / 20), 6 + (i % 20), 4 + (i / 20));
        }
        state.ClosePath();

        // Prime cache + thread-static scratch once.
        using (SKPath prime = RecordedGuiDrawing.CopyPath(state))
        {
            Assert.True(prime.PointCount > 600);
        }

        long hitsBefore = RecordedPreparationCache.PathHits;
        long allocBefore = GC.GetAllocatedBytesForCurrentThread();
        using (SKPath hitPath = RecordedGuiDrawing.CopyPath(state))
        {
            long allocDelta = GC.GetAllocatedBytesForCurrentThread() - allocBefore;
            Assert.True(hitPath.PointCount > 600);
            Assert.Equal(hitsBefore + 1, RecordedPreparationCache.PathHits);
            Assert.True(allocDelta < 4096, $"Expected < 4 KB managed allocation on cached path hit, got {allocDelta} B.");
        }
    }

    [Fact]
    public void SmallSurfaceCpuRoute_AcceptsOnlyPlainVectorRecordings()
    {
        using (var shapes = ImageSurface.CreateForRecordedGui(Format.Argb32, 28, 28))
        {
            using (var ctx = new Context(shapes))
            {
                ctx.SetSourceRGBA(0.2, 0.8, 0.4, 1.0);
                ctx.Arc(14, 14, 10, 0, Math.PI * 2);
                ctx.Fill();
                using var gradient = new LinearGradient(0, 0, 28, 0);
                gradient.AddColorStop(0, new Color(1, 0, 0, 1));
                gradient.AddColorStop(1, new Color(0, 0, 1, 1));
                ctx.SetSource(gradient);
                ctx.LineWidth = 2;
                ctx.Rectangle(2, 2, 24, 24);
                ctx.Stroke();
            }
            Assert.True(shapes.IsPlainVectorRecording());
        }

        // Stroked/filled TextPath outlines carry pure SKPath geometry with no LCD glyph shader, so small outlined HUD
        // labels take the fast CPU vector route directly.
        using (var textPath = ImageSurface.CreateForRecordedGui(Format.Argb32, 96, 32))
        {
            using (var ctx = new Context(textPath))
            {
                ctx.SelectFontFace("Sans", FontSlant.Normal, FontWeight.Bold);
                ctx.SetFontSize(16);
                ctx.MoveTo(4, 22);
                ctx.TextPath("12:34");
                ctx.LineWidth = 2.0;
                ctx.SetSourceRGBA(0, 0, 0, 0.5);
                ctx.StrokePreserve();
                ctx.SetSourceRGBA(1, 1, 1, 1);
                ctx.Fill();
            }
            Assert.True(textPath.IsPlainVectorRecording());
            Assert.Equal(SurfaceRecordingState.Recording, textPath.RecordingState);
        }

        // Glyph-run ShowText goes through the LCD compositor and image sources through image sampling; on the CPU
        // raster both can take tens of milliseconds, so these surfaces stay on the Ganesh route.
        using (var text = ImageSurface.CreateForRecordedGui(Format.Argb32, 96, 24))
        {
            using (var ctx = new Context(text))
            {
                ctx.SetSourceRGBA(1, 1, 1, 1);
                ctx.SelectFontFace("Sans", FontSlant.Normal, FontWeight.Normal);
                ctx.SetFontSize(14);
                ctx.MoveTo(2, 18);
                ctx.ShowText("Coordinates");
            }
            Assert.False(text.IsPlainVectorRecording());
            Assert.Equal(SurfaceRecordingState.Recording, text.RecordingState);
        }

        using (var source = ImageSurface.CreateForRecordedGui(Format.Argb32, 8, 8))
        using (var composited = ImageSurface.CreateForRecordedGui(Format.Argb32, 28, 28))
        {
            using (var ctx = new Context(source))
            {
                ctx.SetSourceRGBA(1, 0, 0, 1);
                ctx.Paint();
            }
            using (var ctx = new Context(composited))
            {
                ctx.SetSourceSurface(source, 4, 4);
                ctx.Paint();
            }
            Assert.False(composited.IsPlainVectorRecording());
        }
    }

    [NanoSvgFact]
    public void AcquireRaster_ReusesCachedPixelsWithoutDecodingSvgText_AndMatchesOverlayOutput()
    {
        const string svg = "<svg xmlns='http://www.w3.org/2000/svg' width='28' height='28'><circle cx='14' cy='14' r='10' fill='#3585cd'/><rect x='10' y='6' width='8' height='16' fill='#d7396b' fill-opacity='.75'/></svg>";
        byte[] svgBytes = Encoding.UTF8.GetBytes(svg);

        foreach (int? tint in new int?[] { null, unchecked((int)0xDF44BBEE) })
        {
            int decodeCalls = 0;
            using var first = RecordedSvgGeometry.AcquireRaster(svgBytes, () =>
            {
                decodeCalls++;
                return svg;
            }, textureWidth: 42, textureHeight: 42, width: 28, height: 28, tint: tint);

            Assert.Equal(1, decodeCalls);
            Assert.Equal(42 * 42 * 4, first.Pixels.Length);

            long rasterHitsBefore = RecordedPreparationCache.RasterHits;
            using var second = RecordedSvgGeometry.AcquireRaster(svgBytes, () =>
            {
                decodeCalls++;
                return svg;
            }, textureWidth: 42, textureHeight: 42, width: 28, height: 28, tint: tint);

            Assert.Equal(1, decodeCalls);
            Assert.Equal(rasterHitsBefore + 1, RecordedPreparationCache.RasterHits);
            Assert.Same(first.Pixels, second.Pixels);

            // Compare against legacy SKPicture + ImageSurface.RecordPicture(textureColorOrder: true) output.
            using SKPicture picture = RecordedSvgGeometry.Parse(svg, 42, 42, 28, 28, tint, textureColorOrder: true);
            using var legacySurface = ImageSurface.CreateForRecordedGui(Format.Argb32, 42, 42);
            Assert.True(legacySurface.RecordPicture(picture, 0, 0, 42, 42, tint, _ => { }, textureColorOrder: true));
            using var legacyBitmap = new SKBitmap(new SKImageInfo(42, 42, SKColorType.Bgra8888, SKAlphaType.Premul));
            using var props = new SKSurfaceProperties(SKPixelGeometry.RgbHorizontal);
            using (var skSurface = SKSurface.Create(legacyBitmap.Info, legacyBitmap.GetPixels(), legacyBitmap.RowBytes, props))
            {
                Assert.True(legacySurface.TryDrawRecordedCommands(skSurface));
                skSurface.Canvas.Flush();
            }

            byte[] legacyBgra = new byte[42 * 42 * 4];
            Marshal.Copy(legacyBitmap.GetPixels(), legacyBgra, 0, legacyBgra.Length);
            for (int i = 0; i < legacyBgra.Length; i += 4)
            {
                // Legacy CPU SKSurface stores Bgra8888 (uploaded as GL_BGRA); AcquireRaster stores Rgba8888 (uploaded as GL_RGBA).
                byte expectedR = legacyBgra[i + 2];
                byte expectedG = legacyBgra[i + 1];
                byte expectedB = legacyBgra[i];
                byte expectedA = legacyBgra[i + 3];
                Assert.InRange(Math.Abs(expectedR - first.Pixels[i]), 0, 1);
                Assert.InRange(Math.Abs(expectedG - first.Pixels[i + 1]), 0, 1);
                Assert.InRange(Math.Abs(expectedB - first.Pixels[i + 2]), 0, 1);
                Assert.InRange(Math.Abs(expectedA - first.Pixels[i + 3]), 0, 1);
            }
        }
    }
}

[Collection("OptimumConfig")]
public sealed class SkiaIconBurstUploadGlTests
{
    // Loads VintagestoryLib by reflection, like the other OpenGL context tests, so it needs no donor project reference.
    [GlContextFact]
    public void IconBurstUploads_PreserveCallerGlState_IsolateTextureLifetimes_AndSupportReuse()
    {
        const BindingFlags HiddenStatic = BindingFlags.NonPublic | BindingFlags.Static;
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string libPath = PatchReader.FindRepositoryFile($"build/VintagestoryLib/bin/{configuration}/net10.0/VintagestoryLib.dll");
        Assembly lib = Assembly.LoadFrom(libPath);
        Type backend = lib.GetType("Vintagestory.Client.NoObf.OptimumGuiGpuProbeBackend", throwOnError: true)!;
        MethodInfo tryRunOnce = backend.GetMethod("TryRunOnce")!;
        MethodInfo uploadRgba = backend.GetMethod("TryUploadRgbaTexture")!;
        MethodInfo uploadSmall = backend.GetMethod("TryCreateFastSmallTexture")!;
        MethodInfo ackRecreated = backend.GetMethod("AcknowledgeContextRecreated")!;
        MethodInfo resetDiag = backend.GetMethod("ResetRenderingDiagnostics")!;

        GLFWProvider.CheckForMainThread = false;
        bool origGpuEnabled = OptimumConfig.GuiGpuRenderEnabled;
        string origBackend = OptimumConfig.GuiRenderBackend;
        using var window = new NativeWindow(new NativeWindowSettings
        {
            StartVisible = false,
            APIVersion = new Version(3, 3),
            Profile = ContextProfile.Core,
            Flags = ContextFlags.ForwardCompatible,
            ClientSize = new OpenTK.Mathematics.Vector2i(64, 64),
        });
        window.MakeCurrent();
        while (GL.GetError() != OpenTK.Graphics.OpenGL.ErrorCode.NoError) { }

        int sentinelTex = 0;
        var createdTextures = new List<int>(160);
        try
        {
            ackRecreated.Invoke(null, null);
            resetDiag.Invoke(null, null);
            backend.GetField("attempted", HiddenStatic)!.SetValue(null, 0);
            backend.GetField("AllowSoftwareRendererForTest", HiddenStatic)!.SetValue(null, true);
            OptimumConfig.GuiGpuRenderEnabled = true;
            OptimumConfig.GuiRenderBackend = OptimumConfig.GuiRenderBackendSkiaGpu;

            int threadId = Environment.CurrentManagedThreadId;
            _ = tryRunOnce.Invoke(null, [threadId]);
            Assert.True(OptimumConfig.EffectiveGuiGpuRender);

            sentinelTex = GL.GenTexture();
            GL.BindTexture(TextureTarget.Texture2D, sentinelTex);
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 8);
            GL.PixelStore((PixelStoreParameter)0x0CF2, 19); // UNPACK_ROW_LENGTH

            const string iconSvg = "<svg xmlns='http://www.w3.org/2000/svg' width='28' height='28'><path d='M4 14 L14 4 L24 14 L14 24 Z' fill='#ffffff'/></svg>";
            byte[] svgData = Encoding.UTF8.GetBytes(iconSvg);
            int[] palette = [unchecked((int)0xFFFF5533), unchecked((int)0xFF33CC77), unchecked((int)0xFF4488FF), unchecked((int)0xFFFFDD44)];

            // Warm pass + burst pass of 124 SVG icons + 15 small Cairo surfaces (139 total, matching MobsRadar).
            var distinctIds = new HashSet<int>();
            for (int round = 0; round < 2; round++)
            {
                for (int i = 0; i < 124; i++)
                {
                    using var raster = RecordedSvgGeometry.AcquireRaster(svgData, () => iconSvg, 42, 42, 28, 28, palette[i & 3]);
                    object?[] args = [raster.Pixels, 42, 42, true, threadId, 0, null];
                    Assert.True((bool)uploadRgba.Invoke(null, args)!);
                    int texId = (int)args[5]!;
                    Assert.True(texId > 0);
                    createdTextures.Add(texId);
                    if (round == 1) Assert.True(distinctIds.Add(texId));
                }

                for (int i = 0; i < 15; i++)
                {
                    using var small = ImageSurface.CreateForRecordedGui(Format.Argb32, 28, 28);
                    using (var ctx = new Context(small))
                    {
                        ctx.SetSourceRGBA(0.2, 0.8, 0.4, 1.0);
                        ctx.Arc(14, 14, 10, 0, Math.PI * 2);
                        ctx.Fill();
                    }
                    object?[] args = [small, false, threadId, 0, 0];
                    Assert.True((bool)uploadSmall.Invoke(null, args)!);
                    int texId = (int)args[3]!;
                    Assert.True(texId > 0);
                    createdTextures.Add(texId);
                    if (round == 1) Assert.True(distinctIds.Add(texId));
                }
            }

            Assert.Equal(139, distinctIds.Count);

            // Caller GL binding and unpack state must remain intact across all 278 uploads.
            GL.GetInteger(GetPName.TextureBinding2D, out int boundAfter);
            GL.GetInteger((GetPName)0x0CF5, out int alignAfter);
            GL.GetInteger((GetPName)0x0CF2, out int rowLenAfter);
            Assert.Equal(sentinelTex, boundAfter);
            Assert.Equal(8, alignAfter);
            Assert.Equal(19, rowLenAfter);

            // Reset unpack state to read back textures cleanly.
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
            GL.PixelStore((PixelStoreParameter)0x0CF2, 0);

            // Deleting one cached-SVG texture must not invalidate another texture uploaded from the same cached raster.
            int firstSvgTex = createdTextures[0];
            int fifthSvgTex = createdTextures[4]; // same palette[0] cache entry!
            GL.DeleteTexture(firstSvgTex);
            createdTextures[0] = 0;

            byte[] readback = new byte[42 * 42 * 4];
            GL.BindTexture(TextureTarget.Texture2D, fifthSvgTex);
            GL.GetTexImage(TextureTarget.Texture2D, 0, PixelFormat.Rgba, PixelType.UnsignedByte, readback);
            int centerOffset = (21 * 42 + 21) * 4;
            Assert.Equal(0xFF, readback[centerOffset + 3]);

            // Reusable texture update via TexSubImage2D must preserve the texture handle and update pixels.
            int reusable = createdTextures[^1];
            using (var updateSurface = ImageSurface.CreateForRecordedGui(Format.Argb32, 28, 28))
            {
                using (var ctx = new Context(updateSurface))
                {
                    ctx.SetSourceRGBA(1.0, 0.0, 0.0, 1.0);
                    ctx.Rectangle(0, 0, 28, 28);
                    ctx.Fill();
                }
                object?[] reuseArgs = [updateSurface, false, threadId, 0, reusable];
                Assert.True((bool)uploadSmall.Invoke(null, reuseArgs)!);
                Assert.Equal(reusable, (int)reuseArgs[3]!);
            }

            // A text surface is refused before anything is drawn, so its recording stays open for the Ganesh route.
            using (var textSurface = ImageSurface.CreateForRecordedGui(Format.Argb32, 96, 24))
            {
                using (var ctx = new Context(textSurface))
                {
                    ctx.SetSourceRGBA(1, 1, 1, 1);
                    ctx.SelectFontFace("Sans", FontSlant.Normal, FontWeight.Normal);
                    ctx.SetFontSize(14);
                    ctx.MoveTo(2, 18);
                    ctx.ShowText("Coordinates");
                }
                object?[] textArgs = [textSurface, false, threadId, 0, 0];
                Assert.False((bool)uploadSmall.Invoke(null, textArgs)!);
                Assert.Equal(0, (int)textArgs[3]!);
                Assert.Equal(SurfaceRecordingState.Recording, textSurface.RecordingState);
            }

            byte[] updatedPixels = new byte[28 * 28 * 4];
            GL.BindTexture(TextureTarget.Texture2D, reusable);
            GL.GetTexImage(TextureTarget.Texture2D, 0, PixelFormat.Rgba, PixelType.UnsignedByte, updatedPixels);
            Assert.Equal(255, updatedPixels[0]);
            Assert.Equal(0, updatedPixels[1]);
            Assert.Equal(0, updatedPixels[2]);
            Assert.Equal(255, updatedPixels[3]);
        }
        finally
        {
            GL.PixelStore(PixelStoreParameter.UnpackAlignment, 4);
            GL.PixelStore((PixelStoreParameter)0x0CF2, 0);
            foreach (int tex in createdTextures)
            {
                if (tex != 0) GL.DeleteTexture(tex);
            }
            if (sentinelTex != 0) GL.DeleteTexture(sentinelTex);
            backend.GetField("AllowSoftwareRendererForTest", HiddenStatic)!.SetValue(null, false);
            ackRecreated.Invoke(null, null);
            OptimumConfig.GuiGpuRenderEnabled = origGpuEnabled;
            OptimumConfig.GuiRenderBackend = origBackend;
        }
    }

    [GlContextFact]
    public void SmallStrokedTextPath_UsesFastSmallTexture_MatchesGaneshPixels_AndHonorsPerFrameResetCheck()
    {
        const BindingFlags HiddenStatic = BindingFlags.NonPublic | BindingFlags.Static;
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string libPath = PatchReader.FindRepositoryFile($"build/VintagestoryLib/bin/{configuration}/net10.0/VintagestoryLib.dll");
        Assembly lib = Assembly.LoadFrom(libPath);
        Type backend = lib.GetType("Vintagestory.Client.NoObf.OptimumGuiGpuProbeBackend", throwOnError: true)!;
        MethodInfo tryRunOnce = backend.GetMethod("TryRunOnce")!;
        MethodInfo uploadSmall = backend.GetMethod("TryCreateFastSmallTexture")!;
        MethodInfo uploadCandidate = backend.GetMethod("TryCreateCandidateTexture")!;
        MethodInfo uploadRgba = backend.GetMethod("TryUploadRgbaTexture")!;
        MethodInfo advanceFrame = backend.GetMethod("AdvanceRenderFrame")!;
        MethodInfo simulateReset = backend.GetMethod("SimulateContextResetForTest", HiddenStatic)!;
        MethodInfo ackRecreated = backend.GetMethod("AcknowledgeContextRecreated")!;
        MethodInfo resetDiag = backend.GetMethod("ResetRenderingDiagnostics")!;

        static ImageSurface CreateOutlinedLabel(string label)
        {
            var surface = ImageSurface.CreateForRecordedGui(Format.Argb32, 96, 32);
            using (var ctx = new Context(surface))
            {
                ctx.SelectFontFace("Sans", FontSlant.Normal, FontWeight.Bold);
                ctx.SetFontSize(16);
                ctx.MoveTo(4, 22);
                ctx.TextPath(label);
                ctx.LineWidth = 2.0;
                ctx.SetSourceRGBA(0, 0, 0, 0.5);
                ctx.StrokePreserve();
                ctx.SetSourceRGBA(1, 1, 1, 1);
                ctx.Fill();
            }
            return surface;
        }

        GLFWProvider.CheckForMainThread = false;
        bool origGpuEnabled = OptimumConfig.GuiGpuRenderEnabled;
        string origBackend = OptimumConfig.GuiRenderBackend;
        FieldInfo revokedField = typeof(OptimumConfig).GetField("guiGpuCertificationRevoked", HiddenStatic)!;
        FieldInfo probePassedField = typeof(OptimumConfig).GetField("guiGpuBackendProbePassed", HiddenStatic)!;
        int origRevoked = (int)revokedField.GetValue(null)!;
        int origProbePassed = (int)probePassedField.GetValue(null)!;
        using var window = new NativeWindow(new NativeWindowSettings
        {
            StartVisible = false,
            APIVersion = new Version(3, 3),
            Profile = ContextProfile.Core,
            Flags = ContextFlags.ForwardCompatible,
            ClientSize = new OpenTK.Mathematics.Vector2i(128, 64),
        });
        window.MakeCurrent();
        while (GL.GetError() != OpenTK.Graphics.OpenGL.ErrorCode.NoError) { }

        int fastTex = 0;
        int ganeshTex = 0;
        try
        {
            ackRecreated.Invoke(null, null);
            resetDiag.Invoke(null, null);
            backend.GetField("attempted", HiddenStatic)!.SetValue(null, 0);
            backend.GetField("AllowSoftwareRendererForTest", HiddenStatic)!.SetValue(null, true);
            OptimumConfig.GuiGpuRenderEnabled = true;
            OptimumConfig.GuiRenderBackend = OptimumConfig.GuiRenderBackendSkiaGpu;

            int threadId = Environment.CurrentManagedThreadId;
            _ = tryRunOnce.Invoke(null, [threadId]);
            Assert.True(OptimumConfig.EffectiveGuiGpuRender);

            // Advance frame once so ContextWasResetFast caches the clean check across multiple fast uploads in the same frame.
            advanceFrame.Invoke(null, null);

            using (var fastSurface = CreateOutlinedLabel("12:34"))
            {
                Assert.True(fastSurface.IsPlainVectorRecording());
                object?[] fastArgs = [fastSurface, true, threadId, 0, 0];
                Assert.True((bool)uploadSmall.Invoke(null, fastArgs)!);
                fastTex = (int)fastArgs[3]!;
                Assert.True(fastTex > 0);
            }

            using (var ganeshSurface = CreateOutlinedLabel("12:34"))
            {
                object?[] ganeshArgs = [ganeshSurface, true, threadId, 0, null, 0];
                Assert.True((bool)uploadCandidate.Invoke(null, ganeshArgs)!);
                ganeshTex = (int)ganeshArgs[3]!;
                Assert.True(ganeshTex > 0);
            }

            byte[] fastPixels = new byte[96 * 32 * 4];
            byte[] ganeshPixels = new byte[96 * 32 * 4];
            GL.BindTexture(TextureTarget.Texture2D, fastTex);
            GL.GetTexImage(TextureTarget.Texture2D, 0, PixelFormat.Rgba, PixelType.UnsignedByte, fastPixels);
            GL.BindTexture(TextureTarget.Texture2D, ganeshTex);
            GL.GetTexImage(TextureTarget.Texture2D, 0, PixelFormat.Rgba, PixelType.UnsignedByte, ganeshPixels);

            int nonEmptyPixels = 0;
            for (int i = 0; i < fastPixels.Length; i += 4)
            {
                if (fastPixels[i + 3] > 0) nonEmptyPixels++;
                Assert.InRange(Math.Abs(fastPixels[i] - ganeshPixels[i]), 0, 1);
                Assert.InRange(Math.Abs(fastPixels[i + 1] - ganeshPixels[i + 1]), 0, 1);
                Assert.InRange(Math.Abs(fastPixels[i + 2] - ganeshPixels[i + 2]), 0, 1);
                Assert.InRange(Math.Abs(fastPixels[i + 3] - ganeshPixels[i + 3]), 0, 1);
            }
            Assert.True(nonEmptyPixels > 20, $"Expected visible outlined text pixels, found {nonEmptyPixels}.");

            // In-place TexSubImage2D reuse on the same handle updates pixels cleanly.
            using (var updatedSurface = CreateOutlinedLabel("88:88"))
            {
                object?[] reuseArgs = [updatedSurface, true, threadId, 0, fastTex];
                Assert.True((bool)uploadSmall.Invoke(null, reuseArgs)!);
                Assert.Equal(fastTex, (int)reuseArgs[3]!);
            }

            // Advancing to the next render frame must re-query GL reset status and fail closed immediately on a reset.
            byte[] rgba = new byte[4 * 4 * 4];
            advanceFrame.Invoke(null, null);
            simulateReset.Invoke(null, [0x8253, 0]);
            object?[] resetArgs = [rgba, 4, 4, true, threadId, 0, null];
            Assert.False((bool)uploadRgba.Invoke(null, resetArgs)!);
            Assert.StartsWith("context-reset:", (string?)resetArgs[6] ?? string.Empty, StringComparison.Ordinal);
        }
        finally
        {
            if (fastTex != 0) GL.DeleteTexture(fastTex);
            if (ganeshTex != 0) GL.DeleteTexture(ganeshTex);
            backend.GetField("AllowSoftwareRendererForTest", HiddenStatic)!.SetValue(null, false);
            backend.GetField("attempted", HiddenStatic)!.SetValue(null, 0);
            ackRecreated.Invoke(null, null);
            revokedField.SetValue(null, origRevoked);
            probePassedField.SetValue(null, origProbePassed);
            OptimumConfig.GuiGpuRenderEnabled = origGpuEnabled;
            OptimumConfig.GuiRenderBackend = origBackend;
        }
    }
}
