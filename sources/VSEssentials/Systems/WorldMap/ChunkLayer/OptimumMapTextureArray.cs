using System;
using System.Collections.Generic;
using OpenTK.Graphics.OpenGL;
using Vintagestory.API.Client;
using Vintagestory.API.Config;

namespace Vintagestory.GameContent;

/// <summary>
/// Manages a GL_TEXTURE_2D_ARRAY for map page rendering. Each layer holds
/// one 256x256 page (8x8 chunks). A free-list tracks available layers and
/// LRU eviction reclaims layers when the array fills.
///
/// Created lazily when the map first opens; kept alive across map close/reopen
/// toggles and destroyed on Dispose/OnShutDown. The texture lives on the render
/// thread; all methods must call from the main/render thread.
/// </summary>
public sealed class OptimumMapTextureArray : IDisposable
{
    public const int PageSize = OptimumMapPageCache.PagePixelSize; // 256
    public const int GL_MAX_ARRAY_TEXTURE_LAYERS = 35071; // 0x88FF
    private const int GL_TEXTURE_2D_ARRAY = 35866;
    private const int GL_COMPRESSED_RGBA_BPTC_UNORM = 36492;
    private const int GL_RGBA8 = 32856;
    private const int GL_RGBA = 6408;
    private const int GL_UNSIGNED_BYTE = 5121;
    private const int GL_NEAREST = 9728;
    private const int GL_LINEAR = 9729;
    private const int GL_CLAMP_TO_EDGE = 33071;
    private const int GL_TEXTURE_MIN_FILTER = 10241;
    private const int GL_TEXTURE_MAG_FILTER = 10240;
    private const int GL_TEXTURE_WRAP_S = 10242;
    private const int GL_TEXTURE_WRAP_T = 10243;

    public static Func<int>? MaxSupportedLayersProvider;

    /// <summary>
    /// Query the maximum number of layers supported for GL_TEXTURE_2D_ARRAY.
    /// Returns 0 if texture arrays or GL context are unavailable.
    /// </summary>
    public static int GetMaxSupportedLayers()
    {
        try
        {
            if (MaxSupportedLayersProvider != null)
            {
                return MaxSupportedLayersProvider();
            }

            GL.GetInteger((GetPName)GL_MAX_ARRAY_TEXTURE_LAYERS, out int maxLayers);
            return maxLayers;
        }
        catch
        {
            return 0;
        }
    }

    /// <summary>
    /// Checks if the OpenGL implementation supports texture arrays with at least requiredLayers.
    /// </summary>
    public static bool IsSupported(int requiredLayers)
    {
        if (requiredLayers <= 0) return false;
        return GetMaxSupportedLayers() >= requiredLayers;
    }

    public int TextureId { get; private set; }
    public int MaxLayers { get; }
    public bool IsBc7Compressed { get; private set; }
    public long EstimatedVramBytes { get; private set; }
    public string? Bc7FallbackReason { get; private set; }

    private readonly Stack<int> _freeList;
    private readonly Dictionary<long, int> _pageToLayer; // packed page coord -> layer index
    private readonly LinkedList<long> _lruOrder; // front = most recently used
    private readonly Dictionary<long, LinkedListNode<long>> _lruNodes;
    private byte[]? _bc7Scratch;
    private bool _disposed;
    private bool inUploadBatch;

    public OptimumMapTextureArray(int maxLayers)
    {
        MaxLayers = maxLayers;
        _freeList = new Stack<int>(maxLayers);
        _pageToLayer = new Dictionary<long, int>(maxLayers);
        _lruOrder = new LinkedList<long>();
        _lruNodes = new Dictionary<long, LinkedListNode<long>>(maxLayers);

        // Initialize free list (all layers available)
        for (int i = maxLayers - 1; i >= 0; i--)
        {
            _freeList.Push(i);
        }

        // Create the GL texture array (prefer immutable BC7 storage when enabled and supported).
        bool tryBc7 = OptimumConfig.MapPageCacheBc7 && OptimumConfig.MapPageCacheBc7Supported;
        try
        {
            bool allocatedBc7 = false;
            if (tryBc7)
            {
                TextureId = GL.GenTexture();
                GL.BindTexture((TextureTarget)GL_TEXTURE_2D_ARRAY, TextureId);
                for (int e = 0; e < 16 && GL.GetError() != ErrorCode.NoError; e++) { }
                try
                {
                    GL.TexStorage3D(
                        TextureTarget3d.Texture2DArray,
                        1,
                        (SizedInternalFormat)GL_COMPRESSED_RGBA_BPTC_UNORM,
                        PageSize,
                        PageSize,
                        maxLayers);
                    ErrorCode err = GL.GetError();
                    if (err == ErrorCode.NoError)
                    {
                        allocatedBc7 = true;
                    }
                    else
                    {
                        Bc7FallbackReason = $"TexStorage3D GL error: {err}";
                        for (int e = 0; e < 16 && GL.GetError() != ErrorCode.NoError; e++) { }
                    }
                }
                catch (Exception ex)
                {
                    Bc7FallbackReason = $"{ex.GetType().Name}: {ex.Message}";
                    for (int e = 0; e < 16 && GL.GetError() != ErrorCode.NoError; e++) { }
                    allocatedBc7 = false;
                }

                if (!allocatedBc7)
                {
                    OptimumConfig.MapPageCacheBc7Supported = false;
                    GL.BindTexture((TextureTarget)GL_TEXTURE_2D_ARRAY, 0);
                    GL.DeleteTexture(TextureId);
                    TextureId = 0;
                }
            }

            if (allocatedBc7)
            {
                IsBc7Compressed = true;
                EstimatedVramBytes = (long)maxLayers * OptimumBc7Support.GetCompressedSize(PageSize, PageSize);
                _bc7Scratch = new byte[OptimumBc7Support.GetCompressedSize(PageSize, PageSize)];
            }
            else
            {
                TextureId = GL.GenTexture();
                GL.BindTexture((TextureTarget)GL_TEXTURE_2D_ARRAY, TextureId);
                GL.TexImage3D(
                    (TextureTarget)GL_TEXTURE_2D_ARRAY,
                    0,
                    (PixelInternalFormat)GL_RGBA8,
                    PageSize,
                    PageSize,
                    maxLayers,
                    0,
                    (PixelFormat)GL_RGBA,
                    (PixelType)GL_UNSIGNED_BYTE,
                    IntPtr.Zero
                );
                IsBc7Compressed = false;
                EstimatedVramBytes = (long)maxLayers * PageSize * PageSize * 4L;
            }

            GL.TexParameter((TextureTarget)GL_TEXTURE_2D_ARRAY, (TextureParameterName)GL_TEXTURE_MIN_FILTER, GL_LINEAR);
            GL.TexParameter((TextureTarget)GL_TEXTURE_2D_ARRAY, (TextureParameterName)GL_TEXTURE_MAG_FILTER, GL_NEAREST);
            GL.TexParameter((TextureTarget)GL_TEXTURE_2D_ARRAY, (TextureParameterName)GL_TEXTURE_WRAP_S, GL_CLAMP_TO_EDGE);
            GL.TexParameter((TextureTarget)GL_TEXTURE_2D_ARRAY, (TextureParameterName)GL_TEXTURE_WRAP_T, GL_CLAMP_TO_EDGE);
            GL.BindTexture((TextureTarget)GL_TEXTURE_2D_ARRAY, 0);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    /// <summary>
    /// Bind the texture array once before submitting multiple uploads in a tick.
    /// Pair with <see cref="EndUploadBatch"/> in a try/finally block.
    /// </summary>
    public void BeginUploadBatch()
    {
        if (_disposed || inUploadBatch) return;
        inUploadBatch = true;
        GL.BindTexture((TextureTarget)GL_TEXTURE_2D_ARRAY, TextureId);
    }

    /// <summary>
    /// Unbind the texture array after a batch of uploads completes.
    /// </summary>
    public void EndUploadBatch()
    {
        if (!inUploadBatch) return;
        inUploadBatch = false;
        GL.BindTexture((TextureTarget)GL_TEXTURE_2D_ARRAY, 0);
    }

    /// <summary>
    /// Upload a single 32x32 chunk sub-region into an already-resident page layer.
    /// Returns false if the page does not currently have a resident layer (caller
    /// must initialize the layer via <see cref="UploadPage"/> first).
    /// </summary>
    public bool UploadChunk(long pageKey, int localX, int localZ, int[] chunkPixels)
    {
        const int chunkPixelSize = GlobalConstants.ChunkSize;
        if (_disposed) return false;
        if (chunkPixels == null || chunkPixels.Length != chunkPixelSize * chunkPixelSize) return false;
        if ((uint)localX >= OptimumMapPageCache.PageLen || (uint)localZ >= OptimumMapPageCache.PageLen) return false;
        if (!_pageToLayer.TryGetValue(pageKey, out int existingLayer)) return false;

        TouchLru(pageKey);
        UploadSubRegionToLayer(
            existingLayer,
            localX * chunkPixelSize,
            localZ * chunkPixelSize,
            chunkPixelSize,
            chunkPixelSize,
            chunkPixels);
        return true;
    }

    /// <summary>
    /// Upload a page's pixels into a layer. Returns the layer index assigned.
    /// If no free layers remain, evicts the least recently used page.
    /// </summary>
    public int UploadPage(long pageKey, int[] pixels)
    {
        if (_disposed) return -1;
        if (pixels == null || pixels.Length != PageSize * PageSize) return -1;

        // Check if this page already has a layer
        if (_pageToLayer.TryGetValue(pageKey, out int existingLayer))
        {
            TouchLru(pageKey);
            UploadToLayer(existingLayer, pixels);
            return existingLayer;
        }

        int layer;
        if (_freeList.Count > 0)
        {
            layer = _freeList.Pop();
        }
        else
        {
            // Evict the least recently used (back of list)
            long evictKey = _lruOrder.Last!.Value;
            layer = _pageToLayer[evictKey];
            RemoveFromTracking(evictKey);
        }

        _pageToLayer[pageKey] = layer;
        AddToLru(pageKey);
        UploadToLayer(layer, pixels);
        return layer;
    }

    /// <summary>
    /// Get the layer index for a page. Returns -1 if not loaded.
    /// </summary>
    public int GetLayer(long pageKey)
    {
        if (_pageToLayer.TryGetValue(pageKey, out int layer))
        {
            TouchLru(pageKey);
            return layer;
        }
        return -1;
    }

    /// <summary>
    /// Check if a page is loaded in the texture array.
    /// </summary>
    public bool HasPage(long pageKey) => _pageToLayer.ContainsKey(pageKey);

    /// <summary>
    /// Remove a page from the texture array (e.g. on invalidation).
    /// </summary>
    public void RemovePage(long pageKey)
    {
        if (!_pageToLayer.TryGetValue(pageKey, out int layer)) return;
        RemoveFromTracking(pageKey);
        _freeList.Push(layer);
    }

    /// <summary>
    /// Number of layers currently in use.
    /// </summary>
    public int UsedLayers => _pageToLayer.Count;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (TextureId != 0)
        {
            GL.DeleteTexture(TextureId);
            TextureId = 0;
        }

        _pageToLayer.Clear();
        _freeList.Clear();
        _lruOrder.Clear();
        _lruNodes.Clear();
        _bc7Scratch = null;
    }

    private void UploadToLayer(int layer, int[] pixels)
    {
        UploadSubRegionToLayer(layer, 0, 0, PageSize, PageSize, pixels);
    }

    private void UploadSubRegionToLayer(int layer, int xOffset, int yOffset, int width, int height, int[] pixels)
    {
        if (IsBc7Compressed)
        {
            if ((xOffset & 3) != 0 || (yOffset & 3) != 0) return;
            int requiredBytes = OptimumBc7Support.GetCompressedSize(width, height);
            if (requiredBytes <= 0) return;
            if (_bc7Scratch == null || _bc7Scratch.Length < requiredBytes)
            {
                _bc7Scratch = new byte[requiredBytes];
            }
            int encodedBytes = OptimumBc7Support.EncodeCore(pixels, width, height, _bc7Scratch);
            if (encodedBytes > 0)
            {
                OptimumBc7Support.UploadCompressedSubRegion(
                    TextureId,
                    layer,
                    xOffset,
                    yOffset,
                    width,
                    height,
                    _bc7Scratch,
                    encodedBytes,
                    bindTexture: !inUploadBatch);
            }
            return;
        }

        if (!inUploadBatch)
        {
            GL.BindTexture((TextureTarget)GL_TEXTURE_2D_ARRAY, TextureId);
        }

        GL.TexSubImage3D(
            (TextureTarget)GL_TEXTURE_2D_ARRAY,
            0,        // mip level
            xOffset, yOffset,
            layer,    // z offset = layer index
            width,
            height,
            1,        // depth = 1 layer
            (PixelFormat)GL_RGBA,
            (PixelType)GL_UNSIGNED_BYTE,
            pixels
        );

        if (!inUploadBatch)
        {
            GL.BindTexture((TextureTarget)GL_TEXTURE_2D_ARRAY, 0);
        }
    }

    private void AddToLru(long key)
    {
        var node = _lruOrder.AddFirst(key);
        _lruNodes[key] = node;
    }

    private void TouchLru(long key)
    {
        if (_lruNodes.TryGetValue(key, out var node) && node != _lruOrder.First)
        {
            _lruOrder.Remove(node);
            _lruOrder.AddFirst(node);
        }
    }

    private void RemoveFromTracking(long key)
    {
        _pageToLayer.Remove(key);
        if (_lruNodes.TryGetValue(key, out var node))
        {
            _lruOrder.Remove(node);
            _lruNodes.Remove(key);
        }
    }
}
