using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Vintagestory.API.Client;
using Vintagestory.API.MathTools;

namespace Vintagestory.API.Config;

/// <summary>
/// Issue #833: block meshes that the official mods rebuilt with <c>Clone().Rotate(...)</c> (anvil,
/// bucket, lantern, container, watering can, sign post, idle quern top) or <c>Clone()</c> plus
/// <c>ClearWindFlags()</c> (plant under a roof) on every tessellation, or once per block entity load
/// (clutter), although the source mesh and the angle rarely change.
/// </summary>
/// <remarks>
/// The returned meshes are shared: by later tessellations of the same block entity, and by every block
/// entity with the same source mesh instance and transform, such as lanterns or containers of one variant
/// that read their mesh from a shared cache. Callers must not modify them. The terrain mesher copies the
/// data it receives, as vanilla already relies on when it passes shared cached meshes straight to
/// <c>AddMeshData</c>.
/// </remarks>
public sealed class OptimumRotatedMesh
{
    private readonly MeshData source;
    private readonly Transform transform;
    private readonly MeshData mesh;

    private OptimumRotatedMesh(MeshData source, Transform transform, MeshData mesh)
    {
        this.source = source;
        this.transform = transform;
        this.mesh = mesh;
    }

    /// <summary>One transform of a source mesh. A rotation is applied first, then the vertical offset.</summary>
    private readonly record struct Transform(float AngleY, float OffsetY, bool ClearWind);

    /// <summary>
    /// The copies made of each source mesh, held weakly in both directions: an entry lives as long as its
    /// source, and a copy only while some block entity still holds it. Block entities that share a source
    /// therefore share one copy per transform, and a copy left behind by a turned or removed block entity
    /// is collected.
    /// </summary>
    private static readonly ConditionalWeakTable<MeshData, Copies> SharedCopies = new();

    private sealed class Copies : Dictionary<Transform, WeakReference<MeshData>>
    {
    }

    /// <summary>
    /// Returns <paramref name="source"/> rotated by <paramref name="angleY"/> radians around the block
    /// center, as <c>source.Clone().Rotate(0, angleY, 0)</c>, reusing the copy in <paramref name="cache"/>
    /// while the source mesh instance and the angle are unchanged. Any new source mesh or angle, from
    /// placement, <c>OnTransformed</c> or a tree sync, looks up or builds another copy. One holder replaces
    /// the cache atomically, so a concurrent tessellation never pairs a mesh with another angle.
    /// </summary>
    public static MeshData RotateY(ref OptimumRotatedMesh? cache, MeshData source, float angleY)
    {
        if (angleY == 0f)
        {
            return source;
        }

        return Get(ref cache, source, new Transform(angleY, 0f, false));
    }

    /// <summary>
    /// As <see cref="RotateY(ref OptimumRotatedMesh?, MeshData, float)"/>, but a zero angle still returns a
    /// rotated copy, for code that called <c>source.Clone().Rotate(0, angleY, 0)</c> without checking the
    /// angle. A rotation by zero around the block center is not always bit-exact, so it is kept.
    /// </summary>
    public static MeshData RotateYCopy(ref OptimumRotatedMesh? cache, MeshData source, float angleY)
    {
        return Get(ref cache, source, new Transform(angleY, 0f, false));
    }

    /// <summary>
    /// As <see cref="RotateY(ref OptimumRotatedMesh?, MeshData, float)"/>, then moved up by
    /// <paramref name="offsetY"/>: <c>source.Clone().Rotate(0, angleY, 0).Translate(0, offsetY, 0)</c>.
    /// </summary>
    public static MeshData RotateYThenRaise(ref OptimumRotatedMesh? cache, MeshData source, float angleY, float offsetY)
    {
        return Get(ref cache, source, new Transform(angleY, offsetY, false));
    }

    /// <summary>
    /// Returns a copy of <paramref name="source"/> without wind flags, as <c>source.Clone()</c> followed by
    /// <c>ClearWindFlags()</c>, cached like <see cref="RotateY(ref OptimumRotatedMesh?, MeshData, float)"/>.
    /// </summary>
    public static MeshData WithoutWind(ref OptimumRotatedMesh? cache, MeshData source)
    {
        return Get(ref cache, source, new Transform(0f, 0f, true));
    }

    private static MeshData Get(ref OptimumRotatedMesh? cache, MeshData source, Transform transform)
    {
        OptimumRotatedMesh? cached = Volatile.Read(ref cache);
        if (cached != null && ReferenceEquals(cached.source, source) && cached.transform.Equals(transform))
        {
            return cached.mesh;
        }

        MeshData mesh = GetOrBuildShared(source, transform);
        Volatile.Write(ref cache, new OptimumRotatedMesh(source, transform, mesh));
        return mesh;
    }

    private static MeshData GetOrBuildShared(MeshData source, Transform transform)
    {
        Copies copies = SharedCopies.GetOrCreateValue(source);
        lock (copies)
        {
            if (copies.TryGetValue(transform, out WeakReference<MeshData>? weak) && weak.TryGetTarget(out MeshData? shared))
            {
                return shared;
            }
        }

        MeshData built = Build(source, transform);
        lock (copies)
        {
            if (copies.TryGetValue(transform, out WeakReference<MeshData>? weak) && weak.TryGetTarget(out MeshData? shared))
            {
                return shared;
            }

            if (copies.Count >= 4)
            {
                RemoveCollected(copies);
            }

            copies[transform] = new WeakReference<MeshData>(built);
            return built;
        }
    }

    private static MeshData Build(MeshData source, Transform transform)
    {
        MeshData copy = source.Clone();
        if (transform.ClearWind)
        {
            copy.ClearWindFlags();
            return copy;
        }

        copy.Rotate(0f, transform.AngleY, 0f);
        if (transform.OffsetY != 0f)
        {
            copy.Translate(0f, transform.OffsetY, 0f);
        }

        return copy;
    }

    private static void RemoveCollected(Copies copies)
    {
        List<Transform>? dead = null;
        foreach (KeyValuePair<Transform, WeakReference<MeshData>> entry in copies)
        {
            if (!entry.Value.TryGetTarget(out _))
            {
                (dead ??= new List<Transform>()).Add(entry.Key);
            }
        }

        if (dead != null)
        {
            foreach (Transform key in dead)
            {
                copies.Remove(key);
            }
        }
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
