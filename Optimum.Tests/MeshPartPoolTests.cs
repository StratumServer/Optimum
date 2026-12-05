using System;
using System.IO;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// Issue #73: OptimumMeshPartPool recycles the per-chunk CustomMeshDataPart clone
/// buffers. These tests pin the load-bearing invariants: the pooled clone is
/// byte-identical to a vanilla Clone(), a reclaimed buffer is reused (the actual
/// allocation win), non-auto-allocation parts fall back to vanilla Clone(), and
/// the wiring (transplant target, gate, reclaim call, counter) is in place.
/// </summary>
// Serialized with the other tessellation-state tests: Clear() empties every
// worker slot and the shared MeshPartPool counter is asserted by delta.
[Collection("TessellationDiagnostics")]
public class MeshPartPoolTests
{
    private static CustomMeshDataPartInt MakeIntPart(int count, int seed)
    {
        var p = new CustomMeshDataPartInt(count);
        for (int i = 0; i < count; i++) p.Add(seed + i);
        p.InterleaveStride = 4;
        p.InterleaveSizes = new[] { 1 };
        p.InterleaveOffsets = new[] { 0 };
        return p;
    }

    [Fact]
    public void PooledClone_IsByteIdenticalToVanillaClone()
    {
        OptimumMeshPartPool.Clear();
        var src = MakeIntPart(4096, 100);

        var vanilla = src.Clone();
        var pooled = OptimumMeshPartPool.TestClonePartInt(src);

        Assert.Equal(vanilla.Count, pooled.Count);
        Assert.Equal(vanilla.InterleaveStride, pooled.InterleaveStride);
        Assert.Equal(vanilla.InterleaveSizes, pooled.InterleaveSizes);
        Assert.Equal(vanilla.InterleaveOffsets, pooled.InterleaveOffsets);
        for (int i = 0; i < src.Count; i++)
        {
            Assert.Equal(src.Values[i], pooled.Values[i]);
            Assert.Equal(vanilla.Values[i], pooled.Values[i]);
        }
    }

    [Fact]
    public void ReclaimedBuffer_IsReused_NoNewValuesArray()
    {
        OptimumMeshPartPool.Clear();
        var src = MakeIntPart(4096, 7);

        // First clone: pool cold -> fresh buffer.
        var first = OptimumMeshPartPool.TestClonePartInt(src);
        int[] firstBuffer = first.Values;

        // Reclaim it and drain onto the free list, then clone again.
        OptimumMeshPartPool.TestReclaimInt(first);
        OptimumMeshPartPool.TestDrain();
        Assert.Equal(1, OptimumMeshPartPool.TestFreeIntCount);

        var second = OptimumMeshPartPool.TestClonePartInt(src);

        // The second clone must reuse the exact buffer instance from the first,
        // proving zero new Values[] allocation on the warm path.
        Assert.Same(firstBuffer, second.Values);
        Assert.Equal(0, OptimumMeshPartPool.TestFreeIntCount);
        for (int i = 0; i < src.Count; i++) Assert.Equal(src.Values[i], second.Values[i]);
    }

    [Fact]
    public void CustomAllocationSizePart_FallsBackToVanillaClone()
    {
        OptimumMeshPartPool.Clear();
        var src = MakeIntPart(4096, 1);
        src.SetAllocationSize(8192); // AllocationSize != Count -> not poolable

        var reclaimable = MakeIntPart(4096, 2);
        OptimumMeshPartPool.TestReclaimInt(reclaimable);
        OptimumMeshPartPool.TestDrain();
        int freeBefore = OptimumMeshPartPool.TestFreeIntCount;

        var result = OptimumMeshPartPool.TestClonePartInt(src);

        // Fallback path must not consume a pooled buffer, and must preserve the
        // custom allocation size (vanilla Clone() copies it).
        Assert.Equal(freeBefore, OptimumMeshPartPool.TestFreeIntCount);
        Assert.Equal(8192, result.AllocationSize);
        Assert.Equal(4096, result.Count);
    }

    [Fact]
    public void MeshPartPool_HasDiagnosticsCounter()
    {
        Assert.True(OptimumDiagnostics.Counters.ContainsKey("MeshPartPool"));
    }

    // ---- source-wiring pins (keep the transplant + gate + reclaim wired) ----

    private static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null && !File.Exists(Path.Combine(dir.FullName, "VintageStory.slnx"))) dir = dir.Parent;
        Assert.NotNull(dir);
        return dir!.FullName;
    }

    [Fact]
    public void ChunkTesselatorPatch_RoutesClonesThroughPool()
    {
        string patch = File.ReadAllText(Path.Combine(RepoRoot(),
            "patches/VintagestoryLib/Vintagestory.Client.NoObf/ChunkTesselator.cs.patch"));
        Assert.Contains("OptimumCloneChunkMesh", patch);
        Assert.Contains("OptimumConfig.MeshPartPoolActive", patch);
    }

    [Fact]
    public void TesselatedChunkPartPatch_ReclaimsAfterUpload()
    {
        string patch = File.ReadAllText(Path.Combine(RepoRoot(),
            "patches/VintagestoryLib/Vintagestory.Client.NoObf/TesselatedChunkPart.cs.patch"));
        Assert.Contains("OptimumMeshPartPool.Reclaim", patch);
        Assert.Contains("MeshPartPoolActive", patch);
    }

    [Fact]
    public void PatcherRegistersOptimumCloneChunkMeshTransplant()
    {
        string program = File.ReadAllText(Path.Combine(RepoRoot(), "Optimum.Patcher/Program.cs"));
        Assert.Contains("\"OptimumCloneChunkMesh\"", program);
    }
}

// Shares OptimumDiagnostics tessellation worker state; must serialize with the
// other tessellation-state tests (same reason OptimumDiagnosticsCountersTests
// uses this collection) so registering workers here cannot perturb the global
// static state other test classes read.
[Collection("TessellationDiagnostics")]
public class MeshPartPoolGateTests
{
    [Fact]
    public void MeshPartPoolActive_StaysActiveWithMultipleWorkers()
    {
        OptimumDiagnostics.ResetTessellation();
        bool originalEnabled = OptimumConfig.MeshPartPoolEnabled;
        try
        {
            OptimumConfig.MeshPartPoolEnabled = true;
            Assert.True(OptimumConfig.MeshPartPoolActive);

            var registry = new OptimumTesselationWorkerRegistry();
            registry.Register(11);
            registry.Register(22); // second worker
            Assert.True(OptimumDiagnostics.TessWorkerCount >= 2);
            Assert.True(OptimumConfig.MeshPartPoolActive);

            OptimumConfig.MeshPartPoolEnabled = false;
            Assert.False(OptimumConfig.MeshPartPoolActive);
        }
        finally
        {
            OptimumConfig.MeshPartPoolEnabled = originalEnabled;
            OptimumDiagnostics.ResetTessellation();
        }
    }

    [Fact]
    public void WorkerSlotsAreIsolatedAndCrossThreadReclaimRoutesToOrigin()
    {
        OptimumMeshPartPool.Clear();
        var srcA = new CustomMeshDataPartInt(4096) { Count = 4096 };
        srcA.Values[0] = 10;
        var srcB = new CustomMeshDataPartInt(4096) { Count = 4096 };
        srcB.Values[0] = 20;

        CustomMeshDataPartInt? rentedA = null;
        int[]? bufA = null;
        var workerReady = new System.Threading.ManualResetEventSlim(false);
        var mainReclaimed = new System.Threading.ManualResetEventSlim(false);
        int[]? reusedBufA = null;

        var workerA = new System.Threading.Thread(() =>
        {
            rentedA = OptimumMeshPartPool.TestClonePartInt(srcA);
            bufA = rentedA.Values;
            workerReady.Set();
            mainReclaimed.Wait();
            OptimumMeshPartPool.TestDrain();
            var secondA = OptimumMeshPartPool.TestClonePartInt(srcB);
            reusedBufA = secondA.Values;
        });
        workerA.Start();
        workerReady.Wait();

        // Main thread reclaims workerA's buffer; another thread must NOT steal it,
        // while workerA itself must get the exact reclaimed array back.
        OptimumMeshPartPool.TestReclaimInt(rentedA);
        OptimumMeshPartPool.TestDrain();
        Assert.Equal(0, OptimumMeshPartPool.TestFreeIntCount);

        mainReclaimed.Set();
        workerA.Join();
        Assert.Same(bufA, reusedBufA);
    }
}

/// <summary>
/// Issue #819: chunk mesh custom parts come from the tesselator's grow-only
/// working buffers. A clone must copy them at their Count through the pool,
/// never at the working buffer's size, for small (vanilla Clone) and
/// recyclable meshes alike, while every other field keeps vanilla parity.
/// </summary>
[Collection("TessellationDiagnostics")]
public class MeshPartPoolChunkCloneTests
{
    private const int WorkingBufferSize = 100_000;

    private static MeshData MakeWorkingMesh(int vertices)
    {
        int indices = vertices / 4 * 6;
        var mesh = new MeshData(WorkingBufferSize, WorkingBufferSize);
        for (int i = 0; i < vertices * 3; i++) mesh.xyz[i] = i * 0.5f;
        for (int i = 0; i < vertices * 2; i++) mesh.Uv[i] = i * 0.25f;
        for (int i = 0; i < vertices * 4; i++) mesh.Rgba[i] = (byte)i;
        for (int i = 0; i < vertices; i++) mesh.Flags[i] = i * 3;
        for (int i = 0; i < indices; i++) mesh.Indices[i] = i % vertices;
        mesh.SetVerticesCount(vertices);
        mesh.SetIndicesCount(indices);
        mesh.XyzFaces = Array.Empty<byte>();
        mesh.ClimateColorMapIds = Array.Empty<byte>();
        mesh.SeasonColorMapIds = Array.Empty<byte>();
        mesh.RenderPassesAndExtraBits = Array.Empty<short>();
        var ints = new CustomMeshDataPartInt(WorkingBufferSize) { InterleaveStride = 4, InterleaveSizes = new[] { 1 }, InterleaveOffsets = new[] { 0 } };
        for (int i = 0; i < vertices; i++) ints.Add(1000 + i);
        mesh.CustomInts = ints;
        var shorts = new CustomMeshDataPartShort(WorkingBufferSize) { InterleaveStride = 4, InterleaveSizes = new[] { 2 }, InterleaveOffsets = new[] { 0 } };
        for (int i = 0; i < vertices * 2; i++) shorts.Add((short)(i - 7));
        mesh.CustomShorts = shorts;
        return mesh;
    }

    private static T WithRecycler<T>(Func<T> body)
    {
        MeshDataRecycler previous = MeshData.Recycler;
        var world = HighImpactBugFixRegressionTests.StubProxy<IClientWorldAccessor>.Create((method, _) =>
            method.Name == "get_ElapsedMilliseconds" ? 1000L : null);
        MeshData.Recycler = new MeshDataRecycler(world);
        try
        {
            OptimumMeshPartPool.Clear();
            return body();
        }
        finally
        {
            MeshData.Recycler.Dispose();
            MeshData.Recycler = previous;
            OptimumMeshPartPool.Clear();
        }
    }

    private static void AssertSameMesh(MeshData expected, MeshData actual)
    {
        Assert.Equal(expected.VerticesCount, actual.VerticesCount);
        Assert.Equal(expected.IndicesCount, actual.IndicesCount);
        Assert.Equal(expected.xyz.AsSpan(0, expected.XyzCount).ToArray(), actual.xyz.AsSpan(0, actual.XyzCount).ToArray());
        Assert.Equal(expected.Uv.AsSpan(0, expected.UvCount).ToArray(), actual.Uv.AsSpan(0, actual.UvCount).ToArray());
        Assert.Equal(expected.Rgba.AsSpan(0, expected.RgbaCount).ToArray(), actual.Rgba.AsSpan(0, actual.RgbaCount).ToArray());
        Assert.Equal(expected.Flags.AsSpan(0, expected.FlagsCount).ToArray(), actual.Flags.AsSpan(0, actual.FlagsCount).ToArray());
        Assert.Equal(expected.Indices.AsSpan(0, expected.IndicesCount).ToArray(), actual.Indices.AsSpan(0, actual.IndicesCount).ToArray());
        Assert.Equal(expected.XyzFacesCount, actual.XyzFacesCount);
        Assert.Equal(expected.ColorMapIdsCount, actual.ColorMapIdsCount);
        Assert.Equal(expected.RenderPassCount, actual.RenderPassCount);
        AssertSamePart(expected.CustomInts, actual.CustomInts);
        AssertSamePart(expected.CustomShorts, actual.CustomShorts);
    }

    private static void AssertSamePart<T>(CustomMeshDataPart<T> expected, CustomMeshDataPart<T> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(expected.AllocationSize, actual.AllocationSize);
        Assert.Equal(expected.InterleaveStride, actual.InterleaveStride);
        Assert.Equal(expected.InterleaveSizes, actual.InterleaveSizes);
        Assert.Equal(expected.InterleaveOffsets, actual.InterleaveOffsets);
        Assert.Equal(expected.Values.AsSpan(0, expected.Count).ToArray(), actual.Values.AsSpan(0, actual.Count).ToArray());
    }

    [Fact]
    public void SmallMesh_KeepsVanillaCloneButCopiesCustomPartsAtCount()
    {
        WithRecycler(() =>
        {
            MeshData src = MakeWorkingMesh(40);
            CustomMeshDataPartInt workingInts = src.CustomInts;
            CustomMeshDataPartShort workingShorts = src.CustomShorts;

            MeshData vanilla = src.Clone();
            MeshData pooled = OptimumMeshPartPool.CloneChunkMesh(src)!;

            // Vanilla copies the whole working buffer; the pool copies Count.
            Assert.Equal(WorkingBufferSize, vanilla.CustomInts.Values.Length);
            Assert.Equal(64, pooled.CustomInts.Values.Length);
            Assert.Equal(128, pooled.CustomShorts.Values.Length);
            Assert.False(pooled.Recyclable);
            AssertSameMesh(vanilla, pooled);

            // The worker's working buffers are restored untouched.
            Assert.Same(workingInts, src.CustomInts);
            Assert.Same(workingShorts, src.CustomShorts);
            Assert.Equal(40, src.CustomInts.Count);
            return 0;
        });
    }

    [Fact]
    public void MeshAtVanillaRecyclingThreshold_IsRecycledLikeVanilla()
    {
        WithRecycler(() =>
        {
            // 132 vertices: 132 * BaseSizeInBytes (34) clears MinimumSizeForRecycling,
            // so vanilla CloneUsingRecycler recycles it; the old 28-byte estimate did not.
            MeshData src = MakeWorkingMesh(132);
            Assert.True(132 * MeshData.BaseSizeInBytes >= MeshDataRecycler.MinimumSizeForRecycling);

            MeshData pooled = OptimumMeshPartPool.CloneChunkMesh(src)!;

            Assert.True(pooled.Recyclable);
            Assert.Equal(256, pooled.CustomInts.Values.Length);
            AssertSameMesh(src.Clone(), pooled);
            return 0;
        });
    }

    [Fact]
    public void RecyclableMesh_FreshPartIsSizedFromCountNotWorkingBuffer()
    {
        WithRecycler(() =>
        {
            MeshData src = MakeWorkingMesh(2000);
            MeshData pooled = OptimumMeshPartPool.CloneChunkMesh(src)!;

            Assert.True(pooled.Recyclable);
            Assert.Equal(2048, pooled.CustomInts.Values.Length);
            Assert.Equal(4096, pooled.CustomShorts.Values.Length);
            AssertSameMesh(src.Clone(), pooled);
            return 0;
        });
    }

    [Fact]
    public void ReclaimedPartsOfSmallMeshes_AreReusedOnTheNextClone()
    {
        WithRecycler(() =>
        {
            MeshData src = MakeWorkingMesh(40);
            MeshData first = OptimumMeshPartPool.CloneChunkMesh(src)!;
            int[] firstInts = first.CustomInts.Values;

            OptimumMeshPartPool.Reclaim(first);
            Assert.Null(first.CustomInts);

            MeshData second = OptimumMeshPartPool.CloneChunkMesh(src)!;
            Assert.Same(firstInts, second.CustomInts.Values);
            return 0;
        });
    }

    [Fact]
    public void Rent_PicksSmallestFittingBuffer()
    {
        OptimumMeshPartPool.Clear();
        var large = new CustomMeshDataPartInt(4096) { Count = 4096 };
        var small = new CustomMeshDataPartInt(256) { Count = 256 };
        // Reclaimed in this order, a last-in first-fit scan would hand out the large buffer.
        OptimumMeshPartPool.TestReclaimInt(small);
        OptimumMeshPartPool.TestReclaimInt(large);
        OptimumMeshPartPool.TestDrain();

        var request = new CustomMeshDataPartInt(200) { Count = 200 };
        var rented = OptimumMeshPartPool.TestClonePartInt(request);

        Assert.Same(small.Values, rented.Values);
        Assert.Equal(1, OptimumMeshPartPool.TestFreeIntCount);
        var next = OptimumMeshPartPool.TestClonePartInt(new CustomMeshDataPartInt(3000) { Count = 3000 });
        Assert.Same(large.Values, next.Values);
        OptimumMeshPartPool.Clear();
    }

    [Fact]
    public void SlotsOfFinishedThreads_AreDroppedWhenANewWorkerRegisters()
    {
        var source = new CustomMeshDataPartInt(1024) { Count = 1024 };
        void RentAndReclaimOnNewThread()
        {
            var thread = new System.Threading.Thread(() =>
            {
                var rented = OptimumMeshPartPool.TestClonePartInt(source);
                OptimumMeshPartPool.TestReclaimInt(rented);
                OptimumMeshPartPool.TestDrain();
            });
            thread.Start();
            thread.Join();
        }

        RentAndReclaimOnNewThread();
        int afterFirst = OptimumMeshPartPool.TestRegisteredWorkerSlotCount;
        RentAndReclaimOnNewThread();
        int afterSecond = OptimumMeshPartPool.TestRegisteredWorkerSlotCount;

        // The second worker's registration removes the first worker's slot.
        Assert.True(afterSecond <= afterFirst, $"slots grew from {afterFirst} to {afterSecond}");
    }

    [Fact]
    public void Counter_RecordsAllocationsAsHitsAndReuseAsSkips()
    {
        OptimumMeshPartPool.Clear();
        var src = new CustomMeshDataPartInt(512) { Count = 512 };

        var (hits0, skips0) = OptimumDiagnostics.MeshPartPool.Snapshot();
        var fresh = OptimumMeshPartPool.TestClonePartInt(src);
        var (hits1, skips1) = OptimumDiagnostics.MeshPartPool.Snapshot();
        Assert.Equal(hits0 + 1, hits1);
        Assert.Equal(skips0, skips1);

        OptimumMeshPartPool.TestReclaimInt(fresh);
        OptimumMeshPartPool.TestDrain();
        OptimumMeshPartPool.TestClonePartInt(src);
        var (hits2, skips2) = OptimumDiagnostics.MeshPartPool.Snapshot();
        Assert.Equal(hits1, hits2);
        Assert.Equal(skips1 + 1, skips2);
        OptimumMeshPartPool.Clear();
    }
}
