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
}
