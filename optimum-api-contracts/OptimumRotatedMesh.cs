using System.Collections.Generic;
using System.Threading;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace Vintagestory.API.Config;

/// <summary>
/// Issue #833: rotated block meshes that the official mods rebuilt with <c>Clone().Rotate(...)</c>
/// on every tessellation (anvil, bucket, lantern, container) or once per block entity load (clutter),
/// although the source mesh and the angle rarely change.
/// </summary>
/// <remarks>
/// The returned meshes are shared: by later tessellations of the same block entity, and for clutter
/// by every block entity with the same base mesh and angles. Callers must not modify them. The
/// terrain mesher copies the data it receives, as vanilla already relies on when it passes shared
/// cached meshes straight to <c>AddMeshData</c>.
/// </remarks>
public sealed class OptimumRotatedMesh
{
    private readonly MeshData source;
    private readonly float angleY;
    private readonly MeshData mesh;

    private OptimumRotatedMesh(MeshData source, float angleY, MeshData mesh)
    {
        this.source = source;
        this.angleY = angleY;
        this.mesh = mesh;
    }

    /// <summary>
    /// Returns <paramref name="source"/> rotated by <paramref name="angleY"/> radians around the block
    /// center, as <c>source.Clone().Rotate(0, angleY, 0)</c>, reusing the copy in <paramref name="cache"/>
    /// while the source mesh instance and the angle are unchanged. Any new source mesh or angle, from
    /// placement, <c>OnTransformed</c> or a tree sync, builds a new copy. One holder replaces the cache
    /// atomically, so a concurrent tessellation never pairs a mesh with another angle.
    /// </summary>
    public static MeshData RotateY(ref OptimumRotatedMesh? cache, MeshData source, float angleY)
    {
        if (angleY == 0f)
        {
            return source;
        }

        OptimumRotatedMesh? cached = Volatile.Read(ref cache);
        if (cached != null && ReferenceEquals(cached.source, source) && cached.angleY == angleY)
        {
            return cached.mesh;
        }

        MeshData rotated = source.Clone().Rotate(0f, angleY, 0f);
        Volatile.Write(ref cache, new OptimumRotatedMesh(source, angleY, rotated));
        return rotated;
    }

    /// <summary>
    /// Returns <paramref name="baseMesh"/> rotated around <paramref name="origin"/>, as
    /// <c>baseMesh.Clone().Rotate(origin, radX, radY, radZ)</c>, sharing one copy per base mesh instance
    /// and angle triple in <paramref name="cache"/>. Placement snaps the angles to fixed steps, so the
    /// cache holds a few entries per type. It is created on first use and lives as long as its owner.
    /// </summary>
    public static MeshData GetOrCreateShared(ref Dictionary<(MeshData, float, float, float), MeshData>? cache, MeshData baseMesh, Vec3f origin, float radX, float radY, float radZ)
    {
        if (radX == 0f && radY == 0f && radZ == 0f)
        {
            return baseMesh;
        }

        Dictionary<(MeshData, float, float, float), MeshData> dict = Volatile.Read(ref cache)
            ?? Interlocked.CompareExchange(ref cache, new Dictionary<(MeshData, float, float, float), MeshData>(), null)
            ?? cache!;
        var key = (baseMesh, radX, radY, radZ);
        lock (dict)
        {
            if (dict.TryGetValue(key, out MeshData? shared))
            {
                return shared;
            }
        }

        MeshData rotated = baseMesh.Clone().Rotate(origin, radX, radY, radZ);
        lock (dict)
        {
            if (dict.TryGetValue(key, out MeshData? shared))
            {
                return shared;
            }
            dict[key] = rotated;
            return rotated;
        }
    }
}
