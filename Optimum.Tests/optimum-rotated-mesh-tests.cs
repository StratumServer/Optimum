#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// Issue #833: the rotated mesh caches used by the runtime-patched anvil, bucket, lantern, container,
/// watering can, sign post, quern, plant container and clutter block entities must return exactly what
/// vanilla's Clone().Rotate(...) or Clone().ClearWindFlags() returned, reuse it only while the source mesh
/// and transform are unchanged, never pair a mesh with another transform, and share one copy between
/// block entities with the same source mesh without keeping copies nobody holds.
/// </summary>
public sealed class OptimumRotatedMeshTests
{
    private static readonly Vec3f Origin = new(0.5f, 0.5f, 0.5f);

    [Fact]
    public void RotateY_ZeroAngle_ReturnsTheSourceAndLeavesTheCacheEmpty()
    {
        OptimumRotatedMesh? cache = null;
        MeshData source = CreateMesh();

        Assert.Same(source, OptimumRotatedMesh.RotateY(ref cache, source, 0f));
        Assert.Null(cache);
    }

    [Fact]
    public void RotateY_MatchesVanillaCloneRotate()
    {
        OptimumRotatedMesh? cache = null;
        MeshData source = CreateMesh();
        float angle = 3f * GameMath.PI / 8f;

        MeshData rotated = OptimumRotatedMesh.RotateY(ref cache, source, angle);
        MeshData vanilla = source.Clone().Rotate(0f, angle, 0f);

        Assert.NotSame(source, rotated);
        AssertSameGeometry(vanilla, rotated);
        AssertSameGeometry(CreateMesh(), source);
    }

    [Fact]
    public void RotateY_SameSourceAndAngle_ReusesOneCopy()
    {
        OptimumRotatedMesh? cache = null;
        MeshData source = CreateMesh();

        MeshData first = OptimumRotatedMesh.RotateY(ref cache, source, GameMath.PIHALF);
        MeshData second = OptimumRotatedMesh.RotateY(ref cache, source, GameMath.PIHALF);

        Assert.Same(first, second);
    }

    [Fact]
    public void RotateY_NewAngleOrNewSource_BuildsANewCopy()
    {
        OptimumRotatedMesh? cache = null;
        MeshData source = CreateMesh();
        MeshData first = OptimumRotatedMesh.RotateY(ref cache, source, GameMath.PIHALF);

        MeshData turned = OptimumRotatedMesh.RotateY(ref cache, source, GameMath.PI);
        Assert.NotSame(first, turned);
        AssertSameGeometry(source.Clone().Rotate(0f, GameMath.PI, 0f), turned);

        MeshData regenerated = CreateMesh(offset: 0.25f);
        MeshData swapped = OptimumRotatedMesh.RotateY(ref cache, regenerated, GameMath.PI);
        Assert.NotSame(turned, swapped);
        AssertSameGeometry(regenerated.Clone().Rotate(0f, GameMath.PI, 0f), swapped);
    }

    [Fact]
    public void RotateY_BlockEntitiesWithTheSameSourceAndAngle_ShareOneCopy()
    {
        OptimumRotatedMesh? first = null;
        OptimumRotatedMesh? second = null;
        OptimumRotatedMesh? third = null;
        MeshData source = CreateMesh();

        MeshData a = OptimumRotatedMesh.RotateY(ref first, source, GameMath.PIHALF);
        MeshData b = OptimumRotatedMesh.RotateY(ref second, source, GameMath.PIHALF);
        MeshData c = OptimumRotatedMesh.RotateY(ref third, source, GameMath.PI);

        Assert.Same(a, b);
        Assert.NotSame(a, c);
        AssertSameGeometry(source.Clone().Rotate(0f, GameMath.PI, 0f), c);
    }

    [Fact]
    public void RotateY_ACopyNoBlockEntityHoldsAnyMore_IsCollected()
    {
        MeshData source = CreateMesh();
        WeakReference released = HoldAndRelease(source);

        for (int i = 0; i < 5 && released.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        Assert.False(released.IsAlive);
        OptimumRotatedMesh? cache = null;
        AssertSameGeometry(source.Clone().Rotate(0f, GameMath.PIHALF, 0f), OptimumRotatedMesh.RotateY(ref cache, source, GameMath.PIHALF));
        GC.KeepAlive(source);
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference HoldAndRelease(MeshData source)
    {
        OptimumRotatedMesh? cache = null;
        return new WeakReference(OptimumRotatedMesh.RotateY(ref cache, source, GameMath.PIHALF));
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(1.234f)]
    public void RotateYThenRaise_MatchesVanillaCloneRotateTranslateAndIsReused(float angle)
    {
        OptimumRotatedMesh? cache = null;
        MeshData source = CreateMesh();

        MeshData raised = OptimumRotatedMesh.RotateYThenRaise(ref cache, source, angle, 0.6875f);

        Assert.NotSame(source, raised);
        AssertSameGeometry(source.Clone().Rotate(0f, angle, 0f).Translate(0f, 0.6875f, 0f), raised);
        Assert.Same(raised, OptimumRotatedMesh.RotateYThenRaise(ref cache, source, angle, 0.6875f));
        Assert.NotSame(raised, OptimumRotatedMesh.RotateYThenRaise(ref cache, source, angle + 0.5f, 0.6875f));
        AssertSameGeometry(CreateMesh(), source);
    }

    [Fact]
    public void RotateYCopy_ZeroAngle_StillCopies_BecauseAZeroRotationIsNotBitExact()
    {
        MeshData source = CreateMesh();
        MeshData vanilla = source.Clone().Rotate(0f, 0f, 0f);

        // (0.1f - 0.5f) + 0.5f is 0.099999994f, so returning the source would change the vertices.
        Assert.NotEqual(source.xyz.Take(12), vanilla.xyz.Take(12));

        OptimumRotatedMesh? cache = null;
        MeshData copy = OptimumRotatedMesh.RotateYCopy(ref cache, source, 0f);
        Assert.NotSame(source, copy);
        AssertSameGeometry(vanilla, copy);
        AssertSameGeometry(CreateMesh(), source);
    }

    [Theory]
    [InlineData(0f)]
    [InlineData(22.5f * GameMath.DEG2RAD)]
    [InlineData(15f * 22.5f * GameMath.DEG2RAD)]
    public void RotateYCopy_MatchesVanillaAndIsSharedBetweenBlockEntities(float angle)
    {
        MeshData source = CreateMesh();
        OptimumRotatedMesh? first = null;
        OptimumRotatedMesh? second = null;

        MeshData a = OptimumRotatedMesh.RotateYCopy(ref first, source, angle);
        MeshData b = OptimumRotatedMesh.RotateYCopy(ref second, source, angle);

        AssertSameGeometry(source.Clone().Rotate(0f, angle, 0f), a);
        Assert.Same(a, b);
        Assert.Same(a, OptimumRotatedMesh.RotateYCopy(ref first, source, angle));
        Assert.NotSame(a, OptimumRotatedMesh.RotateYCopy(ref first, source, angle + 0.5f));
    }

    [Fact]
    public void WithoutWind_MatchesVanillaCloneClearWindFlagsAndIsReused()
    {
        OptimumRotatedMesh? cache = null;
        MeshData source = CreateMesh(windMode: 3);

        MeshData windless = OptimumRotatedMesh.WithoutWind(ref cache, source);
        MeshData vanilla = source.Clone();
        vanilla.ClearWindFlags();

        Assert.NotSame(source, windless);
        AssertSameGeometry(vanilla, windless);
        Assert.NotEqual(source.Flags.Take(4), windless.Flags.Take(4));
        Assert.Same(windless, OptimumRotatedMesh.WithoutWind(ref cache, source));

        MeshData regrown = CreateMesh(offset: 0.25f, windMode: 3);
        MeshData swapped = OptimumRotatedMesh.WithoutWind(ref cache, regrown);
        Assert.NotSame(windless, swapped);
        Assert.Equal(regrown.xyz.Take(12), swapped.xyz.Take(12));
    }

    [Fact]
    public void Transforms_OfOneSourceNeverMix()
    {
        OptimumRotatedMesh? cache = null;
        MeshData source = CreateMesh(windMode: 3);

        MeshData rotated = OptimumRotatedMesh.RotateY(ref cache, source, GameMath.PIHALF);
        MeshData raised = OptimumRotatedMesh.RotateYThenRaise(ref cache, source, GameMath.PIHALF, 0.5f);
        MeshData windless = OptimumRotatedMesh.WithoutWind(ref cache, source);

        Assert.Equal(3, new[] { rotated, raised, windless }.Distinct().Count());
        Assert.Same(rotated, OptimumRotatedMesh.RotateY(ref cache, source, GameMath.PIHALF));
    }

    [Fact]
    public void RotateY_ConcurrentBlockEntities_AllReceiveOneSharedCopy()
    {
        MeshData source = CreateMesh();
        var results = new MeshData[64];

        Parallel.For(0, results.Length, i =>
        {
            OptimumRotatedMesh? cache = null;
            results[i] = OptimumRotatedMesh.RotateY(ref cache, source, GameMath.PIHALF);
        });

        Assert.Single(results.Distinct());
    }

    [Fact]
    public void GetOrCreateShared_ZeroAngles_ReturnTheBaseMeshWithoutCreatingTheCache()
    {
        Dictionary<(MeshData, float, float, float), MeshData>? cache = null;
        MeshData baseMesh = CreateMesh();

        Assert.Same(baseMesh, OptimumRotatedMesh.GetOrCreateShared(ref cache, baseMesh, Origin, 0f, 0f, 0f));
        Assert.Null(cache);
    }

    [Fact]
    public void GetOrCreateShared_EqualKeysShareOneMeshThatMatchesVanilla()
    {
        Dictionary<(MeshData, float, float, float), MeshData>? cache = null;
        MeshData baseMesh = CreateMesh();
        float angleY = 5f * GameMath.PI / 8f;

        MeshData first = OptimumRotatedMesh.GetOrCreateShared(ref cache, baseMesh, Origin, GameMath.PIHALF, angleY, 0f);
        MeshData second = OptimumRotatedMesh.GetOrCreateShared(ref cache, baseMesh, Origin, GameMath.PIHALF, angleY, 0f);

        Assert.Same(first, second);
        AssertSameGeometry(baseMesh.Clone().Rotate(Origin, GameMath.PIHALF, angleY, 0f), first);
        Assert.Single(cache!);
    }

    [Fact]
    public void GetOrCreateShared_OtherAnglesOrBaseMeshesGetTheirOwnEntry()
    {
        Dictionary<(MeshData, float, float, float), MeshData>? cache = null;
        MeshData baseMesh = CreateMesh();
        MeshData lod2Mesh = CreateMesh(offset: 0.125f);

        MeshData a = OptimumRotatedMesh.GetOrCreateShared(ref cache, baseMesh, Origin, 0f, GameMath.PIHALF, 0f);
        MeshData b = OptimumRotatedMesh.GetOrCreateShared(ref cache, baseMesh, Origin, 0f, GameMath.PI, 0f);
        MeshData c = OptimumRotatedMesh.GetOrCreateShared(ref cache, lod2Mesh, Origin, 0f, GameMath.PIHALF, 0f);

        Assert.Equal(3, new[] { a, b, c }.Distinct().Count());
        Assert.Equal(3, cache!.Count);
    }

    [Fact]
    public void GetOrCreateShared_ConcurrentCallers_AllReceiveTheStoredMesh()
    {
        Dictionary<(MeshData, float, float, float), MeshData>? cache = null;
        MeshData baseMesh = CreateMesh();
        var results = new MeshData[64];

        Parallel.For(0, results.Length, i =>
            results[i] = OptimumRotatedMesh.GetOrCreateShared(ref cache, baseMesh, Origin, 0f, GameMath.PIHALF, 0f));

        Assert.Single(results.Distinct());
        Assert.Same(results[0], Assert.Single(cache!).Value);
    }

    private static MeshData CreateMesh(float offset = 0f, int windMode = 0)
    {
        int flags = windMode << VertexFlags.WindModeBitsPos;
        var mesh = new MeshData(4, 6, withNormals: false, withUv: true, withRgba: true, withFlags: true);
        mesh.AddVertexWithFlags(0.1f + offset, 0f, 0.2f, 0f, 0f, -1, flags);
        mesh.AddVertexWithFlags(0.9f, 0f, 0.2f + offset, 1f, 0f, -1, flags);
        mesh.AddVertexWithFlags(0.9f, 0.75f, 0.8f, 1f, 1f, -1, flags);
        mesh.AddVertexWithFlags(0.1f, 0.75f, 0.8f, 0f, 1f, -1, flags);
        foreach (int index in new[] { 0, 1, 2, 0, 2, 3 })
        {
            mesh.AddIndex(index);
        }
        return mesh;
    }

    private static void AssertSameGeometry(MeshData expected, MeshData actual)
    {
        Assert.Equal(expected.VerticesCount, actual.VerticesCount);
        Assert.Equal(expected.xyz.Take(expected.VerticesCount * 3), actual.xyz.Take(actual.VerticesCount * 3));
        Assert.Equal(expected.Flags.Take(expected.VerticesCount), actual.Flags.Take(actual.VerticesCount));
        Assert.Equal(expected.Indices.Take(expected.IndicesCount), actual.Indices.Take(actual.IndicesCount));
    }
}
