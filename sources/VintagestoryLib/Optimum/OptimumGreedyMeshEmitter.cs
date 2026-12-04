using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Threading;
using Vintagestory.API.Client;
using Vintagestory.API.Client.Tesselation;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;

namespace Vintagestory.Client.NoObf;

/// <summary>
/// Runtime greedy mesh pass for ChunkTesselator.BuildBlockPolygons.
/// Runs before the per-block loop, processes eligible Cube blocks,
/// zeroes their currentChunkDraw32 entry so the per-block path skips them.
///
/// Lives in build/VintagestoryLib/Optimum/ (donor code). The integration
/// point: ChunkTesselator.BuildBlockPolygons calls EmitGreedyQuads at
/// the top, after the edge model data setup but before the Y loop.
/// </summary>
public static class OptimumGreedyMeshEmitter
{
    private const int Size = OptimumGreedyMesher.Size;
    private const int Size2 = OptimumGreedyMesher.Size2;
    private const int Size3 = OptimumGreedyMesher.Size3;
    private const int ExtStride = Size + 2; // 34
    private const int ExtLayerStride = ExtStride * ExtStride; // 1156
    private const int ExtVolumeSize = ExtStride * ExtStride * ExtStride; // 39304

    // Edge columns (x or z == 0 or 31) belong to ChunkTesselator's edge mesh
    // parts, which BuildBlockPolygons_EdgeOnly retesselates independently
    // and without a greedy pass (bug B2). Only the interior is eligible.
    private const int InteriorMin = 1;
    private const int InteriorMax = Size - 2; // 30

    private const byte AllFacesMask = 0x3F;

    // Masks for 8-byte ulong reads of currentChunkDraw32 rows (32 bytes per X row):
    // Keep only face bits 0..5 (0x3F, ignoring bit 6 JSONAndWater) and mask out
    // edge columns x == 0 (low byte of word 0) and x == 31 (high byte of word 3).
    private const ulong DrawWordMaskAll = 0x3F3F3F3F3F3F3F3FUL;
    private const ulong DrawWordMaskFirst = 0x3F3F3F3F3F3F3F00UL;
    private const ulong DrawWordMaskLast = 0x003F3F3F3F3F3F3FUL;

    // Built with explicit index assignments, not a collection-initializer
    // literal: array-literal initializers compile to a FieldRVA-backed
    // <PrivateImplementationDetails> blob, which is lost across the
    // decompile -> recompile -> Cecil-transplant pipeline.
    private static readonly (int colBit, int rowBit)[][] FaceVertexBits = BuildFaceVertexBits();
    private static readonly bool[] ColAnchorIsX2 = BuildColAnchorIsX2();
    private static readonly bool[] RowAnchorIsY2 = BuildRowAnchorIsY2();
    private static readonly int[] SliceOffset = BuildSliceOffset();

    private static (int, int)[][] BuildFaceVertexBits()
    {
        var t = new (int, int)[6][];
        t[0] = new (int, int)[4]; t[0][0] = (0, 0); t[0][1] = (0, 1); t[0][2] = (1, 1); t[0][3] = (1, 0); // North
        t[1] = new (int, int)[4]; t[1][0] = (0, 0); t[1][1] = (0, 1); t[1][2] = (1, 1); t[1][3] = (1, 0); // East
        t[2] = new (int, int)[4]; t[2][0] = (1, 0); t[2][1] = (1, 1); t[2][2] = (0, 1); t[2][3] = (0, 0); // South
        t[3] = new (int, int)[4]; t[3][0] = (1, 0); t[3][1] = (1, 1); t[3][2] = (0, 1); t[3][3] = (0, 0); // West
        t[4] = new (int, int)[4]; t[4][0] = (0, 0); t[4][1] = (0, 1); t[4][2] = (1, 1); t[4][3] = (1, 0); // Up
        t[5] = new (int, int)[4]; t[5][0] = (0, 1); t[5][1] = (0, 0); t[5][2] = (1, 0); t[5][3] = (1, 1); // Down
        return t;
    }

    private static bool[] BuildColAnchorIsX2()
    {
        var a = new bool[6];
        a[0] = true; a[1] = true; a[2] = false; a[3] = false; a[4] = true; a[5] = true;
        return a;
    }

    private static bool[] BuildRowAnchorIsY2()
    {
        var a = new bool[6];
        a[0] = true; a[1] = true; a[2] = true; a[3] = true; a[4] = true; a[5] = false;
        return a;
    }

    private static int[] BuildSliceOffset()
    {
        var a = new int[6];
        a[0] = 0; a[1] = 1; a[2] = 1; a[3] = 0; a[4] = 1; a[5] = 0;
        return a;
    }

    /// <summary>
    /// Immutable per-BlockId eligibility snapshot rebuilt lazily after block/atlas load
    /// or reload and cleared on world leave/dispose. EligibleBits packs 1 bit per BlockId
    /// (~1.8 KB for 14k blocks, L1d-resident). PartialFaceMasks stays null in the common
    /// case where every eligible cube block has all 6 face textures valid, and is allocated
    /// only if a block has a partial subset of valid faces.
    /// </summary>
    internal sealed class BlockEligibilitySnapshot
    {
        public readonly ClientMain Game;
        public readonly int[][] SubidsByBlockAndFace;
        public readonly TextureAtlasPosition[] TexPositions;
        public readonly int BlockCount;
        public readonly ulong[] EligibleBits;
        public readonly byte[] PartialFaceMasks;

        public BlockEligibilitySnapshot(
            ClientMain game,
            int[][] subidsByBlockAndFace,
            TextureAtlasPosition[] texPositions,
            int blockCount,
            ulong[] eligibleBits,
            byte[] partialFaceMasks)
        {
            Game = game;
            SubidsByBlockAndFace = subidsByBlockAndFace;
            TexPositions = texPositions;
            BlockCount = blockCount;
            EligibleBits = eligibleBits;
            PartialFaceMasks = partialFaceMasks;
        }
    }

    private static bool _geometryVerified;
    private static BlockEligibilitySnapshot blockEligibilitySnapshot;

    // Thread-local primitive scratch buffers (zero retained object references):
    // - _sliceMergeKeys:     8 KB (long[1024], packing (blockId << 32) | (uint)quantizedLight)
    // - _sliceBlockIds:      4 KB (int[1024])
    // - candidateSliceMasks: 24 KB (uint[6 * 32 * 32], bit-packed row masks populated during the
    //                        single sequential Y->Z->X pre-scan; lazy-cleared 128 B per touched slice)
    // - _quadBuffer:         ~32 KB (MergedQuad[1024], covers full 32x30 = 960 vertical slices)
    // Eligible and consumed slice masks live on the stack (stackalloc uint[32] = 128 B each).
    [ThreadStatic]
    private static OptimumGreedyMesher.MergedQuad[] _quadBuffer;

    [ThreadStatic]
    private static long[] _sliceMergeKeys;

    [ThreadStatic]
    private static int[] _sliceBlockIds;

    [ThreadStatic]
    private static uint[] candidateSliceMasks;

    /// <summary>
    /// Rebuilds the immutable per-BlockId eligibility bitset snapshot from the
    /// live block registry and block texture atlas tables. Clears the cache if
    /// the session is shutting down or greedy meshing is inactive.
    /// </summary>
    public static void RebuildBlockEligibilityCache(ClientMain game)
    {
        if (game == null || game.disposed || game.threadsShouldExit || !OptimumConfig.EffectiveGreedyMesh
            || game.Blocks == null || game.BlockAtlasManager == null)
        {
            Volatile.Write(ref blockEligibilitySnapshot, null);
            return;
        }

        TextureAtlasPosition[] texPositions = Volatile.Read(ref game.BlockAtlasManager.TextureAtlasPositionsByTextureSubId);
        int[][] subidsByBlockAndFace = game.FastBlockTextureSubidsByBlockAndFace;
        if (texPositions == null || subidsByBlockAndFace == null)
        {
            Volatile.Write(ref blockEligibilitySnapshot, null);
            return;
        }

        BlockEligibilitySnapshot snapshot = BuildBlockEligibilitySnapshot(
            game.Blocks, subidsByBlockAndFace, texPositions, game);

        if (!game.disposed && !game.threadsShouldExit)
        {
            Volatile.Write(ref blockEligibilitySnapshot, snapshot);
        }
        else
        {
            Volatile.Write(ref blockEligibilitySnapshot, null);
        }
    }

    /// <summary>
    /// Drops the cached block-eligibility snapshot so no ClientMain, Block, or
    /// texture atlas references survive across world reloads, session switches,
    /// or dynamic atlas rebuilds.
    /// </summary>
    public static void ClearBlockEligibilityCache()
    {
        Volatile.Write(ref blockEligibilitySnapshot, null);
    }

    internal static BlockEligibilitySnapshot BuildBlockEligibilitySnapshot(
        IList<Block> blocks,
        int[][] subidsByBlockAndFace,
        TextureAtlasPosition[] texPositions,
        ClientMain game = null)
    {
        if (blocks == null || subidsByBlockAndFace == null || texPositions == null)
        {
            return new BlockEligibilitySnapshot(
                game, subidsByBlockAndFace, texPositions, 0, Array.Empty<ulong>(), null);
        }

        int blockCount = blocks.Count;
        int wordCount = (blockCount + 63) >> 6;
        ulong[] eligibleBits = wordCount > 0 ? new ulong[wordCount] : Array.Empty<ulong>();
        byte[] partialFaceMasks = null;
        int texPosLen = texPositions.Length;
        int subidsLen = subidsByBlockAndFace.Length;

        for (int i = 0; i < blockCount; i++)
        {
            Block block = blocks[i];
            if (block == null || !IsBlockBaseEligible(block)) continue;

            int blockId = block.BlockId;
            if ((uint)blockId >= (uint)blockCount || (uint)blockId >= (uint)subidsLen) continue;

            int[] subIds = subidsByBlockAndFace[blockId];
            if (subIds == null || subIds.Length < 6) continue;

            byte faceMask = 0;
            for (int face = 0; face < 6; face++)
            {
                int subId = subIds[face];
                if ((uint)subId < (uint)texPosLen && texPositions[subId] != null)
                {
                    faceMask |= (byte)(1 << face);
                }
            }

            if (faceMask == 0) continue;

            eligibleBits[blockId >> 6] |= 1UL << blockId;

            if (faceMask != AllFacesMask)
            {
                if (partialFaceMasks == null)
                {
                    partialFaceMasks = new byte[blockCount];
                    // Backfill all previously-marked full-mask blocks with AllFacesMask.
                    for (int w = 0; w < wordCount; w++)
                    {
                        ulong bits = eligibleBits[w];
                        while (bits != 0)
                        {
                            int bit = BitOperations.TrailingZeroCount(bits);
                            bits &= bits - 1;
                            int prevId = (w << 6) | bit;
                            if (prevId < blockCount)
                            {
                                partialFaceMasks[prevId] = AllFacesMask;
                            }
                        }
                    }
                }
                partialFaceMasks[blockId] = faceMask;
            }
            else if (partialFaceMasks != null)
            {
                partialFaceMasks[blockId] = AllFacesMask;
            }
        }

        return new BlockEligibilitySnapshot(
            game, subidsByBlockAndFace, texPositions, blockCount, eligibleBits, partialFaceMasks);
    }

    private static BlockEligibilitySnapshot GetOrBuildBlockEligibilitySnapshot(
        ClientMain game,
        int[][] subidsByBlockAndFace,
        TextureAtlasPosition[] texPositions)
    {
        IList<Block> blocks = game.Blocks;
        if (blocks == null) return null;

        BlockEligibilitySnapshot snapshot = Volatile.Read(ref blockEligibilitySnapshot);
        int blockCount = blocks.Count;
        if (snapshot != null
            && ReferenceEquals(snapshot.Game, game)
            && ReferenceEquals(snapshot.SubidsByBlockAndFace, subidsByBlockAndFace)
            && ReferenceEquals(snapshot.TexPositions, texPositions)
            && snapshot.BlockCount == blockCount)
        {
            return snapshot;
        }

        snapshot = BuildBlockEligibilitySnapshot(blocks, subidsByBlockAndFace, texPositions, game);
        if (!game.disposed && !game.threadsShouldExit)
        {
            Volatile.Write(ref blockEligibilitySnapshot, snapshot);
        }
        return snapshot;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void ClearSliceMask(ref uint candRef, int sliceOffset)
    {
        Unsafe.InitBlockUnaligned(
            ref Unsafe.As<uint, byte>(ref Unsafe.Add(ref candRef, sliceOffset)),
            0,
            Size * sizeof(uint));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static uint ExtractNonZeroInteriorXScalar(ref byte rowDrawRef)
    {
        ulong w0, w1, w2, w3;
        if (BitConverter.IsLittleEndian)
        {
            w0 = Unsafe.ReadUnaligned<ulong>(ref rowDrawRef) & DrawWordMaskFirst;
            w1 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rowDrawRef, 8)) & DrawWordMaskAll;
            w2 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rowDrawRef, 16)) & DrawWordMaskAll;
            w3 = Unsafe.ReadUnaligned<ulong>(ref Unsafe.Add(ref rowDrawRef, 24)) & DrawWordMaskLast;
        }
        else
        {
            w0 = BinaryPrimitives.ReadUInt64LittleEndian(MemoryMarshal.CreateReadOnlySpan(ref rowDrawRef, 8)) & DrawWordMaskFirst;
            w1 = BinaryPrimitives.ReadUInt64LittleEndian(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref rowDrawRef, 8), 8)) & DrawWordMaskAll;
            w2 = BinaryPrimitives.ReadUInt64LittleEndian(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref rowDrawRef, 16), 8)) & DrawWordMaskAll;
            w3 = BinaryPrimitives.ReadUInt64LittleEndian(MemoryMarshal.CreateReadOnlySpan(ref Unsafe.Add(ref rowDrawRef, 24), 8)) & DrawWordMaskLast;
        }

        if ((w0 | w1 | w2 | w3) == 0) return 0u;

        uint mask = 0u;
        while (w0 != 0)
        {
            int lane = BitOperations.TrailingZeroCount(w0) >> 3;
            mask |= 1u << lane;
            w0 &= ~(0xFFUL << (lane << 3));
        }
        while (w1 != 0)
        {
            int lane = BitOperations.TrailingZeroCount(w1) >> 3;
            mask |= 1u << (8 + lane);
            w1 &= ~(0xFFUL << (lane << 3));
        }
        while (w2 != 0)
        {
            int lane = BitOperations.TrailingZeroCount(w2) >> 3;
            mask |= 1u << (16 + lane);
            w2 &= ~(0xFFUL << (lane << 3));
        }
        while (w3 != 0)
        {
            int lane = BitOperations.TrailingZeroCount(w3) >> 3;
            mask |= 1u << (24 + lane);
            w3 &= ~(0xFFUL << (lane << 3));
        }
        return mask;
    }

    internal static bool ScanInteriorCandidatesArray(
        byte[] currentChunkDraw32,
        Block[] currentChunkBlocksExt,
        ulong[] eligibleBits,
        byte[] partialFaceMasks,
        int blockCount,
        uint[] candMasks,
        uint[] activeSliceMasks)
    {
        return ScanInteriorCandidates(
            currentChunkDraw32,
            currentChunkBlocksExt,
            eligibleBits,
            partialFaceMasks,
            blockCount,
            candMasks,
            activeSliceMasks.AsSpan());
    }

    /// <summary>
    /// Runs a single sequential Y -> Z -> X scan over <paramref name="currentChunkDraw32"/>
    /// (32-byte Vector256 row check when hardware-accelerated, 4x ulong fallback otherwise),
    /// populates <paramref name="candMasks"/> (6 * 32 * 32 uints, lazy-cleared 128 bytes per
    /// touched slice) for eligible visible faces, and writes per-face 32-bit active-slice masks
    /// (slices with >= 2 candidates) into <paramref name="activeSliceMasks"/>.
    /// Returns true if any slice on any face is active.
    /// </summary>
    internal static bool ScanInteriorCandidates(
        byte[] currentChunkDraw32,
        Block[] currentChunkBlocksExt,
        ulong[] eligibleBits,
        byte[] partialFaceMasks,
        int blockCount,
        uint[] candMasks,
        Span<uint> activeSliceMasks)
    {
        if (activeSliceMasks.Length < 6)
        {
            throw new ArgumentException("Expected at least 6 face active-slice masks.", nameof(activeSliceMasks));
        }
        if (currentChunkDraw32 == null || currentChunkBlocksExt == null || eligibleBits == null || candMasks == null
            || currentChunkDraw32.Length < Size3
            || currentChunkBlocksExt.Length < ExtVolumeSize
            || blockCount <= 0
            || eligibleBits.Length < ((blockCount + 63) >> 6)
            || candMasks.Length < 6 * Size2
            || (partialFaceMasks != null && partialFaceMasks.Length < blockCount))
        {
            activeSliceMasks[..6].Clear();
            return false;
        }

        uint seen0 = 0, seen1 = 0, seen2 = 0, seen3 = 0;
        uint active0 = 0, active1 = 0, active2 = 0, active3 = 0, active4 = 0, active5 = 0;

        ref byte drawRef = ref MemoryMarshal.GetArrayDataReference(currentChunkDraw32);
        ref Block blocksRef = ref MemoryMarshal.GetArrayDataReference(currentChunkBlocksExt);
        ref ulong eligRef = ref MemoryMarshal.GetArrayDataReference(eligibleBits);
        ref uint candRef = ref MemoryMarshal.GetArrayDataReference(candMasks);
        ref byte partialRef = ref (partialFaceMasks != null
            ? ref MemoryMarshal.GetArrayDataReference(partialFaceMasks)
            : ref Unsafe.NullRef<byte>());

        // Built explicitly without an array literal to keep Cecil FieldRVA-free.
        Vector256<byte> rowInteriorMask = Vector256.IsHardwareAccelerated
            ? Vector256.Create(
                (byte)0, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask,
                AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask,
                AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask,
                AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, AllFacesMask, (byte)0)
            : default;

        for (int y = 0; y < Size; y++)
        {
            int yDrawBase = y << 10;
            int yExtBase = (y + 1) * ExtLayerStride;
            uint yBit = 1u << y;
            bool uSeen = false;
            bool dSeen = false;
            int uSliceOffset = (4 * Size + y) << 5;
            int dSliceOffset = (5 * Size + y) << 5;

            for (int z = InteriorMin; z <= InteriorMax; z++)
            {
                int rowDrawBase = yDrawBase | (z << 5);
                ref byte rowDrawRef = ref Unsafe.Add(ref drawRef, rowDrawBase);

                uint nonZeroX;
                if (Vector256.IsHardwareAccelerated)
                {
                    // Every lane is masked with 0x3F (bit 7 == 0), so signed > 0 iff byte != 0.
                    Vector256<byte> v = Vector256.LoadUnsafe(ref rowDrawRef) & rowInteriorMask;
                    nonZeroX = Vector256.GreaterThan(v.AsSByte(), Vector256<sbyte>.Zero).ExtractMostSignificantBits();
                }
                else
                {
                    nonZeroX = ExtractNonZeroInteriorXScalar(ref rowDrawRef);
                }

                if (nonZeroX == 0u) continue;

                int rowExtBase = yExtBase + (z + 1) * ExtStride + 1;
                uint zBit = 1u << z;
                uint nRowMask = 0u;
                uint eRowMask = 0u;
                uint sRowMask = 0u;
                uint wRowMask = 0u;
                uint uRowMask = 0u;
                uint dRowMask = 0u;

                do
                {
                    int x = BitOperations.TrailingZeroCount(nonZeroX);
                    nonZeroX &= nonZeroX - 1;

                    Block block = Unsafe.Add(ref blocksRef, rowExtBase + x);
                    if (block == null) continue;

                    int blockId = block.BlockId;
                    if ((uint)blockId >= (uint)blockCount) continue;
                    if ((Unsafe.Add(ref eligRef, blockId >> 6) & (1UL << blockId)) == 0) continue;

                    uint drawBits = (uint)(Unsafe.Add(ref rowDrawRef, x) & AllFacesMask);
                    if (partialFaceMasks != null)
                    {
                        drawBits &= Unsafe.Add(ref partialRef, blockId);
                        if (drawBits == 0u) continue;
                    }

                    nRowMask |= (drawBits & 1u) << x;
                    eRowMask |= ((drawBits >> 1) & 1u) << x;
                    sRowMask |= ((drawBits >> 2) & 1u) << x;
                    wRowMask |= ((drawBits >> 3) & 1u) << x;
                    uRowMask |= ((drawBits >> 4) & 1u) << x;
                    dRowMask |= ((drawBits >> 5) & 1u) << x;
                }
                while (nonZeroX != 0u);

                if (nRowMask != 0u)
                {
                    int nSliceOffset = z << 5;
                    if ((seen0 & zBit) == 0u)
                    {
                        seen0 |= zBit;
                        ClearSliceMask(ref candRef, nSliceOffset);
                        if ((nRowMask & (nRowMask - 1)) != 0u) active0 |= zBit;
                    }
                    else
                    {
                        active0 |= zBit;
                    }
                    Unsafe.Add(ref candRef, nSliceOffset + y) = nRowMask;
                }

                if (eRowMask != 0u)
                {
                    uint newSeen = eRowMask & ~seen1;
                    active1 |= eRowMask & seen1;
                    seen1 |= eRowMask;
                    while (newSeen != 0u)
                    {
                        int sx = BitOperations.TrailingZeroCount(newSeen);
                        newSeen &= newSeen - 1;
                        ClearSliceMask(ref candRef, (Size + sx) << 5);
                    }
                    do
                    {
                        int sx = BitOperations.TrailingZeroCount(eRowMask);
                        eRowMask &= eRowMask - 1;
                        Unsafe.Add(ref candRef, ((Size + sx) << 5) + y) |= zBit;
                    }
                    while (eRowMask != 0u);
                }

                if (sRowMask != 0u)
                {
                    int sSliceOffset = (2 * Size + z) << 5;
                    if ((seen2 & zBit) == 0u)
                    {
                        seen2 |= zBit;
                        ClearSliceMask(ref candRef, sSliceOffset);
                        if ((sRowMask & (sRowMask - 1)) != 0u) active2 |= zBit;
                    }
                    else
                    {
                        active2 |= zBit;
                    }
                    Unsafe.Add(ref candRef, sSliceOffset + y) = sRowMask;
                }

                if (wRowMask != 0u)
                {
                    uint newSeen = wRowMask & ~seen3;
                    active3 |= wRowMask & seen3;
                    seen3 |= wRowMask;
                    while (newSeen != 0u)
                    {
                        int sx = BitOperations.TrailingZeroCount(newSeen);
                        newSeen &= newSeen - 1;
                        ClearSliceMask(ref candRef, (3 * Size + sx) << 5);
                    }
                    do
                    {
                        int sx = BitOperations.TrailingZeroCount(wRowMask);
                        wRowMask &= wRowMask - 1;
                        Unsafe.Add(ref candRef, ((3 * Size + sx) << 5) + y) |= zBit;
                    }
                    while (wRowMask != 0u);
                }

                if (uRowMask != 0u)
                {
                    if (!uSeen)
                    {
                        uSeen = true;
                        ClearSliceMask(ref candRef, uSliceOffset);
                        if ((uRowMask & (uRowMask - 1)) != 0u) active4 |= yBit;
                    }
                    else
                    {
                        active4 |= yBit;
                    }
                    Unsafe.Add(ref candRef, uSliceOffset + z) = uRowMask;
                }

                if (dRowMask != 0u)
                {
                    if (!dSeen)
                    {
                        dSeen = true;
                        ClearSliceMask(ref candRef, dSliceOffset);
                        if ((dRowMask & (dRowMask - 1)) != 0u) active5 |= yBit;
                    }
                    else
                    {
                        active5 |= yBit;
                    }
                    Unsafe.Add(ref candRef, dSliceOffset + z) = dRowMask;
                }
            }
        }

        activeSliceMasks[0] = active0;
        activeSliceMasks[1] = active1;
        activeSliceMasks[2] = active2;
        activeSliceMasks[3] = active3;
        activeSliceMasks[4] = active4;
        activeSliceMasks[5] = active5;

        return (active0 | active1 | active2 | active3 | active4 | active5) != 0u;
    }

    /// <summary>
    /// Runs the greedy merge on the current chunk's interior 2D slice by 2D slice
    /// and emits merged quads directly into <paramref name="centerPool"/>. Zeroes
    /// currentChunkDraw32 entries for blocks whose faces got consumed.
    /// Returns the number of quads emitted (for diagnostics).
    /// </summary>
    public static int EmitGreedyQuads(
        ChunkTesselator tct,
        int chunkX,
        int chunkZ,
        byte[] currentChunkDraw32,
        Block[] currentChunkBlocksExt,
        MeshData[][] centerPool)
    {
        if (!OptimumConfig.EffectiveGreedyMesh) return 0;

        if (!Volatile.Read(ref _geometryVerified))
        {
            VerifyFaceGeometry(tct);
            Volatile.Write(ref _geometryVerified, true);
            if (!OptimumConfig.EffectiveGreedyMesh) return 0;
        }

        // Clamp to [1, 8]: the tile-count encoding in EmitMergedQuad saturates at 8
        // (3 bits, tw/th = width/height - 1 capped to 7).
        int maxWidth = Math.Clamp(OptimumConfig.GreedyMeshMaxMergeWidth, 1, 8);
        int maxHeight = Math.Clamp(OptimumConfig.GreedyMeshMaxMergeHeight, 1, 8);

        // Refuse tiled quads if GL 3.3 non-SSBO is active (no tile-bounds channel in
        // chunkopaque.vsh) or if chunk shaders were compiled with #define GREEDYMESH 0.
        var game = tct.game;
        if (game == null || game.disposed || game.threadsShouldExit
            || game.Blocks == null || game.BlockAtlasManager == null)
        {
            return 0;
        }

        if (!game.api.renderapi.UseSSBOs || !OptimumConfig.GreedyMeshShadersCompiledOn)
        {
            maxWidth = 1;
            maxHeight = 1;
        }

        // A 1x1 "merge" replaces one vanilla quad with one identical greedy quad.
        if (maxWidth == 1 && maxHeight == 1)
        {
            OptimumDiagnostics.RecordGreedyMeshChunk(0, 0);
            return 0;
        }

        TextureAtlasPosition[] texPositions = Volatile.Read(ref game.BlockAtlasManager.TextureAtlasPositionsByTextureSubId);
        int[][] subidsByBlockAndFace = game.FastBlockTextureSubidsByBlockAndFace;
        if (texPositions == null || subidsByBlockAndFace == null)
        {
            OptimumDiagnostics.RecordGreedyMeshChunk(0, 0);
            return 0;
        }

        BlockEligibilitySnapshot eligibility = GetOrBuildBlockEligibilitySnapshot(
            game, subidsByBlockAndFace, texPositions);
        if (eligibility == null || eligibility.BlockCount <= 0)
        {
            OptimumDiagnostics.RecordGreedyMeshChunk(0, 0);
            return 0;
        }

        uint[] candMasks = candidateSliceMasks ??= new uint[6 * Size2];
        Span<uint> activeSliceMasks = stackalloc uint[6];

        // Single sequential Y -> Z -> X pre-scan with chunk-level early-out:
        // sky, ocean, foliage, topsoil, and microblock-only chunks exit here
        // without any strided 3D reads or slice setup.
        if (!ScanInteriorCandidates(
            currentChunkDraw32,
            currentChunkBlocksExt,
            eligibility.EligibleBits,
            eligibility.PartialFaceMasks,
            eligibility.BlockCount,
            candMasks,
            activeSliceMasks))
        {
            OptimumDiagnostics.RecordGreedyMeshChunk(0, 0);
            return 0;
        }

        TCTCache vars = tct.vars;
        int[] moveIndex = TileSideEnum.MoveIndex;
        int[] cornerLights = vars.CurrentLightRGBByCorner;

        int tolerance = Math.Clamp(OptimumConfig.GreedyMeshLightTolerance, 0, 4);
        var plr = game.EntityPlayer;
        if (plr != null)
        {
            tolerance = OptimumGreedyMesher.ComputeEffectiveTolerance(chunkX, chunkZ, plr.Pos.X, plr.Pos.Z);
        }
        int lightMask = tolerance <= 0 ? -1 : unchecked(((0xFF << tolerance) & 0xFF) * 0x01010101);

        long[] sliceMergeKeys = _sliceMergeKeys ??= new long[Size2];
        int[] sliceBlockIds = _sliceBlockIds ??= new int[Size2];
        OptimumGreedyMesher.MergedQuad[] quadBuffer = _quadBuffer ??= new OptimumGreedyMesher.MergedQuad[Size2];

        ref uint candRef = ref MemoryMarshal.GetArrayDataReference(candMasks);
        ref Block blocksRef = ref MemoryMarshal.GetArrayDataReference(currentChunkBlocksExt);
        ref byte drawRef = ref MemoryMarshal.GetArrayDataReference(currentChunkDraw32);
        ref long keysRef = ref MemoryMarshal.GetArrayDataReference(sliceMergeKeys);
        ref int blockIdsRef = ref MemoryMarshal.GetArrayDataReference(sliceBlockIds);

        Span<uint> adjRows = stackalloc uint[Size];
        Span<uint> sliceEligibleRows = stackalloc uint[Size];
        ref uint adjRef = ref MemoryMarshal.GetReference(adjRows);
        ref uint eligRowsRef = ref MemoryMarshal.GetReference(sliceEligibleRows);

        MeshData[] opaquePassPools = centerPool[(int)EnumChunkRenderPass.Opaque];

        Block savedBlock = vars.block;
        int savedExtIndex3d = vars.extIndex3d;

        int totalQuads = 0;
        int totalBlocksConsumed = 0;

        try
        {
            for (int face = 0; face < 6; face++)
            {
                uint activeMask = activeSliceMasks[face];
                if (activeMask == 0u) continue;

                int faceBit = 1 << face;
                byte drawClearMask = (byte)~faceBit;
                int moveDelta = moveIndex[face];
                int faceNormalFlags = BlockFacing.ALLFACES[face].NormalPackedFlags;
                int rowMin = face < 4 ? 0 : InteriorMin;
                int rowMax = face < 4 ? Size - 1 : InteriorMax;
                int extRowStride = face < 4 ? ExtLayerStride : ExtStride;
                int extColStride = (face == 1 || face == 3) ? ExtStride : 1;
                int drawRowStride = face < 4 ? Size2 : Size;
                int drawColStride = (face == 1 || face == 3) ? Size : 1;

                while (activeMask != 0u)
                {
                    int slice = BitOperations.TrailingZeroCount(activeMask);
                    activeMask &= activeMask - 1;

                    int sliceMaskOffset = (face * Size + slice) << 5;
                    ref uint sliceCandRef = ref Unsafe.Add(ref candRef, sliceMaskOffset);

                    // --- Sliding 3-register bitwise 2D adjacency filter (1 load/row, 0 bounds checks) ---
                    uint nonZeroAdjRows = 0u;
                    uint prevCand = 0u;
                    uint curCand = Unsafe.Add(ref sliceCandRef, rowMin);
                    for (int row = rowMin; row <= rowMax; row++)
                    {
                        uint nextCand = row < rowMax ? Unsafe.Add(ref sliceCandRef, row + 1) : 0u;
                        uint adj = curCand & ((curCand >> 1) | (curCand << 1) | prevCand | nextCand);
                        Unsafe.Add(ref adjRef, row) = adj;
                        if (adj != 0u) nonZeroAdjRows |= 1u << row;
                        prevCand = curCand;
                        curCand = nextCand;
                    }

                    if (nonZeroAdjRows == 0u) continue;

                    int extSliceBase = ComputeExtRowBase(face, slice, 0);

                    // --- Populate BlockIds only for adjacent candidate bits & detect uniform-block slices ---
                    Block firstBlock = null;
                    int firstId = 0;
                    bool allSameBlock = true;

                    uint rowsToRead = nonZeroAdjRows;
                    while (rowsToRead != 0u)
                    {
                        int row = BitOperations.TrailingZeroCount(rowsToRead);
                        rowsToRead &= rowsToRead - 1;

                        int rowBase = row << 5;
                        int extRowBase = extSliceBase + row * extRowStride;
                        uint rowMask = Unsafe.Add(ref adjRef, row);
                        while (rowMask != 0u)
                        {
                            int col = BitOperations.TrailingZeroCount(rowMask);
                            rowMask &= rowMask - 1;

                            Block b = Unsafe.Add(ref blocksRef, extRowBase + col * extColStride);
                            if (ReferenceEquals(b, firstBlock))
                            {
                                Unsafe.Add(ref blockIdsRef, rowBase | col) = firstId;
                            }
                            else if (firstBlock == null)
                            {
                                firstBlock = b;
                                firstId = b.BlockId;
                                Unsafe.Add(ref blockIdsRef, rowBase | col) = firstId;
                            }
                            else
                            {
                                allSameBlock = false;
                                Unsafe.Add(ref blockIdsRef, rowBase | col) = b.BlockId;
                            }
                        }
                    }

                    // --- Lazy CalcBlockFaceLight for candidates with a same-BlockId 2D neighbor ---
                    sliceEligibleRows.Clear();
                    bool hasAnyEligible = false;

                    if (allSameBlock)
                    {
                        vars.block = firstBlock;
                        long idKeyHigh = (long)(uint)firstId << 32;
                        uint rowsToLight = nonZeroAdjRows;
                        while (rowsToLight != 0u)
                        {
                            int row = BitOperations.TrailingZeroCount(rowsToLight);
                            rowsToLight &= rowsToLight - 1;

                            int rowBase = row << 5;
                            int extRowBase = extSliceBase + row * extRowStride;
                            uint curAdj = Unsafe.Add(ref adjRef, row);
                            uint rowMask = curAdj;
                            uint prevAdj = row > rowMin ? Unsafe.Add(ref adjRef, row - 1) : 0u;
                            uint nextAdj = row < rowMax ? Unsafe.Add(ref adjRef, row + 1) : 0u;
                            uint vertAdj = prevAdj | nextAdj;
                            uint rowElig = 0u;

                            while (rowMask != 0u)
                            {
                                int col = BitOperations.TrailingZeroCount(rowMask);
                                uint colBit = 1u << col;
                                rowMask &= rowMask - 1;

                                if (((curAdj & ((colBit >> 1) | (colBit << 1))) | (vertAdj & colBit)) == 0u)
                                {
                                    curAdj &= ~colBit;
                                    continue;
                                }

                                int extIdx = extRowBase + col * extColStride;
                                vars.extIndex3d = extIdx;
                                vars.CalcBlockFaceLight(face, extIdx + moveDelta);

                                int raw0 = cornerLights[0];
                                int raw1 = cornerLights[1];
                                int raw2 = cornerLights[2];
                                int raw3 = cornerLights[3];

                                int mask = ((raw0 | raw1 | raw2 | raw3) & 0x00FFFFFF) != 0 ? -1 : lightMask;
                                if ((((raw0 ^ raw1) | (raw0 ^ raw2) | (raw0 ^ raw3)) & mask) != 0)
                                {
                                    curAdj &= ~colBit;
                                    continue;
                                }

                                rowElig |= colBit;
                                Unsafe.Add(ref keysRef, rowBase | col) = idKeyHigh | (uint)(raw0 & mask);
                            }

                            Unsafe.Add(ref adjRef, row) = curAdj;
                            if (rowElig != 0u)
                            {
                                Unsafe.Add(ref eligRowsRef, row) = rowElig;
                                hasAnyEligible = true;
                            }
                        }
                    }
                    else
                    {
                        uint rowsToLight = nonZeroAdjRows;
                        while (rowsToLight != 0u)
                        {
                            int row = BitOperations.TrailingZeroCount(rowsToLight);
                            rowsToLight &= rowsToLight - 1;

                            int rowBase = row << 5;
                            int extRowBase = extSliceBase + row * extRowStride;
                            uint curAdj = Unsafe.Add(ref adjRef, row);
                            uint rowMask = curAdj;
                            uint prevAdj = row > rowMin ? Unsafe.Add(ref adjRef, row - 1) : 0u;
                            uint nextAdj = row < rowMax ? Unsafe.Add(ref adjRef, row + 1) : 0u;
                            uint rowElig = 0u;

                            while (rowMask != 0u)
                            {
                                int col = BitOperations.TrailingZeroCount(rowMask);
                                uint colBit = 1u << col;
                                rowMask &= rowMask - 1;

                                int cell2d = rowBase | col;
                                int myId = Unsafe.Add(ref blockIdsRef, cell2d);

                                bool hasSameIdNeighbor =
                                    (((curAdj & (colBit >> 1)) != 0u) && Unsafe.Add(ref blockIdsRef, cell2d - 1) == myId) ||
                                    (((curAdj & (colBit << 1)) != 0u) && Unsafe.Add(ref blockIdsRef, cell2d + 1) == myId) ||
                                    (((prevAdj & colBit) != 0u) && Unsafe.Add(ref blockIdsRef, cell2d - Size) == myId) ||
                                    (((nextAdj & colBit) != 0u) && Unsafe.Add(ref blockIdsRef, cell2d + Size) == myId);

                                if (!hasSameIdNeighbor)
                                {
                                    curAdj &= ~colBit;
                                    continue;
                                }

                                int extIdx = extRowBase + col * extColStride;
                                vars.block = Unsafe.Add(ref blocksRef, extIdx);
                                vars.extIndex3d = extIdx;
                                vars.CalcBlockFaceLight(face, extIdx + moveDelta);

                                int raw0 = cornerLights[0];
                                int raw1 = cornerLights[1];
                                int raw2 = cornerLights[2];
                                int raw3 = cornerLights[3];

                                int mask = ((raw0 | raw1 | raw2 | raw3) & 0x00FFFFFF) != 0 ? -1 : lightMask;
                                if ((((raw0 ^ raw1) | (raw0 ^ raw2) | (raw0 ^ raw3)) & mask) != 0)
                                {
                                    curAdj &= ~colBit;
                                    continue;
                                }

                                rowElig |= colBit;
                                Unsafe.Add(ref keysRef, cell2d) = ((long)(uint)myId << 32) | (uint)(raw0 & mask);
                            }

                            Unsafe.Add(ref adjRef, row) = curAdj;
                            if (rowElig != 0u)
                            {
                                Unsafe.Add(ref eligRowsRef, row) = rowElig;
                                hasAnyEligible = true;
                            }
                        }
                    }

                    if (!hasAnyEligible) continue;

                    int quadCount = OptimumGreedyMesher.MergeSlice(
                        sliceMergeKeys, sliceEligibleRows, quadBuffer,
                        face, slice, maxWidth, maxHeight);

                    TextureAtlasPosition uniformTexPos = allSameBlock
                        ? texPositions[subidsByBlockAndFace[firstId][face]]
                        : null;

                    int emitCount = Math.Min(quadCount, quadBuffer.Length);
                    for (int i = 0; i < emitCount; i++)
                    {
                        OptimumGreedyMesher.MergedQuad quad = quadBuffer[i];
                        Block block;
                        TextureAtlasPosition texPos;
                        if (allSameBlock)
                        {
                            block = firstBlock;
                            texPos = uniformTexPos;
                        }
                        else
                        {
                            int extSeed = extSliceBase + quad.RowStart * extRowStride + quad.ColStart * extColStride;
                            block = Unsafe.Add(ref blocksRef, extSeed);
                            texPos = texPositions[subidsByBlockAndFace[block.BlockId][face]];
                        }

                        int lightRgb = unchecked((int)(uint)quad.MergeKey);
                        EmitMergedQuad(opaquePassPools, vars, block, quad, texPos, lightRgb, faceNormalFlags);

                        int cellRowBase = OptimumGreedyMesher.FaceSliceToIndex(face, slice, quad.RowStart, quad.ColStart);
                        for (int r = 0; r < quad.Height; r++)
                        {
                            int cellIdx = cellRowBase;
                            for (int c = 0; c < quad.Width; c++)
                            {
                                Unsafe.Add(ref drawRef, cellIdx) &= drawClearMask;
                                cellIdx += drawColStride;
                            }
                            cellRowBase += drawRowStride;
                        }

                        totalQuads++;
                        totalBlocksConsumed += quad.Width * quad.Height;
                    }
                }
            }
        }
        finally
        {
            vars.block = savedBlock;
            vars.extIndex3d = savedExtIndex3d;
        }

        OptimumDiagnostics.RecordGreedyMeshChunk(totalQuads, totalBlocksConsumed);
        return totalQuads;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ComputeExtRowBase(int face, int slice, int row)
    {
        return face switch
        {
            0 or 2 => (row + 1) * ExtLayerStride + (slice + 1) * ExtStride + 1,
            1 or 3 => (row + 1) * ExtLayerStride + ExtStride + (slice + 1),
            _ => (slice + 1) * ExtLayerStride + (row + 1) * ExtStride + 1,
        };
    }

    internal static bool IsBlockBaseEligible(Block block)
    {
        return block.DrawType == EnumDrawType.Cube
            && block.FaceCullMode == EnumFaceCullMode.Default
            && (int)block.SideOpaque == AllFacesMask
            && block.RandomDrawOffset == 0
            && !block.ShapeUsesColormap
            && !block.LoadColorMapAnyway
            && !block.Frostable
            && !block.CanReceiveBleed
            && !block.HasTiles
            && !block.HasAlternates
            && !block.alternatingVOffset
            && block is not IDrawYAdjustable
            && block.RenderPass == EnumChunkRenderPass.Opaque
            && (block.VertexFlags.All & (VertexFlags.ZOffsetBitMask
                | VertexFlags.ReflectiveBitMask | VertexFlags.WindBitsMask)) == 0;
    }

    private static void EmitMergedQuad(
        MeshData[] opaquePassPools, TCTCache vars, Block block,
        OptimumGreedyMesher.MergedQuad quad, TextureAtlasPosition texPos,
        int lightRgb, int faceNormalFlags)
    {
        int face = quad.Face;
        int colStart = quad.ColStart, width = quad.Width;
        int rowStart = quad.RowStart, height = quad.Height;
        int sliceWorld = quad.Slice + SliceOffset[face];

        float u0 = ColAnchorIsX2[face] ? texPos.x2 : texPos.x1;
        float u1 = ColAnchorIsX2[face] ? texPos.x1 : texPos.x2;
        float v0 = RowAnchorIsY2[face] ? texPos.y2 : texPos.y1;
        float v1 = RowAnchorIsY2[face] ? texPos.y1 : texPos.y2;

        int flags = block.VertexFlags.All | faceNormalFlags;

        // Encode tile counts in colormapData (CustomInts) when merge > 1,
        // leaving renderFlags untouched so real reflective blocks (ingots,
        // crystallized ore, metal blocks) never collide with bit 11
        // (ReflectiveBitMask) or bits 29-31 (EnumReflectiveMode).
        // Eligible greedy blocks have no season/climate colormap and are not
        // frostable, so their baseline colormapData is 0. Low 16 bits == 0x0080
        // cannot occur on any real ColorMapData because valid season maps have
        // (seasonMapIndex & 0x3F) in 1..40.
        int colormapData = 0;
        if (width > 1 || height > 1)
        {
            int tw = Math.Min(width - 1, 7);
            int th = Math.Min(height - 1, 7);
            colormapData = 0x0080 | (tw << 16) | (th << 19);
        }

        MeshData mesh = opaquePassPools[texPos.atlasNumber];
        int vertBase = mesh.VerticesCount;

        (int colBit, int rowBit)[] order = FaceVertexBits[face];
        for (int v = 0; v < 4; v++)
        {
            int colBit = order[v].colBit;
            int rowBit = order[v].rowBit;

            float colWorld = colBit == 0 ? colStart : colStart + width;
            float rowWorld = rowBit == 0 ? rowStart : rowStart + height;
            float u = colBit == 0 ? u0 : u1;
            float vv = rowBit == 0 ? v0 : v1;

            float x, y, z;
            switch (face)
            {
                case 0: case 2:
                    x = colWorld; y = rowWorld; z = sliceWorld;
                    break;
                case 1: case 3:
                    z = colWorld; y = rowWorld; x = sliceWorld;
                    break;
                default:
                    x = colWorld; z = rowWorld; y = sliceWorld;
                    break;
            }

            mesh.AddVertexWithFlags(x, y, z, u, vv, lightRgb, flags);
        }

        mesh.CustomInts.Add4(colormapData);
        mesh.AddQuadIndices(vertBase);

        vars.UpdateChunkMinMax(colStart, rowStart, sliceWorld);
        vars.UpdateChunkMinMax(colStart + width, rowStart + height, sliceWorld);
    }

    private static void VerifyFaceGeometry(ChunkTesselator tct)
    {
        // Avoid array-literal initializers here too (FieldRVA blobs are lost across
        // Cecil transplanting).
        int[] offsets = new int[4];
        offsets[0] = 7; offsets[1] = 5; offsets[2] = 4; offsets[3] = 6;
        int[] colAxis = new int[6];
        colAxis[0] = 0; colAxis[1] = 2; colAxis[2] = 0; colAxis[3] = 2; colAxis[4] = 0; colAxis[5] = 0;
        int[] rowAxis = new int[6];
        rowAxis[0] = 1; rowAxis[1] = 1; rowAxis[2] = 1; rowAxis[3] = 1; rowAxis[4] = 2; rowAxis[5] = 2;

        for (int face = 0; face < 6; face++)
        {
            FastVec3f[] corners = CubeFaceVertices.blockFaceVertices[face];
            for (int v = 0; v < 4; v++)
            {
                FastVec3f c = corners[offsets[v]];
                float colVal = colAxis[face] == 0 ? c.X : (colAxis[face] == 1 ? c.Y : c.Z);
                float rowVal = rowAxis[face] == 0 ? c.X : (rowAxis[face] == 1 ? c.Y : c.Z);
                int colBit = colVal > 0.5f ? 1 : 0;
                int rowBit = rowVal > 0.5f ? 1 : 0;

                int expectedCol = FaceVertexBits[face][v].colBit;
                int expectedRow = FaceVertexBits[face][v].rowBit;
                if (colBit != expectedCol || rowBit != expectedRow)
                {
                    tct.game.Logger.Error(
                        "[Optimum] Greedy mesh face geometry mismatch at face={0} vertex={1}: " +
                        "hand-derived ({2},{3}) vs live CubeFaceVertices ({4},{5}). " +
                        "Disabling greedy meshing for this session - vanilla's vertex table " +
                        "changed and OptimumGreedyMeshEmitter's hardcoded tables need updating.",
                        face, v, expectedCol, expectedRow, colBit, rowBit);
                    OptimumConfig.GreedyMeshEnabled = false;
                    return;
                }
            }
        }
    }
}
