using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Vintagestory.API.Config;

/// <summary>
/// Binary greedy meshing for opaque cube blocks. Merges adjacent visible
/// faces of the same material into larger quads, reducing vertex count
/// on typical underground chunks.
///
/// Usage: call MergePass after CalculateVisibleFaces has populated the
/// face-flag array. The pass zeroes merged block entries and emits quads
/// directly. Non-eligible blocks stay untouched for the per-block path.
///
/// Merging is keyed by the caller-supplied "blocks" value (typically the
/// BlockId) so faces of different materials never combine into one quad
/// (see docs/implementation-plans/greedy-mesh-phase2-fix-plan-2026-07-09.md,
/// bug B4). Eligibility (drawtype, opacity, colormap, texture-bleed,
/// per-position texture variants, AO applicability) must be resolved by
/// the caller before this runs; this class only knows about the merge key
/// and the visible-face bitmask, not block semantics.
///
/// maxWidth/maxHeight bound the merge span (Stage 1 pipeline validation
/// runs with both capped at 1, which reduces to exactly vanilla's own
/// per-block emission order and is safe to enable without the atlas UV
/// wrap that wider merges need - see OptimumConfig.GreedyMeshMaxMergeWidth
/// and GreedyMeshMaxMergeHeight, and bug B3 in the fix plan).
/// </summary>
public static class OptimumGreedyMesher
{
    public const int Size = 32;
    public const int Size2 = Size * Size;
    public const int Size3 = Size * Size * Size;

    /// <summary>
    /// Holds one merged quad produced by the greedy pass. The runtime
    /// integration converts these into MeshData vertices.
    /// </summary>
    public struct MergedQuad
    {
        /// <summary>Face direction index (0-5): N E S W Up Down.</summary>
        public int Face;
        /// <summary>Slice index along the face normal (0-31).</summary>
        public int Slice;
        /// <summary>Start position in the row axis (0-31).</summary>
        public int ColStart;
        /// <summary>Width in blocks along the row axis.</summary>
        public int Width;
        /// <summary>Start position in the column axis (0-31).</summary>
        public int RowStart;
        /// <summary>Height in blocks along the column axis.</summary>
        public int Height;
        /// <summary>Merge key shared by every block this quad covers. Not
        /// necessarily a bare BlockId - callers that fold extra state (e.g.
        /// per-face light) into the key, as OptimumGreedyMeshEmitter does,
        /// see the composite value here.</summary>
        public long MergeKey;
    }

    /// <summary>
    /// Run the greedy merge on a chunk. Writes merged quads into the output
    /// span and returns the count. Blocks consumed by the merge get their
    /// faceFlags entry zeroed so the per-block path skips them.
    ///
    /// Parameters:
    ///   blocks: flat 32x32x32 array of merge keys (Y-major: index = y*1024 + z*32 + x).
    ///     A 64-bit key lets callers pack more than one value (e.g. BlockId
    ///     plus a light sample) without hash collisions merging the wrong
    ///     material - see OptimumGreedyMeshEmitter's (blockId << 32) | c0.
    ///   faceFlags: per-block visible face bitmask (CalculateVisibleFaces output)
    ///   eligible: per-block bool, true = merge candidate (caller-resolved: opaque cube,
    ///             no colormap, no texture bleed/variants, AO-safe, etc.)
    ///   output: destination span for merged quads
    ///   maxWidth/maxHeight: caps on merge span size (default: no cap)
    ///   onlyFace: process a single face direction (0-5) instead of all six.
    ///     The merge key ("blocks") often needs to vary by face direction
    ///     (e.g. a caller folding per-face neighbor light into the key, since
    ///     each face samples a different neighbor - see bug B6 in the fix
    ///     plan), so callers that do this call MergePass once per face with
    ///     a freshly recomputed key array. Default -1 processes all six
    ///     faces against one shared key array (used by the unit tests here).
    ///
    /// Returns: number of quads written (may exceed output.Length; only the
    /// first output.Length quads are written, matching CountMergedQuads for
    /// a large-enough buffer).
    /// </summary>
    public static int MergePass(
        ReadOnlySpan<long> blocks,
        Span<byte> faceFlags,
        ReadOnlySpan<bool> eligible,
        Span<MergedQuad> output,
        int maxWidth = Size,
        int maxHeight = Size,
        int onlyFace = -1)
    {
        int quadCount = 0;
        Span<bool> consumed = stackalloc bool[Size2];

        int faceStart = onlyFace < 0 ? 0 : onlyFace;
        int faceEnd = onlyFace < 0 ? 5 : onlyFace;
        for (int face = faceStart; face <= faceEnd; face++)
        {
            int faceBit = 1 << face;

            for (int slice = 0; slice < Size; slice++)
            {
                consumed.Clear();

                for (int row = 0; row < Size; row++)
                {
                    int rowBase = row << 5;
                    for (int col = 0; col < Size; col++)
                    {
                        if (consumed[rowBase + col]) continue;
                        int seedIdx = FaceSliceToIndex(face, slice, row, col);
                        if (!eligible[seedIdx]) continue;
                        if ((faceFlags[seedIdx] & faceBit) == 0) continue;

                        long key = blocks[seedIdx];

                        int width = ExtendWidth(blocks, faceFlags, eligible, consumed, face, slice, row, col, key, faceBit, maxWidth);
                        int height = ExtendHeight(blocks, faceFlags, eligible, consumed, face, slice, row, col, width, key, faceBit, maxHeight);

                        MarkConsumedAndClear(faceFlags, consumed, face, slice, row, col, width, height, faceBit);

                        if (quadCount < output.Length)
                        {
                            output[quadCount] = new MergedQuad
                            {
                                Face = face,
                                Slice = slice,
                                ColStart = col,
                                Width = width,
                                RowStart = row,
                                Height = height,
                                MergeKey = key,
                            };
                        }
                        quadCount++;
                    }
                }
            }
        }

        return quadCount;
    }

    /// <summary>Count-only version for benchmarks (no output span needed).</summary>
    public static int CountMergedQuads(
        ReadOnlySpan<long> blocks,
        ReadOnlySpan<byte> faceFlags,
        ReadOnlySpan<bool> eligible,
        int maxWidth = Size,
        int maxHeight = Size,
        int onlyFace = -1)
    {
        // Copies faceFlags because the merge sweep clears consumed bits as
        // it goes (the count-only path must not require a mutable caller span).
        Span<byte> faceFlagsCopy = new byte[faceFlags.Length];
        faceFlags.CopyTo(faceFlagsCopy);

        int quadCount = 0;
        Span<bool> consumed = stackalloc bool[Size2];

        int faceStart = onlyFace < 0 ? 0 : onlyFace;
        int faceEnd = onlyFace < 0 ? 5 : onlyFace;
        for (int face = faceStart; face <= faceEnd; face++)
        {
            int faceBit = 1 << face;

            for (int slice = 0; slice < Size; slice++)
            {
                consumed.Clear();

                for (int row = 0; row < Size; row++)
                {
                    int rowBase = row << 5;
                    for (int col = 0; col < Size; col++)
                    {
                        if (consumed[rowBase + col]) continue;
                        int seedIdx = FaceSliceToIndex(face, slice, row, col);
                        if (!eligible[seedIdx]) continue;
                        if ((faceFlagsCopy[seedIdx] & faceBit) == 0) continue;

                        long key = blocks[seedIdx];

                        int width = ExtendWidth(blocks, faceFlagsCopy, eligible, consumed, face, slice, row, col, key, faceBit, maxWidth);
                        int height = ExtendHeight(blocks, faceFlagsCopy, eligible, consumed, face, slice, row, col, width, key, faceBit, maxHeight);

                        MarkConsumedAndClear(faceFlagsCopy, consumed, face, slice, row, col, width, height, faceBit);

                        quadCount++;
                    }
                }
            }
        }

        return quadCount;
    }

    /// <summary>
    /// Merges a single 2D slice (<see cref="Size"/>x<see cref="Size"/> = 1,024 cells,
    /// indexed by <c>row * Size + col</c>) for the specified <paramref name="face"/>
    /// and <paramref name="slice"/>. Operates entirely within 2D slice scratch buffers
    /// (&lt; 16 KB total) so the working set remains resident in L1d CPU cache.
    /// </summary>
    public static int MergeSlice(
        ReadOnlySpan<long> sliceMergeKeys,
        ReadOnlySpan<bool> sliceEligible,
        Span<bool> consumed,
        Span<MergedQuad> output,
        int face,
        int slice,
        int maxWidth = Size,
        int maxHeight = Size)
    {
        consumed[..Size2].Clear();
        int quadCount = 0;

        for (int row = 0; row < Size; row++)
        {
            int rowBase = row * Size;
            for (int col = 0; col < Size; col++)
            {
                int seedCell = rowBase + col;
                if (consumed[seedCell] || !sliceEligible[seedCell]) continue;

                long key = sliceMergeKeys[seedCell];

                int width = 1;
                while (width < maxWidth && col + width < Size)
                {
                    int nextCell = rowBase + col + width;
                    if (consumed[nextCell] || !sliceEligible[nextCell] || sliceMergeKeys[nextCell] != key)
                        break;
                    width++;
                }

                int height = 1;
                while (height < maxHeight && row + height < Size)
                {
                    int nextRowBase = (row + height) * Size;
                    bool rowMatches = true;
                    for (int c = col; c < col + width; c++)
                    {
                        int nextCell = nextRowBase + c;
                        if (consumed[nextCell] || !sliceEligible[nextCell] || sliceMergeKeys[nextCell] != key)
                        {
                            rowMatches = false;
                            break;
                        }
                    }
                    if (!rowMatches) break;
                    height++;
                }

                for (int r = row; r < row + height; r++)
                {
                    int markRowBase = r * Size;
                    for (int c = col; c < col + width; c++)
                    {
                        consumed[markRowBase + c] = true;
                    }
                }

                if (quadCount < output.Length)
                {
                    output[quadCount] = new MergedQuad
                    {
                        Face = face,
                        Slice = slice,
                        ColStart = col,
                        Width = width,
                        RowStart = row,
                        Height = height,
                        MergeKey = key,
                    };
                }
                quadCount++;
            }
        }

        return quadCount;
    }

    /// <summary>
    /// Bit-packed 2D slice merge: <paramref name="sliceEligibleRows"/> holds 32 row bitmasks
    /// (bit <c>col</c> of row <c>row</c> = eligible cell <c>row * 32 + col</c>). Iterates only
    /// set bits via <see cref="BitOperations.TrailingZeroCount(uint)"/> and tracks consumed cells
    /// in a 128-byte stack-allocated row mask, producing the exact same quads and order as the
    /// boolean-array <see cref="MergeSlice(ReadOnlySpan{long}, ReadOnlySpan{bool}, Span{bool}, Span{MergedQuad}, int, int, int, int)"/> overload.
    /// </summary>
    public static int MergeSlice(
        ReadOnlySpan<long> sliceMergeKeys,
        ReadOnlySpan<uint> sliceEligibleRows,
        Span<MergedQuad> output,
        int face,
        int slice,
        int maxWidth = Size,
        int maxHeight = Size)
    {
        if (sliceMergeKeys.Length < Size2)
        {
            throw new ArgumentException($"Expected at least {Size2} elements.", nameof(sliceMergeKeys));
        }
        if (sliceEligibleRows.Length < Size)
        {
            throw new ArgumentException($"Expected at least {Size} row masks.", nameof(sliceEligibleRows));
        }

        maxWidth = Math.Clamp(maxWidth, 1, Size);
        maxHeight = Math.Clamp(maxHeight, 1, Size);

        Span<uint> remainingRows = stackalloc uint[Size];
        sliceEligibleRows[..Size].CopyTo(remainingRows);

        ref long keysRef = ref MemoryMarshal.GetReference(sliceMergeKeys);
        ref uint remRef = ref MemoryMarshal.GetReference(remainingRows);

        int quadCount = 0;

        for (int row = 0; row < Size; row++)
        {
            uint rowMask = Unsafe.Add(ref remRef, row);
            if (rowMask == 0) continue;

            int rowBase = row << 5;
            int maxRowEnd = Math.Min(Size, row + maxHeight);

            while (rowMask != 0)
            {
                int col = BitOperations.TrailingZeroCount(rowMask);
                int seedCell = rowBase | col;
                long key = Unsafe.Add(ref keysRef, seedCell);

                // Bits 32..63 of ~(ulong)rowMask are all 1, so TrailingZeroCount after shifting
                // by col yields the exact contiguous run length of set bits up to Size - col.
                int maxRunWidth = Math.Min(maxWidth, BitOperations.TrailingZeroCount((~(ulong)rowMask) >> col));
                int width = 1;
                while (width < maxRunWidth && Unsafe.Add(ref keysRef, seedCell + width) == key)
                {
                    width++;
                }

                uint widthMask = (uint)(((1UL << width) - 1UL) << col);

                int height = 1;
                while (row + height < maxRowEnd)
                {
                    if ((Unsafe.Add(ref remRef, row + height) & widthMask) != widthMask)
                    {
                        break;
                    }

                    int nextRowBase = ((row + height) << 5) | col;
                    bool rowMatches = true;
                    for (int c = 0; c < width; c++)
                    {
                        if (Unsafe.Add(ref keysRef, nextRowBase + c) != key)
                        {
                            rowMatches = false;
                            break;
                        }
                    }

                    if (!rowMatches) break;
                    height++;
                }

                uint clearMask = ~widthMask;
                // Row `row` is tracked in local `rowMask` and never re-read from `remainingRows`.
                for (int r = row + 1; r < row + height; r++)
                {
                    Unsafe.Add(ref remRef, r) &= clearMask;
                }
                rowMask &= clearMask;

                if (quadCount < output.Length)
                {
                    output[quadCount] = new MergedQuad
                    {
                        Face = face,
                        Slice = slice,
                        ColStart = col,
                        Width = width,
                        RowStart = row,
                        Height = height,
                        MergeKey = key,
                    };
                }
                quadCount++;
            }
        }

        return quadCount;
    }

    /// <summary>
    /// Quantizes a packed light value (4 independent byte channels: sun +
    /// RGB) to steps of 2^tolerance per channel by masking off the low
    /// bits - floor quantization, AND per byte, so there are no
    /// cross-channel carries. tolerance 0 returns the value unchanged.
    /// The greedy emitter quantizes all 4 corner values before its
    /// flat-light equality test, and emits the quantized value, so every
    /// block in a merged span (and any adjacent span with the same merge
    /// key) agrees exactly on the light it renders with.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int QuantizeLight(int lightRgba, int tolerance)
    {
        if (tolerance <= 0) return lightRgba;
        int keep = (0xFF << tolerance) & 0xFF;
        return lightRgba & unchecked(keep * 0x01010101);
    }

    /// <summary>
    /// Returns true if the packed RGBA light contains any dynamic point light
    /// (torch, lantern, glowing lava) in its RGB block-light channels.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool HasBlockLight(int lightRgba)
    {
        return (lightRgba & 0x00FFFFFF) != 0;
    }

    /// <summary>
    /// Default near distance threshold squared (32 blocks squared = 1024) within which
    /// greedy meshing light tolerance is clamped to 0 to preserve pixel-perfect ambient
    /// occlusion and vertex shading fidelity identical to vanilla.
    /// </summary>
    public const double NearDistanceSq = 32.0 * 32.0;

    /// <summary>
    /// Default far light tolerance for chunks beyond the far distance threshold.
    /// </summary>
    public const int DefaultFarLightTolerance = 4;

    /// <summary>
    /// Computes effective light tolerance for a chunk at (chunkX, chunkZ) given the player's position.
    /// At close range (distSq &lt;= nearDistanceSq), returns 0 to eliminate any ambient
    /// occlusion stretching across block boundaries. Beyond farDistance, returns farLightTolerance.
    /// Otherwise returns configured base light tolerance clamped to [0, 4].
    /// </summary>
    public static int ComputeEffectiveTolerance(
        int chunkX,
        int chunkZ,
        double playerX,
        double playerZ,
        int baseTolerance,
        int farDistance,
        double farDistanceSq,
        int farLightTolerance = DefaultFarLightTolerance,
        double nearDistanceSq = NearDistanceSq)
    {
        double dx = chunkX * 32 + 16 - playerX;
        double dz = chunkZ * 32 + 16 - playerZ;
        double distSq = dx * dx + dz * dz;

        if (distSq <= nearDistanceSq)
        {
            return 0;
        }

        if (farDistance > 0 && distSq > farDistanceSq)
        {
            return farLightTolerance;
        }

        return Math.Clamp(baseTolerance, 0, 4);
    }

    /// <summary>
    /// Computes effective light tolerance for a chunk at (chunkX, chunkZ) using current OptimumConfig values.
    /// </summary>
    public static int ComputeEffectiveTolerance(int chunkX, int chunkZ, double playerX, double playerZ)
    {
        return ComputeEffectiveTolerance(
            chunkX,
            chunkZ,
            playerX,
            playerZ,
            OptimumConfig.GreedyMeshLightTolerance,
            OptimumConfig.GreedyMeshFarDistance,
            OptimumConfig.GreedyMeshFarDistanceSq,
            DefaultFarLightTolerance,
            NearDistanceSq);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int ToIndex(int x, int y, int z) => (y << 10) | (z << 5) | x;

    /// <summary>
    /// face 0,2 (N/S): slice=Z, row=Y, col=X.
    /// face 1,3 (E/W): slice=X, row=Y, col=Z.
    /// face 4,5 (Up/Down): slice=Y, row=Z, col=X.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static int FaceSliceToIndex(int face, int slice, int row, int col)
    {
        return face switch
        {
            0 or 2 => (row << 10) | (slice << 5) | col,
            1 or 3 => (row << 10) | (col << 5) | slice,
            _ => (slice << 10) | (row << 5) | col, // 4, 5
        };
    }

    private static bool CellMatches(
        ReadOnlySpan<long> blocks, ReadOnlySpan<byte> faceFlags, ReadOnlySpan<bool> eligible,
        Span<bool> consumed, int face, int slice, int row, int col, long key, int faceBit)
    {
        if (row < 0 || row >= Size || col < 0 || col >= Size) return false;
        if (consumed[(row << 5) | col]) return false;
        int idx = FaceSliceToIndex(face, slice, row, col);
        if (!eligible[idx]) return false;
        if ((faceFlags[idx] & faceBit) == 0) return false;
        return blocks[idx] == key;
    }

    private static int ExtendWidth(
        ReadOnlySpan<long> blocks, ReadOnlySpan<byte> faceFlags, ReadOnlySpan<bool> eligible,
        Span<bool> consumed, int face, int slice, int row, int col, long key, int faceBit, int maxWidth)
    {
        int width = 1;
        while (width < maxWidth && CellMatches(blocks, faceFlags, eligible, consumed, face, slice, row, col + width, key, faceBit))
        {
            width++;
        }
        return width;
    }

    private static int ExtendHeight(
        ReadOnlySpan<long> blocks, ReadOnlySpan<byte> faceFlags, ReadOnlySpan<bool> eligible,
        Span<bool> consumed, int face, int slice, int row, int col, int width, long key, int faceBit, int maxHeight)
    {
        int height = 1;
        while (height < maxHeight)
        {
            bool rowMatches = true;
            for (int c = col; c < col + width; c++)
            {
                if (!CellMatches(blocks, faceFlags, eligible, consumed, face, slice, row + height, c, key, faceBit))
                {
                    rowMatches = false;
                    break;
                }
            }
            if (!rowMatches) break;
            height++;
        }
        return height;
    }

    private static void MarkConsumedAndClear(
        Span<byte> faceFlags, Span<bool> consumed,
        int face, int slice, int row, int col, int width, int height, int faceBit)
    {
        int clearMask = ~faceBit;
        for (int r = row; r < row + height; r++)
        {
            int rBase = r << 5;
            for (int c = col; c < col + width; c++)
            {
                consumed[rBase | c] = true;
                int idx = FaceSliceToIndex(face, slice, r, c);
                faceFlags[idx] = (byte)(faceFlags[idx] & clearMask);
            }
        }
    }
}
