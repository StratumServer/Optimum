#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Vintagestory.API.Client;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// Issue #833: the rotated mesh caches used by the runtime-patched anvil, bucket, lantern, container
/// and clutter block entities must return exactly what vanilla's Clone().Rotate(...) returned, reuse it
/// only while the source mesh and angles are unchanged, and never pair a mesh with another angle.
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

    private static MeshData CreateMesh(float offset = 0f)
    {
        var mesh = new MeshData(4, 6, withNormals: false, withUv: true, withRgba: true, withFlags: true);
        mesh.AddVertexWithFlags(0.1f + offset, 0f, 0.2f, 0f, 0f, -1, 0);
        mesh.AddVertexWithFlags(0.9f, 0f, 0.2f + offset, 1f, 0f, -1, 0);
        mesh.AddVertexWithFlags(0.9f, 0.75f, 0.8f, 1f, 1f, -1, 0);
        mesh.AddVertexWithFlags(0.1f, 0.75f, 0.8f, 0f, 1f, -1, 0);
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
