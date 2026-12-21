using System;
using System.Buffers.Binary;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace Vintagestory.GameContent;

/// <summary>
/// BC7 (BPTC) texture compression for map pages. Checks GPU capability on the
/// render thread and provides encode/upload paths when supported. Falls back to
/// uncompressed RGBA8 upload when BPTC or immutable 3D texture storage is absent.
///
/// BC7 cuts VRAM by 4x (256x256 RGBA8 = 256KB per page; BC7 = 64KB) and
/// proportionally reduces upload bandwidth.
///
/// Encoding currently runs synchronously on the render thread during upload flush;
/// uploads use GL.CompressedTexSubImage3D instead of GL.TexSubImage3D.
/// </summary>
public static class OptimumBc7Support
{
    private const int GL_COMPRESSED_RGBA_BPTC_UNORM = 36492;
    private const int GL_TEXTURE_2D_ARRAY = 35866;
    private const int GL_NUM_EXTENSIONS = 33309;
    private const int GL_MAJOR_VERSION = 33307;
    private const int GL_MINOR_VERSION = 33308;

    /// <summary>
    /// Optional override for unit tests to simulate BC7 + texture storage support without a GL context.
    /// </summary>
    public static Func<bool>? ExtensionSupportProvider;

    /// <summary>
    /// Detect GL_ARB_texture_compression_bptc and immutable 3D texture storage support.
    /// Call on the render thread after GL context creation.
    /// </summary>
    public static bool DetectSupport()
    {
        bool supported = false;
        try
        {
            if (ExtensionSupportProvider != null)
            {
                supported = ExtensionSupportProvider();
            }
            else
            {
                int major = GL.GetInteger((GetPName)GL_MAJOR_VERSION);
                int minor = GL.GetInteger((GetPName)GL_MINOR_VERSION);
                // Both ARB_texture_storage and ARB_texture_compression_bptc are core in OpenGL 4.2+.
                bool isGl42Plus = major > 4 || (major == 4 && minor >= 2);
                bool hasTexStorage = isGl42Plus;
                bool hasBptc = isGl42Plus;
                if (!(hasBptc && hasTexStorage))
                {
                    int extCount = GL.GetInteger((GetPName)GL_NUM_EXTENSIONS);
                    for (int i = 0; i < extCount; i++)
                    {
                        string ext = GL.GetString((StringNameIndexed)7939, i);
                        if (ext == "GL_ARB_texture_compression_bptc")
                        {
                            hasBptc = true;
                        }
                        else if (ext == "GL_ARB_texture_storage")
                        {
                            hasTexStorage = true;
                        }
                        if (hasBptc && hasTexStorage)
                        {
                            break;
                        }
                    }
                }
                supported = hasBptc && hasTexStorage;
            }
        }
        catch
        {
            supported = false;
        }

        OptimumConfig.MapPageCacheBc7Supported = supported;
        return supported;
    }

    public static int GetCompressedSize(int width, int height)
    {
        if (width <= 0 || height <= 0 || (width & 3) != 0 || (height & 3) != 0)
        {
            return -1;
        }
        long bytes = (long)(width / 4) * (height / 4) * 16L;
        if (bytes <= 0 || bytes > int.MaxValue)
        {
            return -1;
        }
        return (int)bytes;
    }

    /// <summary>
    /// Encode RGBA8 pixels to BC7 compressed block data.
    /// Returns null if BC7 is disabled, unsupported, or dimensions are invalid.
    /// </summary>
    public static byte[]? Encode(int[] rgbaPixels, int width, int height)
    {
        if (!OptimumConfig.MapPageCacheBc7 || !OptimumConfig.MapPageCacheBc7Supported)
            return null;

        int compressedSize = GetCompressedSize(width, height);
        if (compressedSize <= 0 || rgbaPixels == null || (long)width * height != rgbaPixels.Length)
            return null;

        byte[] compressed = new byte[compressedSize];
        return EncodeCore(rgbaPixels, width, height, compressed) == compressedSize ? compressed : null;
    }

    /// <summary>
    /// Zero-allocation BC7 encode into a caller-owned buffer. Returns encoded byte count, or 0 on invalid input.
    /// </summary>
    public static int Encode(int[] rgbaPixels, int width, int height, byte[] destination)
    {
        if (!OptimumConfig.MapPageCacheBc7 || !OptimumConfig.MapPageCacheBc7Supported)
            return 0;

        return EncodeCore(rgbaPixels, width, height, destination);
    }

    internal static int EncodeCore(int[] rgbaPixels, int width, int height, byte[] destination)
    {
        int compressedSize = GetCompressedSize(width, height);
        if (compressedSize <= 0 || rgbaPixels == null || (long)width * height != rgbaPixels.Length)
            return 0;
        if (destination == null || destination.Length < compressedSize)
            return 0;

        int blocksX = width / 4;
        int blocksY = height / 4;
        Span<int> blockPixels = stackalloc int[16];
        Span<float> cr = stackalloc float[16];
        Span<float> cg = stackalloc float[16];
        Span<float> cb = stackalloc float[16];
        Span<float> ca = stackalloc float[16];
        Span<float> projs = stackalloc float[16];
        Span<byte> indices = stackalloc byte[16];
        int outputOffset = 0;

        for (int by = 0; by < blocksY; by++)
        {
            int blockRowBase = by * 4 * width;
            for (int bx = 0; bx < blocksX; bx++)
            {
                EncodeBlockMode6(rgbaPixels, blockRowBase + bx * 4, width, blockPixels, cr, cg, cb, ca, projs, indices, destination, outputOffset);
                outputOffset += 16;
            }
        }

        return compressedSize;
    }

    /// <summary>
    /// Upload BC7-compressed data to a specific layer of a texture array.
    /// Call from the render thread.
    /// </summary>
    public static void UploadCompressedLayer(int textureId, int layer, byte[] compressedData, int width, int height)
    {
        int expectedSize = GetCompressedSize(width, height);
        if (compressedData == null || expectedSize <= 0 || compressedData.Length < expectedSize) return;
        UploadCompressedSubRegion(textureId, layer, 0, 0, width, height, compressedData, expectedSize, bindTexture: true);
    }

    /// <summary>
    /// Upload a BC7-compressed page or 4x4-aligned chunk sub-region to a texture array layer.
    /// </summary>
    public static void UploadCompressedSubRegion(
        int textureId,
        int layer,
        int xOffset,
        int yOffset,
        int width,
        int height,
        byte[] compressedData,
        int dataLength,
        bool bindTexture)
    {
        if (xOffset < 0 || yOffset < 0 || (xOffset & 3) != 0 || (yOffset & 3) != 0) return;
        int expectedSize = GetCompressedSize(width, height);
        if (expectedSize <= 0 || dataLength != expectedSize) return;
        if (compressedData == null || compressedData.Length < dataLength) return;
        if (bindTexture)
        {
            GL.BindTexture((TextureTarget)GL_TEXTURE_2D_ARRAY, textureId);
        }
        unsafe
        {
            fixed (byte* ptr = compressedData)
            {
                GL.CompressedTexSubImage3D(
                    (TextureTarget)GL_TEXTURE_2D_ARRAY,
                    0,
                    xOffset,
                    yOffset,
                    layer,
                    width,
                    height,
                    1,
                    (InternalFormat)GL_COMPRESSED_RGBA_BPTC_UNORM,
                    dataLength,
                    (IntPtr)ptr
                );
            }
        }
        if (bindTexture)
        {
            GL.BindTexture((TextureTarget)GL_TEXTURE_2D_ARRAY, 0);
        }
    }

    /// <summary>
    /// Encode a 4x4 block using BC7 Mode 6 (1 subset, 7-bit RGBA endpoints,
    /// 1 p-bit per endpoint, 4-bit indices per texel; 128 bits = 16 bytes total).
    ///
    /// Uses a solid-block fast path and a single-step signed L1-PCA axis seeded
    /// from the farthest centered texel (zero Sqrt, zero 4x4 covariance matrix) so
    /// anti-correlated channels stay separated at low main-thread CPU cost.
    /// </summary>
    private static void PickEndpointWithPBit(
        int r, int g, int b, int a,
        out int qr, out int qg, out int qb, out int qa, out int pBit)
    {
        int q0r = Math.Clamp((r + 1) >> 1, 0, 127);
        int q0g = Math.Clamp((g + 1) >> 1, 0, 127);
        int q0b = Math.Clamp((b + 1) >> 1, 0, 127);
        int q0a = Math.Clamp((a + 1) >> 1, 0, 127);
        int d0r = (q0r << 1) - r;
        int d0g = (q0g << 1) - g;
        int d0b = (q0b << 1) - b;
        int d0a = (q0a << 1) - a;
        int err0 = d0r * d0r + d0g * d0g + d0b * d0b + d0a * d0a;

        int q1r = Math.Clamp(r >> 1, 0, 127);
        int q1g = Math.Clamp(g >> 1, 0, 127);
        int q1b = Math.Clamp(b >> 1, 0, 127);
        int q1a = Math.Clamp(a >> 1, 0, 127);
        int d1r = ((q1r << 1) | 1) - r;
        int d1g = ((q1g << 1) | 1) - g;
        int d1b = ((q1b << 1) | 1) - b;
        int d1a = ((q1a << 1) | 1) - a;
        int err1 = d1r * d1r + d1g * d1g + d1b * d1b + d1a * d1a;

        if (err1 < err0)
        {
            qr = q1r; qg = q1g; qb = q1b; qa = q1a; pBit = 1;
        }
        else
        {
            qr = q0r; qg = q0g; qb = q0b; qa = q0a; pBit = 0;
        }
    }

    private static void EncodeBlockMode6(
        int[] rgbaPixels,
        int blockStart,
        int stride,
        Span<int> blockPixels,
        Span<float> cr,
        Span<float> cg,
        Span<float> cb,
        Span<float> ca,
        Span<float> projs,
        Span<byte> indices,
        byte[] output,
        int outputOffset)
    {
        int first = rgbaPixels[blockStart];
        int diff = 0;
        int sumR = 0, sumG = 0, sumB = 0, sumA = 0;
        int idx = 0;
        for (int row = 0; row < 4; row++)
        {
            int rowStart = blockStart + row * stride;
            for (int col = 0; col < 4; col++)
            {
                int pixel = rgbaPixels[rowStart + col];
                blockPixels[idx++] = pixel;
                diff |= pixel ^ first;
                sumR += pixel & 0xFF;
                sumG += (pixel >> 8) & 0xFF;
                sumB += (pixel >> 16) & 0xFF;
                sumA += (pixel >> 24) & 0xFF;
            }
        }

        if (diff == 0)
        {
            PickEndpointWithPBit(
                first & 0xFF, (first >> 8) & 0xFF, (first >> 16) & 0xFF, (first >> 24) & 0xFF,
                out int qr, out int qg, out int qb, out int qa, out int pBit);
            ulong solidLo = 0x40UL
                          | ((ulong)(uint)qr << 7)
                          | ((ulong)(uint)qr << 14)
                          | ((ulong)(uint)qg << 21)
                          | ((ulong)(uint)qg << 28)
                          | ((ulong)(uint)qb << 35)
                          | ((ulong)(uint)qb << 42)
                          | ((ulong)(uint)qa << 49)
                          | ((ulong)(uint)qa << 56)
                          | ((ulong)(uint)pBit << 63);
            ulong solidHi = (ulong)(uint)pBit;
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(outputOffset, 8), solidLo);
            BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(outputOffset + 8, 8), solidHi);
            return;
        }

        float meanR = sumR * (1f / 16f);
        float meanG = sumG * (1f / 16f);
        float meanB = sumB * (1f / 16f);
        float meanA = sumA * (1f / 16f);

        float maxDistSq = -1f;
        int seedIdx = 0;
        for (int i = 0; i < 16; i++)
        {
            int pixel = blockPixels[i];
            float dr = (pixel & 0xFF) - meanR;
            float dg = ((pixel >> 8) & 0xFF) - meanG;
            float db = ((pixel >> 16) & 0xFF) - meanB;
            float da = ((pixel >> 24) & 0xFF) - meanA;
            cr[i] = dr;
            cg[i] = dg;
            cb[i] = db;
            ca[i] = da;

            float distSq = dr * dr + dg * dg + db * db + da * da;
            if (distSq > maxDistSq)
            {
                maxDistSq = distSq;
                seedIdx = i;
            }
        }

        // Single-step signed L1-PCA axis seeded from the farthest centered pixel (no Sqrt, no 4x4 matrix).
        float sx = cr[seedIdx];
        float sy = cg[seedIdx];
        float sz = cb[seedIdx];
        float sw = ca[seedIdx];
        float ax = 0f, ay = 0f, az = 0f, aw = 0f;
        for (int i = 0; i < 16; i++)
        {
            float dr = cr[i], dg = cg[i], db = cb[i], da = ca[i];
            float dot = dr * sx + dg * sy + db * sz + da * sw;
            if (dot >= 0f)
            {
                ax += dr; ay += dg; az += db; aw += da;
            }
            else
            {
                ax -= dr; ay -= dg; az -= db; aw -= da;
            }
        }
        if (ax * ax + ay * ay + az * az + aw * aw < 1e-6f)
        {
            ax = sx; ay = sy; az = sz; aw = sw;
        }

        float minProj = float.MaxValue;
        float maxProj = float.MinValue;
        int minIdx = 0;
        int maxIdx = 0;
        for (int i = 0; i < 16; i++)
        {
            float proj = cr[i] * ax + cg[i] * ay + cb[i] * az + ca[i] * aw;
            projs[i] = proj;
            if (proj < minProj) { minProj = proj; minIdx = i; }
            if (proj > maxProj) { maxProj = proj; maxIdx = i; }
        }

        int minPixel = blockPixels[minIdx];
        int maxPixel = blockPixels[maxIdx];

        // Choose optimal 7-bit endpoints + shared Mode 6 p-bit per endpoint so 0 and 255 decode accurately.
        PickEndpointWithPBit(
            minPixel & 0xFF, (minPixel >> 8) & 0xFF, (minPixel >> 16) & 0xFF, (minPixel >> 24) & 0xFF,
            out int q0r, out int q0g, out int q0b, out int q0a, out int p0);
        PickEndpointWithPBit(
            maxPixel & 0xFF, (maxPixel >> 8) & 0xFF, (maxPixel >> 16) & 0xFF, (maxPixel >> 24) & 0xFF,
            out int q1r, out int q1g, out int q1b, out int q1a, out int p1);

        // Assign 4-bit indices from cached projections along the signed L1-PCA axis.
        float projRange = maxProj - minProj;
        if (projRange < 0.001f)
        {
            indices.Clear();
        }
        else
        {
            float scale = 15f / projRange;
            for (int i = 0; i < 16; i++)
            {
                indices[i] = (byte)Math.Clamp((int)((projs[i] - minProj) * scale + 0.5f), 0, 15);
            }
        }

        // BC7 anchor constraint: index[0]'s MSB is implicitly 0 (only 3 bits stored).
        // If index[0] > 7, swap endpoints (including p-bits) and invert all indices so
        // the anchor projects to the low end of the interpolation range.
        if (indices[0] > 7)
        {
            (q0r, q1r) = (q1r, q0r);
            (q0g, q1g) = (q1g, q0g);
            (q0b, q1b) = (q1b, q0b);
            (q0a, q1a) = (q1a, q0a);
            (p0, p1) = (p1, p0);

            for (int i = 0; i < 16; i++)
            {
                indices[i] = (byte)(15 - indices[i]);
            }
        }

        // Pack Mode 6 block directly into two 64-bit little-endian words (128 bits total).
        // Bits 0..6: mode 6 (0x40), 7..62: 8x7-bit endpoints, 63: p0, 64: p1,
        // 65..67: 3-bit anchor index[0], 68..127: 15x4-bit indices[1..15].
        ulong lo = 0x40UL
                 | ((ulong)(uint)q0r << 7)
                 | ((ulong)(uint)q1r << 14)
                 | ((ulong)(uint)q0g << 21)
                 | ((ulong)(uint)q1g << 28)
                 | ((ulong)(uint)q0b << 35)
                 | ((ulong)(uint)q1b << 42)
                 | ((ulong)(uint)q0a << 49)
                 | ((ulong)(uint)q1a << 56)
                 | ((ulong)(uint)p0 << 63);

        ulong hi = (ulong)(uint)p1
                 | ((ulong)(uint)(indices[0] & 0x7) << 1);
        for (int i = 1; i < 16; i++)
        {
            hi |= (ulong)(uint)indices[i] << (4 + (i - 1) * 4);
        }

        BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(outputOffset, 8), lo);
        BinaryPrimitives.WriteUInt64LittleEndian(output.AsSpan(outputOffset + 8, 8), hi);
    }
}
