using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using Vintagestory.API.Config;

namespace Vintagestory.API.Client;

/// <summary>
/// Issue #73 / #612: Per-worker pool for the CustomMeshDataPart&lt;T&gt; buffers
/// allocated when chunk tesselation finalizes meshes via
/// ChunkTesselator.populateTesselatedChunkPart -> OptimumCloneChunkMesh.
///
/// Ownership and multi-worker safety:
/// - Each tessellation worker owns a private WorkerSlotPool via [ThreadStatic],
///   eliminating cross-worker locks on Rent/Clone.
/// - TesselatedChunkPart.AddModelAndStoreLocation calls Reclaim on the main
///   render thread. Pooled arrays track their originating WorkerSlotPool via a
///   ConditionalWeakTable so Reclaim enqueues returns ONLY into the originating
///   worker's bounded MPSC queue (never mutating another thread's free lists).
/// - Return queues are drained solely by the owning worker on Rent or TestDrain.
/// - InterleaveSizes and InterleaveOffsets avoid allocating new int[] arrays when
///   a recycled part already carries matching metadata.
/// - The source parts are the tesselator's working buffers, which only grow, so
///   a part is never cloned at its buffer size: rented buffers are sized from the
///   copied Count (rounded up to a power of two) and picked best fit (issue #819).
/// </summary>
public static class OptimumMeshPartPool
{
    private const int MaxPerTypePerWorker = 128;
    private const int MinPooledCapacity = 64;

    private static readonly Lock RegistryLock = new();
    private static readonly List<WorkerSlotPool> AllSlots = new();
    private static readonly ConditionalWeakTable<Array, WorkerSlotPool> ArrayOrigins = new();

    [ThreadStatic]
    private static WorkerSlotPool? t_slot;

    private sealed class WorkerSlotPool
    {
        private long _pad0, _pad1, _pad2, _pad3, _pad4, _pad5, _pad6, _pad7;
        public readonly Thread Owner = Thread.CurrentThread;
        public readonly List<CustomMeshDataPartInt> FreeInt = new(32);
        public readonly List<CustomMeshDataPartShort> FreeShort = new(32);
        public readonly List<CustomMeshDataPartFloat> FreeFloat = new(32);
        public readonly List<CustomMeshDataPartByte> FreeByte = new(32);

        public readonly ConcurrentQueue<CustomMeshDataPartInt> ReclaimInt = new();
        public readonly ConcurrentQueue<CustomMeshDataPartShort> ReclaimShort = new();
        public readonly ConcurrentQueue<CustomMeshDataPartFloat> ReclaimFloat = new();
        public readonly ConcurrentQueue<CustomMeshDataPartByte> ReclaimByte = new();

        private int _reclaimIntCount;
        private int _reclaimShortCount;
        private int _reclaimFloatCount;
        private int _reclaimByteCount;

        public WorkerSlotPool()
        {
            _ = _pad0 + _pad1 + _pad2 + _pad3 + _pad4 + _pad5 + _pad6 + _pad7;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void DrainReturns()
        {
            while (ReclaimInt.TryDequeue(out var p))
            {
                Interlocked.Decrement(ref _reclaimIntCount);
                if (FreeInt.Count < MaxPerTypePerWorker) FreeInt.Add(p);
            }
            while (ReclaimShort.TryDequeue(out var p))
            {
                Interlocked.Decrement(ref _reclaimShortCount);
                if (FreeShort.Count < MaxPerTypePerWorker) FreeShort.Add(p);
            }
            while (ReclaimFloat.TryDequeue(out var p))
            {
                Interlocked.Decrement(ref _reclaimFloatCount);
                if (FreeFloat.Count < MaxPerTypePerWorker) FreeFloat.Add(p);
            }
            while (ReclaimByte.TryDequeue(out var p))
            {
                Interlocked.Decrement(ref _reclaimByteCount);
                if (FreeByte.Count < MaxPerTypePerWorker) FreeByte.Add(p);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnqueueInt(CustomMeshDataPartInt part)
        {
            if (FreeInt.Count + _reclaimIntCount >= MaxPerTypePerWorker) return;
            if (Interlocked.Increment(ref _reclaimIntCount) <= MaxPerTypePerWorker)
            {
                ReclaimInt.Enqueue(part);
            }
            else
            {
                Interlocked.Decrement(ref _reclaimIntCount);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnqueueShort(CustomMeshDataPartShort part)
        {
            if (FreeShort.Count + _reclaimShortCount >= MaxPerTypePerWorker) return;
            if (Interlocked.Increment(ref _reclaimShortCount) <= MaxPerTypePerWorker)
            {
                ReclaimShort.Enqueue(part);
            }
            else
            {
                Interlocked.Decrement(ref _reclaimShortCount);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnqueueFloat(CustomMeshDataPartFloat part)
        {
            if (FreeFloat.Count + _reclaimFloatCount >= MaxPerTypePerWorker) return;
            if (Interlocked.Increment(ref _reclaimFloatCount) <= MaxPerTypePerWorker)
            {
                ReclaimFloat.Enqueue(part);
            }
            else
            {
                Interlocked.Decrement(ref _reclaimFloatCount);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void EnqueueByte(CustomMeshDataPartByte part)
        {
            if (FreeByte.Count + _reclaimByteCount >= MaxPerTypePerWorker) return;
            if (Interlocked.Increment(ref _reclaimByteCount) <= MaxPerTypePerWorker)
            {
                ReclaimByte.Enqueue(part);
            }
            else
            {
                Interlocked.Decrement(ref _reclaimByteCount);
            }
        }

        public void ClearAll()
        {
            while (ReclaimInt.TryDequeue(out _)) Interlocked.Decrement(ref _reclaimIntCount);
            while (ReclaimShort.TryDequeue(out _)) Interlocked.Decrement(ref _reclaimShortCount);
            while (ReclaimFloat.TryDequeue(out _)) Interlocked.Decrement(ref _reclaimFloatCount);
            while (ReclaimByte.TryDequeue(out _)) Interlocked.Decrement(ref _reclaimByteCount);
            FreeInt.Clear();
            FreeShort.Clear();
            FreeFloat.Clear();
            FreeByte.Clear();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static WorkerSlotPool GetCurrentSlot()
    {
        WorkerSlotPool? slot = t_slot;
        if (slot != null) return slot;
        lock (RegistryLock)
        {
            slot = t_slot;
            if (slot != null) return slot;
            // Tessellation threads end with their world session; drop their slots
            // so the buffers they pooled do not outlive the session.
            AllSlots.RemoveAll(static registered => !registered.Owner.IsAlive);
            slot = new WorkerSlotPool();
            t_slot = slot;
            AllSlots.Add(slot);
            return slot;
        }
    }

    /// <summary>
    /// Clears all per-worker pooled buffers and return queues. Intended for
    /// tests and session teardown.
    /// </summary>
    public static void Clear()
    {
        lock (RegistryLock)
        {
            for (int i = 0; i < AllSlots.Count; i++)
            {
                AllSlots[i].ClearAll();
            }
        }
        ArrayOrigins.Clear();
    }

    /// <summary>
    /// Clones a chunk mesh using the calling worker's MeshData.Recycler and
    /// CustomMeshDataPart pool, preserving exact field parity with
    /// MeshData.CloneUsingRecycler(). Returns null only for a null source.
    /// </summary>
    public static MeshData? CloneChunkMesh(MeshData? src)
    {
        if (src == null) return null;

        WorkerSlotPool slot = GetCurrentSlot();
        slot.DrainReturns();

        // Same predicate as MeshData.CloneUsingRecycler(): meshes it would not
        // recycle keep the vanilla clone for everything except the custom parts.
        int recyclableSizeInBytes = src.VerticesCount * MeshData.BaseSizeInBytes;
        if (recyclableSizeInBytes < MeshDataRecycler.MinimumSizeForRecycling ||
            src.Uv == null || src.Rgba == null || src.Flags == null ||
            src.VerticesPerFace != 4 ||
            src.IndicesPerFace != 6)
        {
            return CloneKeepingCustomPartsPooled(slot, src);
        }

        int requiredSize = Math.Max(src.VerticesCount, ((src.IndicesCount + 5) / 6) * 4);
        if (requiredSize > src.VerticesCount * 1.05f || requiredSize * 6 / 4 > src.IndicesCount * 1.2f)
        {
            return CloneKeepingCustomPartsPooled(slot, src);
        }

        MeshData dst = MeshData.Recycler.GetOrCreateMesh(requiredSize);

        dst.SetVerticesCount(src.VerticesCount);
        dst.SetIndicesCount(src.IndicesCount);
        Array.Copy(src.xyz, dst.xyz, src.XyzCount);
        Array.Copy(src.Uv, dst.Uv, src.UvCount);
        Array.Copy(src.Rgba, dst.Rgba, src.RgbaCount);
        Array.Copy(src.Flags, dst.Flags, src.FlagsCount);
        Array.Copy(src.Indices, dst.Indices, src.IndicesCount);

        if (src.Normals != null)
        {
            dst.Normals = CopyIntArray(src.Normals, src.NormalsCount);
            dst.NormalsCount = src.NormalsCount;
        }
        if (src.XyzFaces != null)
        {
            dst.XyzFaces = CopyByteArray(src.XyzFaces, src.XyzFacesCount);
            dst.XyzFacesCount = src.XyzFacesCount;
        }
        if (src.TextureIndices != null)
        {
            dst.TextureIndices = CopyByteArray(src.TextureIndices, src.TextureIndicesCount);
            dst.TextureIndicesCount = src.TextureIndicesCount;
            dst.TextureIds = src.TextureIds != null ? (int[])src.TextureIds.Clone() : Array.Empty<int>();
        }
        if (src.ClimateColorMapIds != null)
        {
            dst.ClimateColorMapIds = CopyByteArray(src.ClimateColorMapIds, src.ColorMapIdsCount);
            dst.ColorMapIdsCount = src.ColorMapIdsCount;
        }
        if (src.SeasonColorMapIds != null)
        {
            dst.SeasonColorMapIds = CopyByteArray(src.SeasonColorMapIds, src.ColorMapIdsCount);
            dst.ColorMapIdsCount = src.ColorMapIdsCount;
        }
        if (src.RenderPassesAndExtraBits != null)
        {
            dst.RenderPassesAndExtraBits = CopyShortArray(src.RenderPassesAndExtraBits, src.RenderPassCount);
            dst.RenderPassCount = src.RenderPassCount;
        }

        RentCustomParts(slot, src.CustomFloats, src.CustomShorts, src.CustomBytes, src.CustomInts, dst);
        return dst;
    }

    /// <summary>
    /// Vanilla CustomMeshDataPart.Clone() copies the whole Values buffer, and a
    /// chunk mesh's buffer is the tesselator's grow-only working buffer: a mesh
    /// of a few dozen vertices would copy a buffer sized for the largest mesh
    /// seen so far, often on the Large Object Heap. The custom parts are detached
    /// while vanilla clones the rest, then copied at their Count through the pool.
    /// The source is the calling worker's own tesselation buffer, so detaching
    /// it briefly is not visible to other threads.
    /// </summary>
    private static MeshData CloneKeepingCustomPartsPooled(WorkerSlotPool slot, MeshData src)
    {
        CustomMeshDataPartFloat? floats = src.CustomFloats;
        CustomMeshDataPartShort? shorts = src.CustomShorts;
        CustomMeshDataPartByte? bytes = src.CustomBytes;
        CustomMeshDataPartInt? ints = src.CustomInts;
        MeshData dst;
        src.CustomFloats = null;
        src.CustomShorts = null;
        src.CustomBytes = null;
        src.CustomInts = null;
        try
        {
            dst = src.CloneUsingRecycler();
        }
        finally
        {
            src.CustomFloats = floats;
            src.CustomShorts = shorts;
            src.CustomBytes = bytes;
            src.CustomInts = ints;
        }
        RentCustomParts(slot, floats, shorts, bytes, ints, dst);
        return dst;
    }

    private static void RentCustomParts(WorkerSlotPool slot, CustomMeshDataPartFloat? floats, CustomMeshDataPartShort? shorts, CustomMeshDataPartByte? bytes, CustomMeshDataPartInt? ints, MeshData dst)
    {
        if (floats != null) dst.CustomFloats = RentFloat(slot, floats);
        if (shorts != null) dst.CustomShorts = RentShort(slot, shorts);
        if (bytes != null) dst.CustomBytes = RentByte(slot, bytes);
        if (ints != null) dst.CustomInts = RentInt(slot, ints);
    }

    /// <summary>
    /// Detaches and returns CustomMeshDataPart buffers from an uploaded chunk mesh
    /// to the originating worker's bounded MPSC queue before MeshData.Dispose().
    /// </summary>
    public static void Reclaim(MeshData? mesh)
    {
        if (mesh == null) return;

        if (mesh.CustomInts != null)
        {
            var p = mesh.CustomInts;
            mesh.CustomInts = null;
            if (IsPoolablePart(p))
            {
                EnqueueToOrigin(p, p.Values, static (slot, part) => slot.EnqueueInt(part));
            }
        }
        if (mesh.CustomShorts != null)
        {
            var p = mesh.CustomShorts;
            mesh.CustomShorts = null;
            if (IsPoolablePart(p))
            {
                EnqueueToOrigin(p, p.Values, static (slot, part) => slot.EnqueueShort(part));
            }
        }
        if (mesh.CustomFloats != null)
        {
            var p = mesh.CustomFloats;
            mesh.CustomFloats = null;
            if (IsPoolablePart(p))
            {
                EnqueueToOrigin(p, p.Values, static (slot, part) => slot.EnqueueFloat(part));
            }
        }
        if (mesh.CustomBytes != null)
        {
            var p = mesh.CustomBytes;
            mesh.CustomBytes = null;
            if (IsPoolablePart(p))
            {
                EnqueueToOrigin(p, p.Values, static (slot, part) => slot.EnqueueByte(part));
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void EnqueueToOrigin<TPart>(TPart part, Array? values, Action<WorkerSlotPool, TPart> enqueue)
    {
        if (values != null && ArrayOrigins.TryGetValue(values, out WorkerSlotPool? origin))
        {
            enqueue(origin, part);
            return;
        }
        enqueue(GetCurrentSlot(), part);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool IsPoolablePart<T>(CustomMeshDataPart<T> part)
    {
        return part.Values != null && part.AllocationSize == part.Count;
    }

    private static CustomMeshDataPartInt RentInt(WorkerSlotPool slot, CustomMeshDataPartInt src)
    {
        // Counter convention: hit = full path (allocation), skip = fast path (reuse).
        if (src.AllocationSize != src.Count)
        {
            OptimumDiagnostics.MeshPartPool.Hit();
            return src.Clone();
        }
        CustomMeshDataPartInt? part = TakeBestFit<CustomMeshDataPartInt, int>(slot.FreeInt, src.Count);
        if (part != null)
        {
            OptimumDiagnostics.MeshPartPool.Skip();
        }
        else
        {
            OptimumDiagnostics.MeshPartPool.Hit();
            part = new CustomMeshDataPartInt(PooledCapacity(src.Count));
        }
        CopyIntInto(src, part);
        ArrayOrigins.AddOrUpdate(part.Values, slot);
        return part;
    }

    private static CustomMeshDataPartShort RentShort(WorkerSlotPool slot, CustomMeshDataPartShort src)
    {
        // Counter convention: hit = full path (allocation), skip = fast path (reuse).
        if (src.AllocationSize != src.Count)
        {
            OptimumDiagnostics.MeshPartPool.Hit();
            return src.Clone();
        }
        CustomMeshDataPartShort? part = TakeBestFit<CustomMeshDataPartShort, short>(slot.FreeShort, src.Count);
        if (part != null)
        {
            OptimumDiagnostics.MeshPartPool.Skip();
        }
        else
        {
            OptimumDiagnostics.MeshPartPool.Hit();
            part = new CustomMeshDataPartShort(PooledCapacity(src.Count));
        }
        CopyShortInto(src, part);
        ArrayOrigins.AddOrUpdate(part.Values, slot);
        return part;
    }

    private static CustomMeshDataPartFloat RentFloat(WorkerSlotPool slot, CustomMeshDataPartFloat src)
    {
        // Counter convention: hit = full path (allocation), skip = fast path (reuse).
        if (src.AllocationSize != src.Count)
        {
            OptimumDiagnostics.MeshPartPool.Hit();
            return src.Clone();
        }
        CustomMeshDataPartFloat? part = TakeBestFit<CustomMeshDataPartFloat, float>(slot.FreeFloat, src.Count);
        if (part != null)
        {
            OptimumDiagnostics.MeshPartPool.Skip();
        }
        else
        {
            OptimumDiagnostics.MeshPartPool.Hit();
            part = new CustomMeshDataPartFloat(PooledCapacity(src.Count));
        }
        CopyFloatInto(src, part);
        ArrayOrigins.AddOrUpdate(part.Values, slot);
        return part;
    }

    private static CustomMeshDataPartByte RentByte(WorkerSlotPool slot, CustomMeshDataPartByte src)
    {
        // Counter convention: hit = full path (allocation), skip = fast path (reuse).
        if (src.AllocationSize != src.Count)
        {
            OptimumDiagnostics.MeshPartPool.Hit();
            return src.Clone();
        }
        CustomMeshDataPartByte? part = TakeBestFit<CustomMeshDataPartByte, byte>(slot.FreeByte, src.Count);
        if (part != null)
        {
            OptimumDiagnostics.MeshPartPool.Skip();
        }
        else
        {
            OptimumDiagnostics.MeshPartPool.Hit();
            part = new CustomMeshDataPartByte(PooledCapacity(src.Count));
        }
        CopyByteInto(src, part);
        ArrayOrigins.AddOrUpdate(part.Values, slot);
        return part;
    }

    /// <summary>
    /// Removes and returns the smallest free part whose buffer holds
    /// <paramref name="needed"/> elements, so small requests do not consume the
    /// large buffers a later large mesh needs.
    /// </summary>
    private static TPart? TakeBestFit<TPart, T>(List<TPart> list, int needed) where TPart : CustomMeshDataPart<T>
    {
        int best = -1;
        int bestLength = int.MaxValue;
        int ideal = PooledCapacity(needed);
        for (int i = list.Count - 1; i >= 0; i--)
        {
            T[]? values = list[i].Values;
            if (values == null) continue;
            int length = values.Length;
            if (length >= needed && length < bestLength)
            {
                best = i;
                bestLength = length;
                if (length <= ideal) break;
            }
        }
        if (best < 0) return null;
        TPart part = list[best];
        int last = list.Count - 1;
        list[best] = list[last];
        list.RemoveAt(last);
        return part;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int PooledCapacity(int count)
    {
        if (count <= MinPooledCapacity) return MinPooledCapacity;
        return count > Array.MaxLength / 2 ? count : (int)BitOperations.RoundUpToPowerOf2((uint)count);
    }

    private static void CopyIntInto(CustomMeshDataPartInt src, CustomMeshDataPartInt dst)
    {
        CopyCommonMetadata(src, dst);
        dst.Conversion = src.Conversion;
        if (src.Count > 0 && src.Values != null)
        {
            Array.Copy(src.Values, 0, dst.Values, 0, src.Count);
        }
    }

    private static void CopyShortInto(CustomMeshDataPartShort src, CustomMeshDataPartShort dst)
    {
        CopyCommonMetadata(src, dst);
        dst.Conversion = src.Conversion;
        if (src.Count > 0 && src.Values != null)
        {
            Array.Copy(src.Values, 0, dst.Values, 0, src.Count);
        }
    }

    private static void CopyFloatInto(CustomMeshDataPartFloat src, CustomMeshDataPartFloat dst)
    {
        CopyCommonMetadata(src, dst);
        if (src.Count > 0 && src.Values != null)
        {
            Array.Copy(src.Values, 0, dst.Values, 0, src.Count);
        }
    }

    private static void CopyByteInto(CustomMeshDataPartByte src, CustomMeshDataPartByte dst)
    {
        CopyCommonMetadata(src, dst);
        dst.Conversion = src.Conversion;
        if (src.Count > 0 && src.Values != null)
        {
            Array.Copy(src.Values, 0, dst.Values, 0, src.Count);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void CopyCommonMetadata<T>(CustomMeshDataPart<T> src, CustomMeshDataPart<T> dst)
    {
        dst.Count = src.Count;
        dst.InterleaveStride = src.InterleaveStride;
        dst.Instanced = src.Instanced;
        dst.StaticDraw = src.StaticDraw;
        dst.BaseOffset = src.BaseOffset;
        dst.InterleaveSizes = CloneIntArrayIfChanged(dst.InterleaveSizes, src.InterleaveSizes);
        dst.InterleaveOffsets = CloneIntArrayIfChanged(dst.InterleaveOffsets, src.InterleaveOffsets);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int[]? CloneIntArrayIfChanged(int[]? dst, int[]? src)
    {
        if (src == null) return null;
        if (dst != null && dst.Length == src.Length)
        {
            if (src.AsSpan().SequenceEqual(dst.AsSpan())) return dst;
            Array.Copy(src, dst, src.Length);
            return dst;
        }
        return (int[])src.Clone();
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int[] CopyIntArray(int[] src, int count)
    {
        if (count <= 0) return Array.Empty<int>();
        var copy = new int[count];
        Array.Copy(src, 0, copy, 0, count);
        return copy;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static short[] CopyShortArray(short[] src, int count)
    {
        if (count <= 0) return Array.Empty<short>();
        var copy = new short[count];
        Array.Copy(src, 0, copy, 0, count);
        return copy;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte[] CopyByteArray(byte[] src, int count)
    {
        if (count <= 0) return Array.Empty<byte>();
        var copy = new byte[count];
        Array.Copy(src, 0, copy, 0, count);
        return copy;
    }

    // ---- Test seams (preserve existing single-thread and new multi-worker test contracts) ----

    public static CustomMeshDataPartInt TestClonePartInt(CustomMeshDataPartInt src)
    {
        WorkerSlotPool slot = GetCurrentSlot();
        slot.DrainReturns();
        return RentInt(slot, src);
    }

    public static void TestReclaimInt(CustomMeshDataPartInt? part)
    {
        if (part != null && IsPoolablePart(part))
        {
            EnqueueToOrigin(part, part.Values, static (slot, p) => slot.EnqueueInt(p));
        }
    }

    public static void TestDrain() => GetCurrentSlot().DrainReturns();

    public static int TestFreeIntCount => GetCurrentSlot().FreeInt.Count;

    public static int TestRegisteredWorkerSlotCount
    {
        get { lock (RegistryLock) { return AllSlots.Count; } }
    }
}
