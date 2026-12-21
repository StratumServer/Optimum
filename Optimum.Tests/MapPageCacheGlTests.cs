using System;
using System.IO;
using OpenTK.Graphics.OpenGL;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Vintagestory.API.Config;
using Vintagestory.GameContent;
using Xunit;

namespace Optimum.Tests;

[Collection("OptimumConfig")]
public sealed class MapPageCacheGlTests
{
    [GlContextFact]
    public void UploadInstanceBuffer_ReusesCapacityAndGrowsWithoutDataLoss()
    {
        GLFWProvider.CheckForMainThread = false;
        using var window = new NativeWindow(new NativeWindowSettings
        {
            Title = "optimum-map-vbo-test",
            ClientSize = new OpenTK.Mathematics.Vector2i(64, 64),
            StartVisible = false,
            API = ContextAPI.OpenGL,
            APIVersion = new Version(3, 3),
            Profile = ContextProfile.Core,
            Flags = ContextFlags.Offscreen,
        });

        int vbo = GL.GenBuffer();
        try
        {
            float[] data = new float[128 * 5];
            int capacityBytes = data.Length * sizeof(float);
            GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
            GL.BufferData(BufferTarget.ArrayBuffer, capacityBytes, IntPtr.Zero, BufferUsageHint.DynamicDraw);
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);

            for (int i = 0; i < 4 * 5; i++) data[i] = i + 1.5f;
            int firstBytes = 4 * 5 * sizeof(float);
            OptimumMapPageRenderer.UploadInstanceBuffer(vbo, data, firstBytes, ref capacityBytes);

            Assert.Equal(128 * 5 * sizeof(float), capacityBytes);
            GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
            GL.GetBufferParameter(BufferTarget.ArrayBuffer, BufferParameterName.BufferSize, out int sizeAfterFirst);
            Assert.Equal(capacityBytes, sizeAfterFirst);
            float[] readback = new float[4 * 5];
            GL.GetBufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, firstBytes, readback);
            for (int i = 0; i < readback.Length; i++) Assert.Equal(data[i], readback[i]);
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);

            // Overflow growth: double array length and upload 140 instances.
            Array.Resize(ref data, 256 * 5);
            for (int i = 0; i < 140 * 5; i++) data[i] = i * 0.5f + 10.0f;
            int growBytes = 140 * 5 * sizeof(float);
            OptimumMapPageRenderer.UploadInstanceBuffer(vbo, data, growBytes, ref capacityBytes);

            Assert.Equal(256 * 5 * sizeof(float), capacityBytes);
            GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
            GL.GetBufferParameter(BufferTarget.ArrayBuffer, BufferParameterName.BufferSize, out int sizeAfterGrow);
            Assert.Equal(capacityBytes, sizeAfterGrow);
            float[] growReadback = new float[140 * 5];
            GL.GetBufferSubData(BufferTarget.ArrayBuffer, IntPtr.Zero, growBytes, growReadback);
            for (int i = 0; i < growReadback.Length; i++) Assert.Equal(data[i], growReadback[i]);
            GL.BindBuffer(BufferTarget.ArrayBuffer, 0);

            Assert.Equal(OpenTK.Graphics.OpenGL.ErrorCode.NoError, GL.GetError());
        }
        finally
        {
            if (vbo != 0) GL.DeleteBuffer(vbo);
        }
    }

    [GlContextFact]
    public void FlushPendingGpuEvictions_DropsInvalidatedLayerWithoutStaleData()
    {
        GLFWProvider.CheckForMainThread = false;
        using var window = new NativeWindow(new NativeWindowSettings
        {
            Title = "optimum-map-evict-test",
            ClientSize = new OpenTK.Mathematics.Vector2i(64, 64),
            StartVisible = false,
            API = ContextAPI.OpenGL,
            APIVersion = new Version(3, 3),
            Profile = ContextProfile.Core,
            Flags = ContextFlags.Offscreen,
        });

        bool origEnabled = OptimumConfig.MapPageCacheEnabled;
        OptimumConfig.MapPageCacheEnabled = true;
        string tempDir = Path.Combine(Path.GetTempPath(), "optimum-map-gl-evict-" + Guid.NewGuid().ToString("N"));
        try
        {
            using var texArray = new OptimumMapTextureArray(8);
            using var cache = new OptimumMapPageCache(tempDir);
            long pageKey = OptimumMapPageCache.PackPageCoord(0, 0);
            int[] chunk = new int[32 * 32];
            Array.Fill(chunk, unchecked((int)0xFF2288EE));

            cache.WriteChunk(0, 0, chunk);
            Assert.Equal(1, cache.FlushDirtyPagesToGpu(texArray, 16));
            Assert.True(texArray.HasPage(pageKey));

            // Simulate chunk dirty while map is closed, then reopen.
            cache.InvalidateChunk(0, 0);
            Assert.Equal(1, cache.FlushPendingGpuEvictions(texArray));
            Assert.False(texArray.HasPage(pageKey));
            Assert.Equal(0, cache.FlushPendingGpuEvictions(texArray));

            // Regenerated chunk re-uploads cleanly.
            Array.Fill(chunk, unchecked((int)0xFF33AA44));
            cache.WriteChunk(0, 0, chunk);
            Assert.Equal(1, cache.FlushDirtyPagesToGpu(texArray, 16));
            Assert.True(texArray.HasPage(pageKey));
            Assert.Equal(OpenTK.Graphics.OpenGL.ErrorCode.NoError, GL.GetError());
        }
        finally
        {
            OptimumConfig.MapPageCacheEnabled = origEnabled;
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }

    [GlContextFact]
    public void MapTextureArray_UsesBc7StorageAndMatchesDecompressedPixels()
    {
        GLFWProvider.CheckForMainThread = false;
        using var window = new NativeWindow(new NativeWindowSettings
        {
            Title = "optimum-map-bc7-test",
            ClientSize = new OpenTK.Mathematics.Vector2i(64, 64),
            StartVisible = false,
            API = ContextAPI.OpenGL,
            APIVersion = new Version(3, 3),
            Profile = ContextProfile.Core,
            Flags = ContextFlags.Offscreen,
        });

        bool origBc7 = OptimumConfig.MapPageCacheBc7;
        bool origSupported = OptimumConfig.MapPageCacheBc7Supported;
        try
        {
            OptimumConfig.MapPageCacheBc7 = true;
            bool detected = OptimumBc7Support.DetectSupport();
            Assert.True(detected, "Expected GL_ARB_texture_compression_bptc + texture storage in GL test context.");

            // Check exact 8 MiB compressed storage on the default 128-layer array (vs 32 MiB RGBA8).
            using (var defaultArray = new OptimumMapTextureArray(128))
            {
                Assert.True(defaultArray.IsBc7Compressed);
                Assert.Equal(8L * 1024 * 1024, defaultArray.EstimatedVramBytes);
                GL.BindTexture(TextureTarget.Texture2DArray, defaultArray.TextureId);
                GL.GetTexLevelParameter(TextureTarget.Texture2DArray, 0, GetTextureParameter.TextureCompressed, out int isCompressed);
                GL.GetTexLevelParameter(TextureTarget.Texture2DArray, 0, GetTextureParameter.TextureInternalFormat, out int internalFmt);
                GL.GetTexLevelParameter(TextureTarget.Texture2DArray, 0, GetTextureParameter.TextureCompressedImageSize, out int compressedBytes);
                GL.BindTexture(TextureTarget.Texture2DArray, 0);
                Assert.Equal(1, isCompressed);
                Assert.Equal(36492, internalFmt); // GL_COMPRESSED_RGBA_BPTC_UNORM
                Assert.Equal(8 * 1024 * 1024, compressedBytes);
            }

            // Upload full 256x256 page + 32x32 chunk sub-region on a 1-layer array and verify hardware decode.
            using var array = new OptimumMapTextureArray(1);
            Assert.True(array.IsBc7Compressed);
            int[] page = new int[256 * 256];
            for (int y = 0; y < 256; y++)
            {
                for (int x = 0; x < 256; x++)
                {
                    if (x < 32 && y < 32)
                        page[y * 256 + x] = unchecked((int)0xFFFFFFFF); // exact white/opaque
                    else if (x < 64 && y < 32)
                        page[y * 256 + x] = 0; // exact black/transparent
                    else if (y < 64)
                        page[y * 256 + x] = x | (128 << 8) | ((255 - x) << 16) | (255 << 24); // anti-correlated ramp
                    else
                        page[y * 256 + x] = x | (y << 8) | (128 << 16) | (255 << 24);
                }
            }
            long key = OptimumMapPageCache.PackPageCoord(0, 0);
            int layer = array.UploadPage(key, page);
            Assert.Equal(0, layer);

            int[] patchChunk = new int[32 * 32];
            Array.Fill(patchChunk, 40 | (180 << 8) | (220 << 16) | (255 << 24));
            Assert.True(array.UploadChunk(key, 2, 0, patchChunk)); // x=[64..95], y=[0..31]

            byte[] readback = new byte[256 * 256 * 4];
            GL.BindTexture(TextureTarget.Texture2DArray, array.TextureId);
            GL.GetTexImage(TextureTarget.Texture2DArray, 0, PixelFormat.Rgba, PixelType.UnsignedByte, readback);
            GL.BindTexture(TextureTarget.Texture2DArray, 0);

            // Pure white/opaque must decode to exact 255 in every channel.
            int whiteOff = (8 * 256 + 8) * 4;
            Assert.Equal(255, readback[whiteOff + 0]);
            Assert.Equal(255, readback[whiteOff + 1]);
            Assert.Equal(255, readback[whiteOff + 2]);
            Assert.Equal(255, readback[whiteOff + 3]);

            // Pure black/transparent must decode to exact 0 in every channel.
            int blackOff = (8 * 256 + 40) * 4;
            Assert.Equal(0, readback[blackOff + 0]);
            Assert.Equal(0, readback[blackOff + 1]);
            Assert.Equal(0, readback[blackOff + 2]);
            Assert.Equal(0, readback[blackOff + 3]);

            // 32x32 sub-region update must reflect the new color accurately.
            int subOff = (16 * 256 + 80) * 4;
            Assert.InRange(Math.Abs(readback[subOff + 0] - 40), 0, 2);
            Assert.InRange(Math.Abs(readback[subOff + 1] - 180), 0, 2);
            Assert.InRange(Math.Abs(readback[subOff + 2] - 220), 0, 2);
            Assert.InRange(Math.Abs(readback[subOff + 3] - 255), 0, 2);

            // Anti-correlated ramp (R=x, G=128, B=255-x, A=255) must not collapse to solid blocks.
            int antiMaxErr = 0;
            for (int y = 32; y < 64; y += 7)
            {
                for (int x = 0; x < 256; x += 3)
                {
                    int off = (y * 256 + x) * 4;
                    antiMaxErr = Math.Max(antiMaxErr, Math.Abs(readback[off + 0] - x));
                    antiMaxErr = Math.Max(antiMaxErr, Math.Abs(readback[off + 1] - 128));
                    antiMaxErr = Math.Max(antiMaxErr, Math.Abs(readback[off + 2] - (255 - x)));
                    antiMaxErr = Math.Max(antiMaxErr, Math.Abs(readback[off + 3] - 255));
                }
            }
            Assert.True(antiMaxErr <= 6, $"BC7 anti-correlated ramp max channel error was {antiMaxErr} (expected <= 6).");

            // Gradient accuracy check.
            int maxErr = 0;
            for (int y = 64; y < 256; y += 5)
            {
                for (int x = 0; x < 256; x += 5)
                {
                    int off = (y * 256 + x) * 4;
                    maxErr = Math.Max(maxErr, Math.Abs(readback[off + 0] - x));
                    maxErr = Math.Max(maxErr, Math.Abs(readback[off + 1] - y));
                    maxErr = Math.Max(maxErr, Math.Abs(readback[off + 2] - 128));
                    maxErr = Math.Max(maxErr, Math.Abs(readback[off + 3] - 255));
                }
            }
            Assert.True(maxErr <= 6, $"BC7 gradient max channel error was {maxErr} (expected <= 6).");
            Assert.Equal(OpenTK.Graphics.OpenGL.ErrorCode.NoError, GL.GetError());
        }
        finally
        {
            OptimumConfig.MapPageCacheBc7 = origBc7;
            OptimumConfig.MapPageCacheBc7Supported = origSupported;
        }
    }

    [GlContextFact]
    public void MapTextureArray_MidSessionBc7DisableAndUploadBatch_StayValid()
    {
        GLFWProvider.CheckForMainThread = false;
        using var window = new NativeWindow(new NativeWindowSettings
        {
            Title = "optimum-map-bc7-batch-test",
            ClientSize = new OpenTK.Mathematics.Vector2i(64, 64),
            StartVisible = false,
            API = ContextAPI.OpenGL,
            APIVersion = new Version(3, 3),
            Profile = ContextProfile.Core,
            Flags = ContextFlags.Offscreen,
        });

        bool origBc7 = OptimumConfig.MapPageCacheBc7;
        bool origSupported = OptimumConfig.MapPageCacheBc7Supported;
        try
        {
            OptimumConfig.MapPageCacheBc7 = true;
            Assert.True(OptimumBc7Support.DetectSupport(), "Expected GL_ARB_texture_compression_bptc + texture storage in GL test context.");

            using var array = new OptimumMapTextureArray(2);
            Assert.True(array.IsBc7Compressed);

            // Disabling BC7 mid-session must keep using compressed uploads on an immutable BC7 array.
            OptimumConfig.MapPageCacheBc7 = false;
            int[] page = new int[256 * 256];
            Array.Fill(page, 20 | (60 << 8) | (180 << 16) | (255 << 24));
            int[] chunk = new int[32 * 32];
            Array.Fill(chunk, 220 | (80 << 8) | (30 << 16) | (255 << 24));
            long key = OptimumMapPageCache.PackPageCoord(1, 2);

            array.BeginUploadBatch();
            try
            {
                Assert.Equal(0, array.UploadPage(key, page));
                GL.GetInteger(GetPName.TextureBinding2DArray, out int boundAfterPage);
                Assert.Equal(array.TextureId, boundAfterPage);

                Assert.True(array.UploadChunk(key, 1, 1, chunk));
                GL.GetInteger(GetPName.TextureBinding2DArray, out int boundAfterChunk);
                Assert.Equal(array.TextureId, boundAfterChunk);
            }
            finally
            {
                array.EndUploadBatch();
            }

            GL.GetInteger(GetPName.TextureBinding2DArray, out int boundAfterEnd);
            Assert.Equal(0, boundAfterEnd);

            byte[] readback = new byte[256 * 256 * 2 * 4];
            GL.BindTexture(TextureTarget.Texture2DArray, array.TextureId);
            GL.GetTexImage(TextureTarget.Texture2DArray, 0, PixelFormat.Rgba, PixelType.UnsignedByte, readback);
            GL.BindTexture(TextureTarget.Texture2DArray, 0);

            int chunkOff = (48 * 256 + 48) * 4;
            Assert.InRange(Math.Abs(readback[chunkOff + 0] - 220), 0, 2);
            Assert.InRange(Math.Abs(readback[chunkOff + 1] - 80), 0, 2);
            Assert.InRange(Math.Abs(readback[chunkOff + 2] - 30), 0, 2);
            Assert.InRange(Math.Abs(readback[chunkOff + 3] - 255), 0, 2);
            Assert.Equal(OpenTK.Graphics.OpenGL.ErrorCode.NoError, GL.GetError());
        }
        finally
        {
            OptimumConfig.MapPageCacheBc7 = origBc7;
            OptimumConfig.MapPageCacheBc7Supported = origSupported;
        }
    }

    [GlContextFact]
    public void MapTextureArray_FallsBackToRgba8WhenBc7Disabled()
    {
        GLFWProvider.CheckForMainThread = false;
        using var window = new NativeWindow(new NativeWindowSettings
        {
            Title = "optimum-map-rgba8-fallback-test",
            ClientSize = new OpenTK.Mathematics.Vector2i(64, 64),
            StartVisible = false,
            API = ContextAPI.OpenGL,
            APIVersion = new Version(3, 3),
            Profile = ContextProfile.Core,
            Flags = ContextFlags.Offscreen,
        });

        bool origBc7 = OptimumConfig.MapPageCacheBc7;
        bool origSupported = OptimumConfig.MapPageCacheBc7Supported;
        try
        {
            OptimumConfig.MapPageCacheBc7 = false;
            OptimumConfig.MapPageCacheBc7Supported = true;
            using var array = new OptimumMapTextureArray(8);
            Assert.False(array.IsBc7Compressed);
            Assert.Equal(8L * 256 * 256 * 4, array.EstimatedVramBytes);

            GL.BindTexture(TextureTarget.Texture2DArray, array.TextureId);
            GL.GetTexLevelParameter(TextureTarget.Texture2DArray, 0, GetTextureParameter.TextureInternalFormat, out int internalFmt);
            GL.BindTexture(TextureTarget.Texture2DArray, 0);
            Assert.Equal((int)PixelInternalFormat.Rgba8, internalFmt);
            Assert.Equal(OpenTK.Graphics.OpenGL.ErrorCode.NoError, GL.GetError());
        }
        finally
        {
            OptimumConfig.MapPageCacheBc7 = origBc7;
            OptimumConfig.MapPageCacheBc7Supported = origSupported;
        }
    }

    [GlContextFact]
    public void FlushDirtyPagesToGpu_CapsBc7FullPagesPerTickAndPreservesQueue()
    {
        GLFWProvider.CheckForMainThread = false;
        using var window = new NativeWindow(new NativeWindowSettings
        {
            Title = "optimum-map-bc7-cap-test",
            ClientSize = new OpenTK.Mathematics.Vector2i(64, 64),
            StartVisible = false,
            API = ContextAPI.OpenGL,
            APIVersion = new Version(3, 3),
            Profile = ContextProfile.Core,
            Flags = ContextFlags.Offscreen,
        });

        bool origEnabled = OptimumConfig.MapPageCacheEnabled;
        bool origBc7 = OptimumConfig.MapPageCacheBc7;
        bool origSupported = OptimumConfig.MapPageCacheBc7Supported;
        string tempDir = Path.Combine(Path.GetTempPath(), "optimum-map-bc7-cap-" + Guid.NewGuid().ToString("N"));
        try
        {
            OptimumConfig.MapPageCacheEnabled = true;
            OptimumConfig.MapPageCacheBc7 = true;
            Assert.True(OptimumBc7Support.DetectSupport(), "Expected GL_ARB_texture_compression_bptc + texture storage in GL test context.");

            using var cache = new OptimumMapPageCache(tempDir);
            using var array = new OptimumMapTextureArray(8);
            Assert.True(array.IsBc7Compressed);

            int[] chunk = new int[32 * 32];
            Array.Fill(chunk, 90 | (150 << 8) | (210 << 16) | (255 << 24));
            for (int p = 0; p < 6; p++)
            {
                cache.WriteChunk(p * 8, 0, chunk);
            }

            Assert.Equal(OptimumMapPageCache.MaxBc7FullPagesPerTick, cache.FlushDirtyPagesToGpu(array, 16));
            Assert.Equal(OptimumMapPageCache.MaxBc7FullPagesPerTick, array.UsedLayers);
            Assert.Equal(2, cache.FlushDirtyPagesToGpu(array, 16));
            Assert.Equal(6, array.UsedLayers);
            Assert.Equal(0, cache.FlushDirtyPagesToGpu(array, 16));
            Assert.Equal(OpenTK.Graphics.OpenGL.ErrorCode.NoError, GL.GetError());
        }
        finally
        {
            OptimumConfig.MapPageCacheEnabled = origEnabled;
            OptimumConfig.MapPageCacheBc7 = origBc7;
            OptimumConfig.MapPageCacheBc7Supported = origSupported;
            if (Directory.Exists(tempDir))
            {
                try { Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }
    }
}
