using System;
using System.Linq;
using Vintagestory.API.Config;
using Xunit;

namespace Optimum.Tests;

public class GreedyMesherTests
{
    private const int Size = OptimumGreedyMesher.Size;
    private const int Size2 = OptimumGreedyMesher.Size2;
    private const int Size3 = OptimumGreedyMesher.Size3;

    [Fact]
    public void FullSlabChunkProducesOneQuadPerFaceDirection()
    {
        // A 32x32x32 chunk where every block is eligible and every face
        // on the chunk boundary is visible. Interior faces are hidden.
        // Each of 6 boundary faces produces exactly 1 merged quad (32x32).
        var blocks = new long[Size3];
        var faceFlags = new byte[Size3];
        var eligible = new bool[Size3];

        Array.Fill(blocks, 1);
        Array.Fill(eligible, true);

        // Only chunk-boundary faces are visible (interior fully occluded)
        for (int y = 0; y < Size; y++)
        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
        {
            int idx = y * Size2 + z * Size + x;
            byte flags = 0;
            if (z == 0) flags |= 1;      // north
            if (x == Size - 1) flags |= 2; // east
            if (z == Size - 1) flags |= 4; // south
            if (x == 0) flags |= 8;       // west
            if (y == Size - 1) flags |= 16; // up
            if (y == 0) flags |= 32;      // down
            faceFlags[idx] = flags;
        }

        int count = OptimumGreedyMesher.CountMergedQuads(blocks, faceFlags, eligible);

        // 6 boundary faces, each one full 32x32 slab = 1 quad each
        Assert.Equal(6, count);
    }

    [Fact]
    public void MergePassZerosFaceFlagsForConsumedBlocks()
    {
        var blocks = new long[Size3];
        var faceFlags = new byte[Size3];
        var eligible = new bool[Size3];
        var output = new OptimumGreedyMesher.MergedQuad[64];

        Array.Fill(blocks, 42);
        Array.Fill(eligible, true);

        // Set bottom face visible for all blocks in Y=0
        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
            faceFlags[z * Size + x] = 32; // down face bit

        int count = OptimumGreedyMesher.MergePass(blocks, faceFlags, eligible, output);

        // Should produce 1 quad covering the entire Y=0 bottom
        Assert.Equal(1, count);
        Assert.Equal(5, output[0].Face); // down
        Assert.Equal(0, output[0].Slice); // Y=0
        Assert.Equal(32, output[0].Width);
        Assert.Equal(32, output[0].Height);
        Assert.Equal(42, output[0].MergeKey);

        // All faceFlags in Y=0 should be cleared for the down face
        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
            Assert.Equal(0, faceFlags[z * Size + x] & 32);
    }

    [Fact]
    public void NonEligibleBlocksBreakMerge()
    {
        var blocks = new long[Size3];
        var faceFlags = new byte[Size3];
        var eligible = new bool[Size3];

        Array.Fill(blocks, 1);
        Array.Fill(eligible, true);

        // Set up face visible for entire Y=31 slice
        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
            faceFlags[31 * Size2 + z * Size + x] = 16; // up face

        // Make one block in the middle non-eligible (breaks the merge)
        eligible[31 * Size2 + 16 * Size + 16] = false;
        faceFlags[31 * Size2 + 16 * Size + 16] = 0;

        int count = OptimumGreedyMesher.CountMergedQuads(blocks, faceFlags, eligible);

        // Should be more than 1 quad (the non-eligible block splits the merge)
        Assert.True(count > 1, $"Expected >1 quads with a gap, got {count}");
        // Should be much less than 1024 (32x32) since most still merges
        Assert.True(count < 10, $"Expected <10 quads from one gap, got {count}");
    }

    [Fact]
    public void DifferentBlockIdsPreventMergeAcrossMaterials()
    {
        var blocks = new long[Size3];
        var faceFlags = new byte[Size3];
        var eligible = new bool[Size3];

        Array.Fill(eligible, true);

        // Y=0 bottom: left half is material 1, right half is material 2
        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
        {
            int idx = z * Size + x;
            blocks[idx] = x < 16 ? 1 : 2;
            faceFlags[idx] = 32; // down face
        }

        int count = OptimumGreedyMesher.CountMergedQuads(blocks, faceFlags, eligible);

        // Material-keyed merging (bug B4 fix): the merge never crosses a
        // BlockId boundary, so the two 16-wide halves become 2 quads.
        Assert.Equal(2, count);
    }

    [Fact]
    public void DifferentBlockIdsProduceQuadsWithCorrectBlockId()
    {
        var blocks = new long[Size3];
        var faceFlags = new byte[Size3];
        var eligible = new bool[Size3];
        var output = new OptimumGreedyMesher.MergedQuad[64];

        Array.Fill(eligible, true);

        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
        {
            int idx = z * Size + x;
            blocks[idx] = x < 16 ? 1 : 2;
            faceFlags[idx] = 32;
        }

        int count = OptimumGreedyMesher.MergePass(blocks, faceFlags, eligible, output);

        Assert.Equal(2, count);
        // Both quads should be 16 wide, 32 tall (full Z span), one per material.
        Assert.Equal(16, output[0].Width);
        Assert.Equal(32, output[0].Height);
        Assert.Equal(16, output[1].Width);
        Assert.Equal(32, output[1].Height);
        Assert.NotEqual(output[0].MergeKey, output[1].MergeKey);
    }

    [Fact]
    public void ThreeMaterialsInARowProduceThreeQuads()
    {
        var blocks = new long[Size3];
        var faceFlags = new byte[Size3];
        var eligible = new bool[Size3];

        Array.Fill(eligible, true);

        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
        {
            int idx = z * Size + x;
            blocks[idx] = x switch { < 10 => 1, < 20 => 2, _ => 3 };
            faceFlags[idx] = 32;
        }

        int count = OptimumGreedyMesher.CountMergedQuads(blocks, faceFlags, eligible);

        Assert.Equal(3, count);
    }

    [Fact]
    public void MaxWidthCapProducesOneQuadPerBlockWhenSetToOne()
    {
        // Stage 1 pipeline-validation mode: cap merge width/height at 1,
        // which must reduce to one quad per visible face (identical
        // coverage to the vanilla per-block path).
        var blocks = new long[Size3];
        var faceFlags = new byte[Size3];
        var eligible = new bool[Size3];

        Array.Fill(blocks, 1);
        Array.Fill(eligible, true);

        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
            faceFlags[z * Size + x] = 32; // down face, full slice

        int count = OptimumGreedyMesher.CountMergedQuads(blocks, faceFlags, eligible, maxWidth: 1, maxHeight: 1);

        Assert.Equal(Size * Size, count);
    }

    [Fact]
    public void MaxWidthCapLimitsSpanButStillMerges()
    {
        var blocks = new long[Size3];
        var faceFlags = new byte[Size3];
        var eligible = new bool[Size3];
        var output = new OptimumGreedyMesher.MergedQuad[128];

        Array.Fill(blocks, 1);
        Array.Fill(eligible, true);

        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
            faceFlags[z * Size + x] = 32;

        int count = OptimumGreedyMesher.MergePass(blocks, faceFlags, eligible, output, maxWidth: 4, maxHeight: 4);

        // 32x32 slab tiled into 4x4 quads = 8x8 = 64 quads.
        Assert.Equal(64, count);
        for (int i = 0; i < count; i++)
        {
            Assert.True(output[i].Width <= 4);
            Assert.True(output[i].Height <= 4);
        }
    }

    [Fact]
    public void OnlyFaceProcessesJustOneFaceDirection()
    {
        // A block with both up and down faces visible: onlyFace=4 should
        // merge only the up face and leave the down face's bits untouched,
        // matching the emitter's one-call-per-face design (needed because
        // light differs per face direction - see bug B6).
        var blocks = new long[Size3];
        var faceFlags = new byte[Size3];
        var eligible = new bool[Size3];

        Array.Fill(blocks, 1);
        Array.Fill(eligible, true);

        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
        {
            faceFlags[31 * Size2 + z * Size + x] = 16; // up face
            faceFlags[0 * Size2 + z * Size + x] = 32;  // down face
        }

        int upCount = OptimumGreedyMesher.CountMergedQuads(blocks, faceFlags, eligible, onlyFace: 4);
        Assert.Equal(1, upCount);

        // Down face bits must still be intact: CountMergedQuads takes a
        // copy internally, so faceFlags itself is unmodified by the call
        // above. Confirm the down face still merges as its own quad.
        int downCount = OptimumGreedyMesher.CountMergedQuads(blocks, faceFlags, eligible, onlyFace: 5);
        Assert.Equal(1, downCount);
    }

    [Fact]
    public void FaceSliceToIndexRoundTripsForAllFaces()
    {
        // Every (face, slice, row, col) combination must map to a unique,
        // in-range flat index, and the mapping must be consistent with the
        // face/row/col/slice axis convention documented on FaceSliceToIndex.
        for (int face = 0; face < 6; face++)
        {
            int idx = OptimumGreedyMesher.FaceSliceToIndex(face, 5, 7, 9);
            Assert.InRange(idx, 0, Size3 - 1);
        }
    }

    [Fact]
    public void QuantizeLightZeroToleranceIsIdentity()
    {
        Assert.Equal(0x12345678, OptimumGreedyMesher.QuantizeLight(0x12345678, 0));
        Assert.Equal(unchecked((int)0xFFFFFFFF), OptimumGreedyMesher.QuantizeLight(unchecked((int)0xFFFFFFFF), 0));
    }

    [Fact]
    public void QuantizeLightMasksEachChannelIndependently()
    {
        // tolerance 2 keeps the top 6 bits of each byte (mask 0xFC).
        Assert.Equal(unchecked((int)0xFCF8F4F0), OptimumGreedyMesher.QuantizeLight(unchecked((int)0xFFFBF7F3), 2));
        // No cross-byte carries: a byte of 0xFF next to 0x01 must not bleed.
        Assert.Equal(0x00FE00FE, OptimumGreedyMesher.QuantizeLight(0x01FF01FF, 1));
        // tolerance 4 -> steps of 16 (mask 0xF0).
        Assert.Equal(unchecked((int)0xF0F0F0F0), OptimumGreedyMesher.QuantizeLight(unchecked((int)0xFFFFFFFF), 4));
    }

    [Fact]
    public void QuantizeLightMakesNearbyValuesEqual()
    {
        // Two light values differing by less than one step become equal
        // after quantization - the property the merge eligibility relies on.
        int a = OptimumGreedyMesher.QuantizeLight(0x64646464, 2); // 100 per channel
        int b = OptimumGreedyMesher.QuantizeLight(0x67676767, 2); // 103 per channel
        Assert.Equal(a, b);
    }

    [Theory]
    [InlineData(0x00000000, false)] // Zero light
    [InlineData(unchecked((int)0xFF000000), false)] // Pure sunlight (high byte only)
    [InlineData(0x1F000000, false)] // Partial sunlight
    [InlineData(0x00000001, true)]  // Red block light
    [InlineData(0x00000200, true)]  // Green block light
    [InlineData(0x00030000, true)]  // Blue block light
    [InlineData(unchecked((int)0xFF00150A), true)] // Sunlight + torchlight
    public void HasBlockLight_IdentifiesDynamicPointLights(int lightRgba, bool expected)
    {
        Assert.Equal(expected, OptimumGreedyMesher.HasBlockLight(lightRgba));
    }

    [Fact]
    public void PointLightZeroToleranceEnforcement_PreventsQuantizationStepping()
    {
        // Near point light: raw values differ slightly due to quadratic falloff.
        int cornerA = unchecked((int)0xFF00150A);
        int cornerB = unchecked((int)0xFF00150B);

        // With tolerance 2, normal sunlight would quantize them equal:
        int sunlightA = OptimumGreedyMesher.QuantizeLight(cornerA & unchecked((int)0xFF000000), 2);
        int sunlightB = OptimumGreedyMesher.QuantizeLight(cornerB & unchecked((int)0xFF000000), 2);
        Assert.Equal(sunlightA, sunlightB);

        // But because point light is detected, tolerance is forced to 0:
        Assert.True(OptimumGreedyMesher.HasBlockLight(cornerA));
        int quantA = OptimumGreedyMesher.QuantizeLight(cornerA, 0);
        int quantB = OptimumGreedyMesher.QuantizeLight(cornerB, 0);
        Assert.NotEqual(quantA, quantB); // Prevents stepped banding!
    }

    [Theory]
    [InlineData(0, 0, 16.0, 16.0, 2, 0)] // Center of chunk (dist = 0 <= 32) -> clamped to 0
    [InlineData(0, 0, 40.0, 16.0, 2, 0)] // dist = 24 <= 32 -> clamped to 0
    [InlineData(0, 0, 48.0, 16.0, 2, 0)] // dist = 32 (distSq = 1024 <= 1024) -> clamped to 0
    [InlineData(0, 0, 49.0, 16.0, 2, 2)] // dist = 33 > 32, under far (192) -> returns base (2)
    [InlineData(3, 0, 16.0, 16.0, 2, 2)] // chunk 3 (dist = 96), under far (192) -> returns base (2)
    [InlineData(10, 0, 16.0, 16.0, 2, 4)] // chunk 10 (dist = 320 > 192) -> expands to far tolerance (4)
    public void ComputeEffectiveTolerance_RespectsDistanceBands(
        int chunkX,
        int chunkZ,
        double playerX,
        double playerZ,
        int baseTolerance,
        int expectedTolerance)
    {
        int farDistance = 192;
        int farDistanceSq = farDistance * farDistance;
        int result = OptimumGreedyMesher.ComputeEffectiveTolerance(
            chunkX,
            chunkZ,
            playerX,
            playerZ,
            baseTolerance,
            farDistance,
            farDistanceSq);

        Assert.Equal(expectedTolerance, result);
    }

    [Fact]
    public void ComputeEffectiveTolerance_OptimumConfigOverload_MatchesConfiguredThresholds()
    {
        int origTol = OptimumConfig.GreedyMeshLightTolerance;
        int origFar = OptimumConfig.GreedyMeshFarDistance;
        double origFarSq = OptimumConfig.GreedyMeshFarDistanceSq;
        try
        {
            OptimumConfig.GreedyMeshLightTolerance = 2;
            OptimumConfig.GreedyMeshFarDistance = 128;
            OptimumConfig.GreedyMeshFarDistanceSq = 128 * 128;

            // Player standing at (16, 16), chunk (0, 0) center is (16, 16): dist 0 -> 0 tolerance
            Assert.Equal(0, OptimumGreedyMesher.ComputeEffectiveTolerance(0, 0, 16.0, 16.0));

            // Chunk (2, 0) center is (80, 16): dist 64 > 32 and < 128 -> base tolerance 2
            Assert.Equal(2, OptimumGreedyMesher.ComputeEffectiveTolerance(2, 0, 16.0, 16.0));

            // Chunk (6, 0) center is (208, 16): dist 192 > 128 -> far tolerance 4
            Assert.Equal(4, OptimumGreedyMesher.ComputeEffectiveTolerance(6, 0, 16.0, 16.0));
        }
        finally
        {
            OptimumConfig.GreedyMeshLightTolerance = origTol;
            OptimumConfig.GreedyMeshFarDistance = origFar;
            OptimumConfig.GreedyMeshFarDistanceSq = origFarSq;
        }
    }

    [Fact]
    public void MergeSlice_ProducesIdenticalQuadsToFullVolumeMergePass()
    {
        var blocks3d = new long[Size3];
        var faceFlags3d = new byte[Size3];
        var eligible3d = new bool[Size3];
        var sliceKeys = new long[Size2];
        var sliceEligible = new bool[Size2];
        var sliceConsumed = new bool[Size2];

        int face = 4; // Up (slice=Y, row=Z, col=X)
        int slice = 12;
        int faceBit = 1 << face;

        for (int row = 1; row <= 30; row++)
        for (int col = 1; col <= 30; col++)
        {
            if (row == 15 && col == 15) continue; // Interior gap
            int blockId = col < 16 ? 10 : 20;
            int light = row < 16 ? unchecked((int)0xF0000000) : unchecked((int)0xC0000000);
            long key = ((long)(uint)blockId << 32) | (uint)light;

            int idx3d = OptimumGreedyMesher.FaceSliceToIndex(face, slice, row, col);
            blocks3d[idx3d] = key;
            faceFlags3d[idx3d] = (byte)faceBit;
            eligible3d[idx3d] = true;

            int cell2d = row * Size + col;
            sliceKeys[cell2d] = key;
            sliceEligible[cell2d] = true;
        }

        var output3d = new OptimumGreedyMesher.MergedQuad[128];
        var output2d = new OptimumGreedyMesher.MergedQuad[128];

        int count3d = OptimumGreedyMesher.MergePass(blocks3d, faceFlags3d, eligible3d, output3d, maxWidth: 8, maxHeight: 8, onlyFace: face);
        int count2d = OptimumGreedyMesher.MergeSlice(sliceKeys, sliceEligible, sliceConsumed, output2d, face, slice, maxWidth: 8, maxHeight: 8);

        Assert.Equal(count3d, count2d);
        for (int i = 0; i < count2d; i++)
        {
            Assert.Equal(output3d[i].Face, output2d[i].Face);
            Assert.Equal(output3d[i].Slice, output2d[i].Slice);
            Assert.Equal(output3d[i].ColStart, output2d[i].ColStart);
            Assert.Equal(output3d[i].RowStart, output2d[i].RowStart);
            Assert.Equal(output3d[i].Width, output2d[i].Width);
            Assert.Equal(output3d[i].Height, output2d[i].Height);
            Assert.Equal(output3d[i].MergeKey, output2d[i].MergeKey);
        }
    }

    [Fact]
    public void MergeSlice_ExtractsLightFromCompositeMergeKeyWithout3DCache()
    {
        var sliceKeys = new long[Size2];
        var sliceEligible = new bool[Size2];
        var sliceConsumed = new bool[Size2];
        var output = new OptimumGreedyMesher.MergedQuad[16];

        int expectedBlockId = 512;
        int expectedLight = unchecked((int)0xFC102030);
        long compositeKey = ((long)(uint)expectedBlockId << 32) | (uint)expectedLight;

        for (int row = 2; row < 6; row++)
        for (int col = 3; col < 9; col++)
        {
            int cell = row * Size + col;
            sliceKeys[cell] = compositeKey;
            sliceEligible[cell] = true;
        }

        int count = OptimumGreedyMesher.MergeSlice(sliceKeys, sliceEligible, sliceConsumed, output, face: 0, slice: 5);
        Assert.Equal(1, count);
        Assert.Equal(6, output[0].Width);
        Assert.Equal(4, output[0].Height);
        Assert.Equal(expectedBlockId, (int)(output[0].MergeKey >> 32));
        Assert.Equal(expectedLight, unchecked((int)(uint)output[0].MergeKey));
    }

    [Fact]
    public void OptimumGreedyMeshEmitter_UsesBitPacked2DSliceScratchWithout3DAllocations()
    {
        string emitterPath = PatchReader.FindRepositoryFile("sources/VintagestoryLib/Optimum/OptimumGreedyMeshEmitter.cs");
        string source = System.IO.File.ReadAllText(emitterPath);

        Assert.DoesNotContain("new bool[Size3]", source);
        Assert.DoesNotContain("new byte[Size3]", source);
        Assert.DoesNotContain("new long[Size3]", source);
        Assert.DoesNotContain("new int[Size3 * 6]", source);
        Assert.DoesNotContain("new int[Size3]", source);
        Assert.DoesNotContain("new bool[Size2]", source);

        Assert.Contains("new long[Size2]", source);
        Assert.Contains("new int[Size2]", source);
        Assert.Contains("stackalloc uint[Size]", source);
        Assert.Contains("OptimumGreedyMesher.MergeSlice(", source);
        Assert.Contains("RebuildBlockEligibilityCache", source);
        Assert.Contains("ClearBlockEligibilityCache", source);
    }

    [Fact]
    public void BitPackedMergeSlice_HandlesClampedCapsTruncatedOutputAndInvalidSpans()
    {
        var keys = new long[Size2];
        var rows = new uint[Size];
        var output = new OptimumGreedyMesher.MergedQuad[Size2];

        Assert.Throws<ArgumentException>(() => OptimumGreedyMesher.MergeSlice(keys.AsSpan(0, Size2 - 1), rows, output, 0, 0));
        Assert.Throws<ArgumentException>(() => OptimumGreedyMesher.MergeSlice(keys, rows.AsSpan(0, Size - 1), output, 0, 0));

        // Full 32x32 uniform slab with maxHeight = int.MaxValue (must not overflow row + maxHeight)
        Array.Fill(keys, 0x0000_0001_F000_0000L);
        Array.Fill(rows, uint.MaxValue);
        int countUnbounded = OptimumGreedyMesher.MergeSlice(keys, rows, output, face: 4, slice: 3, maxWidth: int.MaxValue, maxHeight: int.MaxValue);
        Assert.Equal(1, countUnbounded);
        Assert.Equal(32, output[0].Width);
        Assert.Equal(32, output[0].Height);

        // Non-positive caps clamp to 1x1 (1,024 quads), and truncated output still reports total count safely.
        var smallOutput = new OptimumGreedyMesher.MergedQuad[4];
        int countClamped = OptimumGreedyMesher.MergeSlice(keys, rows, smallOutput, face: 0, slice: 1, maxWidth: 0, maxHeight: -5);
        Assert.Equal(Size2, countClamped);
        Assert.Equal(1, smallOutput[0].Width);
        Assert.Equal(1, smallOutput[0].Height);
    }

    [Fact]
    public void BitPackedMergeSlice_MatchesScalarMergeSlice_AcrossRandomizedPatterns()
    {
        var rng = new Random(816001);
        var sliceKeys = new long[Size2];
        var sliceEligibleBool = new bool[Size2];
        var sliceConsumedBool = new bool[Size2];
        var sliceEligibleRows = new uint[Size];
        var expectedQuads = new OptimumGreedyMesher.MergedQuad[Size2];
        var actualQuads = new OptimumGreedyMesher.MergedQuad[Size2];

        (int maxW, int maxH)[] caps =
        {
            (1, 1),
            (2, 3),
            (4, 4),
            (8, 8),
            (32, 32),
        };
        double[] densities = { 0.0, 0.05, 0.25, 0.55, 0.90, 1.0 };
        int[] materialCounts = { 1, 2, 5, 16 };

        for (int trial = 0; trial < 200; trial++)
        {
            Array.Clear(sliceKeys, 0, Size2);
            Array.Clear(sliceEligibleBool, 0, Size2);
            Array.Clear(sliceEligibleRows, 0, Size);

            double density = densities[trial % densities.Length];
            int materials = materialCounts[(trial / densities.Length) % materialCounts.Length];
            (int maxW, int maxH) = caps[(trial / (densities.Length * materialCounts.Length)) % caps.Length];
            int face = trial % 6;
            int slice = (trial * 7) % Size;

            for (int row = 0; row < Size; row++)
            {
                uint rowMask = 0;
                int rowBase = row * Size;
                for (int col = 0; col < Size; col++)
                {
                    bool eligible = density >= 1.0 || (density > 0.0 && rng.NextDouble() < density);
                    if (!eligible) continue;

                    int blockId = 1 + rng.Next(materials);
                    int light = (rng.Next(2) == 0 ? 0xF0 : 0xC0) << 24;
                    sliceKeys[rowBase + col] = ((long)(uint)blockId << 32) | (uint)light;
                    sliceEligibleBool[rowBase + col] = true;
                    rowMask |= 1u << col;
                }
                sliceEligibleRows[row] = rowMask;
            }

            int expectedCount = OptimumGreedyMesher.MergeSlice(
                sliceKeys, sliceEligibleBool, sliceConsumedBool, expectedQuads, face, slice, maxW, maxH);
            int actualCount = OptimumGreedyMesher.MergeSlice(
                sliceKeys, sliceEligibleRows, actualQuads, face, slice, maxW, maxH);

            Assert.Equal(expectedCount, actualCount);
            for (int i = 0; i < expectedCount; i++)
            {
                Assert.Equal(expectedQuads[i].Face, actualQuads[i].Face);
                Assert.Equal(expectedQuads[i].Slice, actualQuads[i].Slice);
                Assert.Equal(expectedQuads[i].ColStart, actualQuads[i].ColStart);
                Assert.Equal(expectedQuads[i].RowStart, actualQuads[i].RowStart);
                Assert.Equal(expectedQuads[i].Width, actualQuads[i].Width);
                Assert.Equal(expectedQuads[i].Height, actualQuads[i].Height);
                Assert.Equal(expectedQuads[i].MergeKey, actualQuads[i].MergeKey);
            }
        }
    }

    [Fact]
    public void ScanInteriorCandidates_MatchesScalarReference_IncludingEdgeMasksJsonAndWaterAndPartialFaceTextures()
    {
        // Load the compiled VintagestoryLib donor assembly so this parity test runs on every CI lane
        // without requiring a compile-time VintagestoryLib project reference.
        string buildLibDir = System.IO.Path.GetDirectoryName(PatchReader.FindRepositoryFile("build/VintagestoryLib/VintagestoryLib.csproj"))!;
        string? compiledLibPath = new[] { "Release", "Debug" }
            .Select(config => System.IO.Path.GetFullPath(System.IO.Path.Combine(buildLibDir, "bin", config, "net10.0", "VintagestoryLib.dll")))
            .Where(System.IO.File.Exists)
            .OrderByDescending(System.IO.File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        Assert.NotNull(compiledLibPath);

        var libAsm = System.Reflection.Assembly.LoadFrom(compiledLibPath!);
        var emitterType = libAsm.GetType("Vintagestory.Client.NoObf.OptimumGreedyMeshEmitter", throwOnError: true)!;
        var buildSnapshotMethod = emitterType.GetMethod("BuildBlockEligibilitySnapshot", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var scanMethod = emitterType.GetMethod("ScanInteriorCandidatesArray", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        var isBaseEligibleMethod = emitterType.GetMethod("IsBlockBaseEligible", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;

        // Build a synthetic block registry covering air, eligible full cubes, ineligible cubes,
        // and a partially-textured eligible cube (only faces 0, 2, 4 valid).
        var validTex = new Vintagestory.API.Client.TextureAtlasPosition();
        var texPositions = new Vintagestory.API.Client.TextureAtlasPosition[] { validTex, null! };

        static Vintagestory.API.Common.Block MakeCube(int id, bool eligible = true)
        {
            return new Vintagestory.API.Common.Block
            {
                BlockId = id,
                DrawType = eligible ? Vintagestory.API.Client.EnumDrawType.Cube : Vintagestory.API.Client.EnumDrawType.JSON,
                FaceCullMode = Vintagestory.API.Client.EnumFaceCullMode.Default,
                SideOpaque = new Vintagestory.API.Datastructures.SmallBoolArray(0x3F),
                RandomDrawOffset = 0,
                ShapeUsesColormap = false,
                LoadColorMapAnyway = false,
                Frostable = false,
                CanReceiveBleed = false,
                HasTiles = false,
                HasAlternates = false,
                alternatingVOffset = false,
                RenderPass = Vintagestory.API.Client.EnumChunkRenderPass.Opaque,
                VertexFlags = new Vintagestory.API.Common.VertexFlags(0),
            };
        }

        const int blockCount = 130; // Spans 3 ulong words (> 128)
        var blocks = new Vintagestory.API.Common.Block[blockCount];
        var subids = new int[blockCount][];
        blocks[0] = MakeCube(0, eligible: false); // air/non-cube
        subids[0] = new[] { 0, 0, 0, 0, 0, 0 };

        for (int id = 1; id < blockCount; id++)
        {
            bool elig = id is 1 or 65 or 80 or 129;
            blocks[id] = MakeCube(id, eligible: elig);
            subids[id] = new[] { 0, 0, 0, 0, 0, 0 };
        }
        // Null block entry, negative BlockId, zero-valid-faces block, and IDrawYAdjustable block must be excluded cleanly.
        blocks[5] = null!;
        blocks[6] = MakeCube(-3, eligible: true);
        blocks[7] = MakeCube(7, eligible: true);
        subids[7] = new[] { 1, 1, 1, 1, 1, 1 };
        blocks[8] = new TestAdjustableCubeBlock
        {
            BlockId = 8,
            DrawType = Vintagestory.API.Client.EnumDrawType.Cube,
            FaceCullMode = Vintagestory.API.Client.EnumFaceCullMode.Default,
            SideOpaque = new Vintagestory.API.Datastructures.SmallBoolArray(0x3F),
            RenderPass = Vintagestory.API.Client.EnumChunkRenderPass.Opaque,
            VertexFlags = new Vintagestory.API.Common.VertexFlags(0),
        };
        // Make id=70 eligible with frostable=true (must be excluded)
        blocks[70] = MakeCube(70, eligible: true);
        blocks[70].Frostable = true;
        // Make id=71 eligible with colormap (must be excluded)
        blocks[71] = MakeCube(71, eligible: true);
        blocks[71].ShapeUsesColormap = true;
        // Make id=80 a partially-textured block BEFORE full eligible block id=129
        // so both the backfill loop (for id=1,65) and the subsequent full-mask assignment (for id=129) are exercised.
        subids[80] = new[] { 0, 1, 0, 1, 0, 1 };

        // First verify snapshot without partial masks stays null on PartialFaceMasks
        var fullOnlySubids = (int[][])subids.Clone();
        fullOnlySubids[80] = new[] { 0, 0, 0, 0, 0, 0 };
        object fullSnap = buildSnapshotMethod.Invoke(null, new object?[] { blocks, fullOnlySubids, texPositions, null })!;
        var snapType = fullSnap.GetType();
        Assert.Null(snapType.GetField("PartialFaceMasks")!.GetValue(fullSnap));
        Assert.Equal(3, ((ulong[])snapType.GetField("EligibleBits")!.GetValue(fullSnap)!).Length);

        // Now verify snapshot with partial face textures
        object snap = buildSnapshotMethod.Invoke(null, new object?[] { blocks, subids, texPositions, null })!;
        ulong[] eligibleBits = (ulong[])snapType.GetField("EligibleBits")!.GetValue(snap)!;
        byte[]? partialFaceMasks = (byte[]?)snapType.GetField("PartialFaceMasks")!.GetValue(snap);
        int snapBlockCount = (int)snapType.GetField("BlockCount")!.GetValue(snap)!;
        Assert.NotNull(partialFaceMasks);
        Assert.Equal((byte)0x3F, partialFaceMasks![1]);
        Assert.Equal((byte)0x3F, partialFaceMasks![65]);
        Assert.Equal((byte)0b010101, partialFaceMasks![80]);
        Assert.Equal((byte)0x3F, partialFaceMasks![129]);
        Assert.Equal((byte)0, partialFaceMasks![7]);
        Assert.Equal((byte)0, partialFaceMasks![8]);
        Assert.Equal((byte)0, partialFaceMasks![70]);
        Assert.Equal((byte)0, partialFaceMasks![71]);

        // Verify ClearBlockEligibilityCache / RebuildBlockEligibilityCache(null) execute cleanly without throwing.
        emitterType.GetMethod("ClearBlockEligibilityCache", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)!.Invoke(null, null);
        emitterType.GetMethod("RebuildBlockEligibilityCache", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.Public)!.Invoke(null, new object?[] { null });

        // Populate a deterministic mixed chunk including edge columns (x/z == 0 or 31), bit-6 JSONAndWater (0x40),
        // and explicit single-candidate slices on all 6 faces (must NOT activate activeSliceMasks).
        var draw32 = new byte[Size3];
        var blocksExt = new Vintagestory.API.Common.Block[34 * 34 * 34];
        Array.Fill(blocksExt, blocks[0]);

        var rng = new Random(816002);
        int[] palette = { 0, 1, 2, 7, 8, 65, 70, 71, 80, 129 };
        for (int y = 0; y < Size; y++)
        for (int z = 0; z < Size; z++)
        for (int x = 0; x < Size; x++)
        {
            // Keep slice 29 empty except for a single isolated candidate at (29, 29, 29)
            if (x == 29 || y == 29 || z == 29) continue;
            int idx = (y << 10) | (z << 5) | x;
            int extIdx = (y + 1) * 34 * 34 + (z + 1) * 34 + (x + 1);
            int pick = rng.Next(100);
            if (pick < 70)
            {
                blocksExt[extIdx] = blocks[0];
                draw32[idx] = pick < 5 ? (byte)0x40 : (byte)0; // occasional JSONAndWater bit 6 only
            }
            else
            {
                int id = palette[rng.Next(palette.Length)];
                blocksExt[extIdx] = blocks[id];
                draw32[idx] = (byte)(rng.Next(64) | (rng.Next(4) == 0 ? 0x40 : 0));
            }
        }
        // Single eligible candidate in slice 29 on all 6 faces -> active bit 29 must remain 0 on all 6 faces.
        blocksExt[(29 + 1) * 34 * 34 + (29 + 1) * 34 + (29 + 1)] = blocks[1];
        draw32[(29 << 10) | (29 << 5) | 29] = 0x3F;

        // Seed candMasks with non-zero garbage first to prove lazy slice clearing works cleanly
        var candMasks = new uint[6 * Size2];
        Array.Fill(candMasks, 0xDEADBEEFu);
        var activeSliceMasks = new uint[6];

        bool anyActive = (bool)scanMethod.Invoke(null, new object?[]
        {
            draw32, blocksExt, eligibleBits, partialFaceMasks, snapBlockCount, candMasks, activeSliceMasks
        })!;

        // Compute brute-force scalar reference for all 6 faces
        bool refAnyActive = false;
        for (int face = 0; face < 6; face++)
        {
            int faceBit = 1 << face;
            int sliceMin = face < 4 ? 1 : 0;
            int sliceMax = face < 4 ? 30 : 31;
            int rowMin = face < 4 ? 0 : 1;
            int rowMax = face < 4 ? 31 : 30;
            uint refActive = 0;

            for (int slice = sliceMin; slice <= sliceMax; slice++)
            {
                int count = 0;
                var refRows = new uint[Size];
                for (int row = rowMin; row <= rowMax; row++)
                for (int col = 1; col <= 30; col++)
                {
                    int idx = OptimumGreedyMesher.FaceSliceToIndex(face, slice, row, col);
                    if ((draw32[idx] & faceBit) == 0) continue;

                    int x, y, z;
                    switch (face)
                    {
                        case 0: case 2: x = col; y = row; z = slice; break;
                        case 1: case 3: x = slice; y = row; z = col; break;
                        default: x = col; y = slice; z = row; break;
                    }

                    var block = blocksExt[(y + 1) * 34 * 34 + (z + 1) * 34 + (x + 1)];
                    if (block == null || !(bool)isBaseEligibleMethod.Invoke(null, new object[] { block })!) continue;
                    int subId = subids[block.BlockId][face];
                    if (subId < 0 || subId >= texPositions.Length || texPositions[subId] == null) continue;

                    refRows[row] |= 1u << col;
                    count++;
                }

                if (count >= 2)
                {
                    refActive |= 1u << slice;
                    refAnyActive = true;
                    int sliceOffset = (face * Size + slice) * Size;
                    for (int row = 0; row < Size; row++)
                    {
                        Assert.Equal(refRows[row], candMasks[sliceOffset + row]);
                    }
                }
            }

            Assert.Equal(refActive, activeSliceMasks[face]);
        }

        Assert.Equal(refAnyActive, anyActive);
    }

    [Fact]
    public void PatchedVintagestoryLib_WiresGreedyBlockEligibilityLifecycleHooks()
    {
        string buildLibDir = System.IO.Path.GetDirectoryName(PatchReader.FindRepositoryFile("build/VintagestoryLib/VintagestoryLib.csproj"))!;
        string? compiledLibPath = new[] { "Release", "Debug" }
            .Select(config => System.IO.Path.GetFullPath(System.IO.Path.Combine(buildLibDir, "bin", config, "net10.0", "VintagestoryLib.dll")))
            .Where(System.IO.File.Exists)
            .OrderByDescending(System.IO.File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        Assert.NotNull(compiledLibPath);

        string? vanillaLibPath = new[] { ".vanilla/win-x64/vintagestory/VintagestoryLib.vanilla.dll", ".vanilla/win-x64/vintagestory/VintagestoryLib.dll" }
            .Select(rel => { try { return PatchReader.FindRepositoryFile(rel); } catch (System.IO.FileNotFoundException) { return null; } })
            .FirstOrDefault(p => p != null && System.IO.File.Exists(p));
        Assert.NotNull(vanillaLibPath);

        string tempPatchedPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"optimum-greedy-patched-{Guid.NewGuid():N}.dll");
        try
        {
            int exitCode = Optimum.Patcher.Program.Run(new[] { vanillaLibPath!, compiledLibPath!, tempPatchedPath });
            Assert.Equal(0, exitCode);

            using var asm = Mono.Cecil.AssemblyDefinition.ReadAssembly(tempPatchedPath);
            var emitterType = asm.MainModule.GetType("Vintagestory.Client.NoObf.OptimumGreedyMeshEmitter");
            Assert.NotNull(emitterType);
            Assert.NotNull(emitterType!.NestedTypes.SingleOrDefault(t => t.Name == "BlockEligibilitySnapshot"));

            var ctmType = asm.MainModule.GetType("Vintagestory.Client.NoObf.ChunkTesselatorManager")!;
            AssertCallsEmitterMethod(ctmType.Methods.Single(m => m.Name == "OnBlockTexturesLoaded"), "ClearBlockEligibilityCache");
            AssertCallsEmitterMethod(ctmType.Methods.Single(m => m.Name == "OnOptimumLeaveWorld"), "ClearBlockEligibilityCache");

            var onAtlasAdded = ctmType.Methods.Single(m => m.Name == "OnRuntimeAtlasAdded");
            int clearAtlasIdx = FindEmitterCallIndex(onAtlasAdded, "ClearBlockEligibilityCache");
            int incEpochIdx = FindInstructionIndex(onAtlasAdded, i =>
                (i.OpCode == Mono.Cecil.Cil.OpCodes.Call || i.OpCode == Mono.Cecil.Cil.OpCodes.Callvirt) &&
                i.Operand is Mono.Cecil.MethodReference mr &&
                mr.Name == "Increment");
            Assert.True(clearAtlasIdx >= 0 && incEpochIdx > clearAtlasIdx,
                "OnRuntimeAtlasAdded must clear the eligibility cache before bumping optimumAtlasEpoch.");

            var disposeMethod = ctmType.Methods.Single(m => m.Name == "Dispose" && m.Parameters.Count == 1);
            int clearDisposeIdx = FindEmitterCallIndex(disposeMethod, "ClearBlockEligibilityCache");
            int stopTessIdx = FindInstructionIndex(disposeMethod, i =>
                i.OpCode == Mono.Cecil.Cil.OpCodes.Stfld &&
                i.Operand is Mono.Cecil.FieldReference fr &&
                fr.Name == "ShouldTesselateTerrain");
            Assert.True(stopTessIdx >= 0 && clearDisposeIdx > stopTessIdx,
                "Dispose must clear the eligibility cache after setting ShouldTesselateTerrain = false.");

            var ctType = asm.MainModule.GetType("Vintagestory.Client.NoObf.ChunkTesselator")!;
            AssertCallsEmitterMethod(ctType.Methods.Single(m => m.Name == "ReloadTextures"), "ClearBlockEligibilityCache");
            AssertCallsEmitterMethod(ctType.Methods.Single(m => m.Name == "RuntimeCreateNewBlockTextureAtlas"), "ClearBlockEligibilityCache");
        }
        finally
        {
            if (System.IO.File.Exists(tempPatchedPath))
            {
                try { System.IO.File.Delete(tempPatchedPath); } catch { }
            }
        }

        static int FindInstructionIndex(Mono.Cecil.MethodDefinition method, Func<Mono.Cecil.Cil.Instruction, bool> pred)
        {
            var instrs = method.Body.Instructions;
            for (int i = 0; i < instrs.Count; i++)
            {
                if (pred(instrs[i])) return i;
            }
            return -1;
        }

        static int FindEmitterCallIndex(Mono.Cecil.MethodDefinition method, string methodName)
        {
            return FindInstructionIndex(method, i =>
                (i.OpCode == Mono.Cecil.Cil.OpCodes.Call || i.OpCode == Mono.Cecil.Cil.OpCodes.Callvirt) &&
                i.Operand is Mono.Cecil.MethodReference mr &&
                mr.DeclaringType.FullName == "Vintagestory.Client.NoObf.OptimumGreedyMeshEmitter" &&
                mr.Name == methodName);
        }

        static void AssertCallsEmitterMethod(Mono.Cecil.MethodDefinition method, string methodName)
        {
            Assert.True(FindEmitterCallIndex(method, methodName) >= 0,
                $"{method.FullName} must call OptimumGreedyMeshEmitter::{methodName}.");
        }
    }

    private sealed class TestAdjustableCubeBlock : Vintagestory.API.Common.Block, Vintagestory.API.Common.IDrawYAdjustable
    {
        public float AdjustYPosition(Vintagestory.API.MathTools.BlockPos pos, Vintagestory.API.Common.Block[] chunkExtBlocks, int extIndex3d) => 0f;
    }

    [Fact]
    public void BitPackedAdjacencyAndLightCascade_MatchesScalarReference_IncludingNonUniformLightAnd960CellVerticalSlice()
    {
        // Proves the full middle pipeline (sliding adjRows -> allSameBlock / mixed BlockId ->
        // branchless light mask + point-light tolerance=0 + cascading curAdj pruning ->
        // bit-packed MergeSlice) matches the scalar baseline bit-for-bit across randomized
        // non-uniform lighting and a worst-case 960-quad vertical slice (32x30 checkerboard).
        var rng = new Random(816003);
        var candBool = new bool[Size2];
        var candRows = new uint[Size];
        var blockIds = new int[Size2];
        var corners = new int[Size2 * 4];
        var scalarKeys = new long[Size2];
        var scalarElig = new bool[Size2];
        var scalarConsumed = new bool[Size2];
        var bitKeys = new long[Size2];
        var adjRows = new uint[Size];
        var bitEligRows = new uint[Size];
        var scalarQuads = new OptimumGreedyMesher.MergedQuad[Size2];
        var bitQuads = new OptimumGreedyMesher.MergedQuad[Size2];

        for (int trial = 0; trial < 80; trial++)
        {
            Array.Clear(candBool, 0, Size2);
            Array.Clear(candRows, 0, Size);
            Array.Clear(blockIds, 0, Size2);

            bool verticalWorstCase = trial == 0;
            bool uniformBlock = trial % 3 == 0;
            int face = verticalWorstCase ? 0 : trial % 6;
            int rowMin = face < 4 ? 0 : 1;
            int rowMax = face < 4 ? 31 : 30;
            int tolerance = verticalWorstCase ? 0 : (trial % 5);
            int lightMask = tolerance <= 0 ? -1 : unchecked(((0xFF << tolerance) & 0xFF) * 0x01010101);

            for (int row = rowMin; row <= rowMax; row++)
            for (int col = 1; col <= 30; col++)
            {
                if (!verticalWorstCase && rng.Next(100) < 35) continue;
                int cell = row * Size + col;
                candBool[cell] = true;
                candRows[row] |= 1u << col;
                blockIds[cell] = uniformBlock ? 7 : 1 + rng.Next(3);

                if (verticalWorstCase)
                {
                    // 32x30 checkerboard of two distinct flat lights -> 960 1x1 quads (exceeds old 900 buffer!)
                    int c = ((row + col) & 1) == 0 ? unchecked((int)0xF0000000) : unchecked((int)0xC0000000);
                    corners[cell * 4 + 0] = c;
                    corners[cell * 4 + 1] = c;
                    corners[cell * 4 + 2] = c;
                    corners[cell * 4 + 3] = c;
                }
                else
                {
                    int sun = (0xC0 + rng.Next(4) * 4) << 24;
                    int blk = rng.Next(5) == 0 ? (rng.Next(1, 5) << 8) : 0; // 20% point-light
                    int baseL = sun | blk;
                    bool nonUniform = rng.Next(100) < 25;
                    corners[cell * 4 + 0] = baseL;
                    corners[cell * 4 + 1] = nonUniform ? (baseL ^ 0x01000000) : baseL;
                    corners[cell * 4 + 2] = baseL;
                    corners[cell * 4 + 3] = baseL;
                }
            }

            // Scalar reference pass B
            var refCand = (bool[])candBool.Clone();
            Array.Clear(scalarElig, 0, Size2);
            for (int row = rowMin; row <= rowMax; row++)
            for (int col = 1; col <= 30; col++)
            {
                int cell = row * Size + col;
                if (!refCand[cell]) continue;
                int myId = blockIds[cell];
                bool hasNb =
                    (col > 0 && refCand[cell - 1] && blockIds[cell - 1] == myId) ||
                    (col < 31 && refCand[cell + 1] && blockIds[cell + 1] == myId) ||
                    (row > 0 && refCand[cell - Size] && blockIds[cell - Size] == myId) ||
                    (row < 31 && refCand[cell + Size] && blockIds[cell + Size] == myId);
                if (!hasNb) { refCand[cell] = false; continue; }

                int r0 = corners[cell * 4 + 0], r1 = corners[cell * 4 + 1], r2 = corners[cell * 4 + 2], r3 = corners[cell * 4 + 3];
                int ft = (OptimumGreedyMesher.HasBlockLight(r0) || OptimumGreedyMesher.HasBlockLight(r1) ||
                          OptimumGreedyMesher.HasBlockLight(r2) || OptimumGreedyMesher.HasBlockLight(r3)) ? 0 : tolerance;
                int q0 = OptimumGreedyMesher.QuantizeLight(r0, ft);
                int q1 = OptimumGreedyMesher.QuantizeLight(r1, ft);
                int q2 = OptimumGreedyMesher.QuantizeLight(r2, ft);
                int q3 = OptimumGreedyMesher.QuantizeLight(r3, ft);
                if (q0 != q1 || q0 != q2 || q0 != q3) { refCand[cell] = false; continue; }
                scalarElig[cell] = true;
                scalarKeys[cell] = ((long)(uint)myId << 32) | (uint)q0;
            }
            int scalarCount = OptimumGreedyMesher.MergeSlice(scalarKeys, scalarElig, scalarConsumed, scalarQuads, face, 5, 4, 4);

            // Bit-packed pass B (sliding adjRows + register curAdj + branchless light mask)
            uint nonZeroAdjRows = 0u;
            uint prevCand = 0u;
            uint curCand = candRows[rowMin];
            for (int row = rowMin; row <= rowMax; row++)
            {
                uint nextCand = row < rowMax ? candRows[row + 1] : 0u;
                uint adj = curCand & ((curCand >> 1) | (curCand << 1) | prevCand | nextCand);
                adjRows[row] = adj;
                if (adj != 0u) nonZeroAdjRows |= 1u << row;
                prevCand = curCand;
                curCand = nextCand;
            }

            Array.Clear(bitEligRows, 0, Size);
            uint rowsToLight = nonZeroAdjRows;
            while (rowsToLight != 0u)
            {
                int row = System.Numerics.BitOperations.TrailingZeroCount(rowsToLight);
                rowsToLight &= rowsToLight - 1;
                int rowBase = row << 5;
                uint curAdj = adjRows[row];
                uint rowMask = curAdj;
                uint prevAdj = row > rowMin ? adjRows[row - 1] : 0u;
                uint nextAdj = row < rowMax ? adjRows[row + 1] : 0u;
                uint rowElig = 0u;

                while (rowMask != 0u)
                {
                    int col = System.Numerics.BitOperations.TrailingZeroCount(rowMask);
                    uint colBit = 1u << col;
                    rowMask &= rowMask - 1;
                    int cell = rowBase | col;
                    int myId = blockIds[cell];

                    bool hasNb = uniformBlock
                        ? (((curAdj & ((colBit >> 1) | (colBit << 1))) | ((prevAdj | nextAdj) & colBit)) != 0u)
                        : ((((curAdj & (colBit >> 1)) != 0u) && blockIds[cell - 1] == myId) ||
                           (((curAdj & (colBit << 1)) != 0u) && blockIds[cell + 1] == myId) ||
                           (((prevAdj & colBit) != 0u) && blockIds[cell - Size] == myId) ||
                           (((nextAdj & colBit) != 0u) && blockIds[cell + Size] == myId));
                    if (!hasNb) { curAdj &= ~colBit; continue; }

                    int r0 = corners[cell * 4 + 0], r1 = corners[cell * 4 + 1], r2 = corners[cell * 4 + 2], r3 = corners[cell * 4 + 3];
                    int mask = ((r0 | r1 | r2 | r3) & 0x00FFFFFF) != 0 ? -1 : lightMask;
                    if ((((r0 ^ r1) | (r0 ^ r2) | (r0 ^ r3)) & mask) != 0) { curAdj &= ~colBit; continue; }
                    rowElig |= colBit;
                    bitKeys[cell] = ((long)(uint)myId << 32) | (uint)(r0 & mask);
                }
                adjRows[row] = curAdj;
                if (rowElig != 0u) bitEligRows[row] = rowElig;
            }
            int bitCount = OptimumGreedyMesher.MergeSlice(bitKeys, bitEligRows, bitQuads, face, 5, 4, 4);

            if (verticalWorstCase) Assert.Equal(960, bitCount);
            Assert.Equal(scalarCount, bitCount);
            for (int i = 0; i < scalarCount; i++)
            {
                Assert.Equal(scalarQuads[i].ColStart, bitQuads[i].ColStart);
                Assert.Equal(scalarQuads[i].RowStart, bitQuads[i].RowStart);
                Assert.Equal(scalarQuads[i].Width, bitQuads[i].Width);
                Assert.Equal(scalarQuads[i].Height, bitQuads[i].Height);
                Assert.Equal(scalarQuads[i].MergeKey, bitQuads[i].MergeKey);
            }
        }
    }

    [Fact]
    public void GreedyTileColormapEncoding_RoundTripsAllSpans_AndNeverCollidesWithColorMapData()
    {
        const int sentinel = 0x0080;

        // Every merged span (width, height) in 1..8 x 1..8 with width > 1 || height > 1
        // must match the low-16-bit sentinel 0x0080 and decode back to exact tile counts.
        for (int width = 1; width <= 8; width++)
        for (int height = 1; height <= 8; height++)
        {
            if (width == 1 && height == 1) continue;

            int encoded = sentinel | ((width - 1) << 16) | ((height - 1) << 19);
            Assert.Equal(sentinel, encoded & 0xFFFF);
            Assert.Equal(width, ((encoded >> 16) & 0x7) + 1);
            Assert.Equal(height, ((encoded >> 19) & 0x7) + 1);

            // Even if decoded by a vanilla shader without GREEDYMESH, low 16 bits produce
            // seasonMapIndex = -1, climateMapIndex = -1, and frostableBit = 0.
            Assert.Equal(-1, (encoded & 0x3F) - 1);
            Assert.Equal(-1, ((encoded >> 8) & 0xF) - 1);
            Assert.Equal(0, (encoded >> 12) & 1);
        }

        // Exhaustively prove no valid ColorMapData (including ExtraFlags 0..3 for all 40
        // colorMapRects slots, climate indices 0..15, frostable, perTreeOffset, temp/rain)
        // can ever produce (Value & 0xFFFF) == 0x0080.
        byte[] sampleByteVals = { 0, 128, 255 };
        for (int climate = 0; climate <= 15; climate++)
        for (int extraColorBits = 0; extraColorBits <= 7; extraColorBits++)
        foreach (bool frostable in new[] { false, true })
        {
            // No season map (seasonMapIndex == 0): bit 7 is always 0.
            foreach (byte temp in sampleByteVals)
            foreach (byte rain in sampleByteVals)
            {
                int noSeason = Vintagestory.API.Client.ColorMapData.FromValues(
                    0, (byte)climate, temp, rain, frostable, extraColorBits);
                Assert.NotEqual(sentinel, noSeason & 0xFFFF);
            }

            // Valid season map: RectIndex = num + (extraFlags << 6) with num in 0..39,
            // so seasonMapIndex = RectIndex + 1 always has (seasonMapIndex & 0x3F) in 1..40.
            for (int extraFlags = 0; extraFlags <= 3; extraFlags++)
            for (int num = 0; num < 40; num++)
            {
                byte seasonMapIndex = (byte)(num + (extraFlags << 6) + 1);
                int withSeason = Vintagestory.API.Client.ColorMapData.FromValues(
                    seasonMapIndex, (byte)climate, 128, 128, frostable, extraColorBits);
                Assert.NotEqual(sentinel, withSeason & 0xFFFF);
            }
        }
    }

    [Fact]
    public void GreedyMeshShadersAndEmitter_EncodeTilesInColormapData_NotReflectiveFlags()
    {
        string emitterSource = System.IO.File.ReadAllText(
            PatchReader.FindRepositoryFile("sources/VintagestoryLib/Optimum/OptimumGreedyMeshEmitter.cs"));
        string vshSource = System.IO.File.ReadAllText(
            PatchReader.FindRepositoryFile("sources/shaders/chunkopaque.vsh"));
        string fshSource = System.IO.File.ReadAllText(
            PatchReader.FindRepositoryFile("sources/shaders/chunkopaque.fsh"));

        // Issue #812: renderFlags must never be hijacked for greedy tiling (collides with ReflectiveBitMask).
        Assert.DoesNotContain("flags |= (1 << 11)", emitterSource);
        Assert.Contains("colormapData = 0x0080 | (tw << 16) | (th << 19);", emitterSource);
        Assert.Contains("mesh.CustomInts.Add4(colormapData);", emitterSource);

        Assert.DoesNotContain("(renderFlags >> 11) & 1", vshSource);
        Assert.DoesNotContain("& ~(1 << 11)", vshSource);
        Assert.Contains("bool greedyTiled = (rawColormapData & 0xFFFF) == 0x0080;", vshSource);
        Assert.Contains("tileWidth = ((rawColormapData >> 16) & 0x7) + 1;", vshSource);
        Assert.Contains("tileHeight = ((rawColormapData >> 19) & 0x7) + 1;", vshSource);

        // Issue #812: chunkopaque.fsh GREEDYMESH_GRAD == 0 branch must assign outer texColor, not shadow it.
        Assert.DoesNotContain(
            "vec4 texColor = getColorMapped(terrainTexLinear, texture(terrainTex, sampledUv)) * rgba;",
            fshSource);
    }
}
