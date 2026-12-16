using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;

namespace Vintagestory.API.Config;

/// <summary>
/// Issue #817: Optional inspection contract for built-in <c>EnumRenderStage.ShadowFar</c>
/// renderers so <see cref="OptimumShadowFarReuse"/> can distinguish out-of-range, resting,
/// and actively animating shadow casters without disabling reuse globally.
/// </summary>
public interface IOptimumShadowFarActivityProbe
{
    bool TryInspectShadowFarState(
        Vec3d camPos,
        int playerDimension,
        double maxRange,
        out bool activelyAnimating,
        out ulong staticPoseStamp);
}

/// <summary>
/// Issue #608: Tracks invalidation state and camera-delta reprojection for reusing
/// the far shadow cascade (<c>EnumRenderStage.ShadowFar</c>) across stationary and
/// bounded-motion frames when <c>ShadowMapQuality &gt; 1</c>.
/// </summary>
public sealed class OptimumShadowFarReuse
{
    public const double GuardMarginBlocks = 8.0;
    public const double MaxLightTexelShift = 1.0;
    public const double MaxLightReliefLeverBlocks = 32.0;
    public const double MinLightElevationSin = 0.25;
    public const double MaxZExtendDrift = 0.5;
    public const double EntityMoveThreshold = 0.25;
    public const double FastMotionSkipThresholdSq = 0.25 * 0.25;
    public const double EntityMoveThresholdSq = EntityMoveThreshold * EntityMoveThreshold;
    public const double ChunkRangePadding = 64.0;
    public const double LargeEntityMinRadius = 3.5;

    private static readonly double[] OffsetMatrix = CreateOffsetMatrix();

    private struct EntitySnapshot
    {
        public double X;
        public double Y;
        public double Z;
    }

    private bool valid;
    private bool hasPrevObservedCam;
    private double prevObservedCamX;
    private double prevObservedCamY;
    private double prevObservedCamZ;
    private double cachedCamX;
    private double cachedCamY;
    private double cachedCamZ;
    private int cachedDimension;
    private int cachedShadowMapQuality;
    private int cachedViewportWidth;
    private int cachedViewportHeight;
    private int cachedFboId;
    private int cachedDepthTexId;
    private int cachedFboWidth;
    private int cachedFboHeight;
    private int cachedFieldOfView;
    private double cachedZNear;
    private float cachedShadowRangeFar;
    private double cachedShadowDistance;
    private double cachedMinBoxSpan;
    private double cachedShadowBoxZExtend;
    private double cachedLightDirX;
    private double cachedLightDirY;
    private double cachedLightDirZ;
    private bool cachedUsingMoon;
    private bool cachedVegSkip;
    private bool cachedChiselLod;
    private int cachedChiselDist;
    private bool cachedEntityCull;
    private int cachedEntityCullDist;
    private int cachedTerrainGen;
    private ulong cachedStaticRendererDigest;
    private int cachedStaticRendererCount;

    private readonly double[] cachedBasePv = new double[16];
    private readonly double[] scratchReprojectedPv = new double[16];
    private readonly double[] scratchToShadow = new double[16];
    private readonly Dictionary<long, EntitySnapshot> cachedEntities = new();
    private int entityMatchedCount;
    private bool entityCheckInvalidated;
    private bool hasLastPreparedTerrainGen;
    private int lastPreparedTerrainGen;
    private bool reusedSinceLastCommit;
    private OptimumShadowFarMissReason lastMissReason;

    public bool IsValid => valid;
    public float CachedShadowRangeFar => cachedShadowRangeFar;
    public OptimumShadowFarMissReason LastMissReason => lastMissReason;

    public void Invalidate()
    {
        valid = false;
        cachedEntities.Clear();
        cachedStaticRendererDigest = 0UL;
        cachedStaticRendererCount = 0;
    }

    public void ResetSession()
    {
        Invalidate();
        hasPrevObservedCam = false;
        prevObservedCamX = 0.0;
        prevObservedCamY = 0.0;
        prevObservedCamZ = 0.0;
        hasLastPreparedTerrainGen = false;
        lastPreparedTerrainGen = 0;
        reusedSinceLastCommit = false;
        lastMissReason = OptimumShadowFarMissReason.None;
    }

    /// <summary>
    /// Tracks frame-to-frame camera motion so continuous high-speed movement (e.g. flight)
    /// does not pay guard-margin shadow frustum inflation or entity snapshot churn when
    /// cross-frame reuse cannot hit.
    /// </summary>
    public bool UpdateMotionAndShouldPrepareReuse(double camX, double camY, double camZ)
    {
        if (!hasPrevObservedCam)
        {
            hasPrevObservedCam = true;
            prevObservedCamX = camX;
            prevObservedCamY = camY;
            prevObservedCamZ = camZ;
            return true;
        }

        double dx = camX - prevObservedCamX;
        double dy = camY - prevObservedCamY;
        double dz = camZ - prevObservedCamZ;
        prevObservedCamX = camX;
        prevObservedCamY = camY;
        prevObservedCamZ = camZ;

        if (dx * dx + dy * dy + dz * dz > FastMotionSkipThresholdSq)
        {
            Invalidate();
            return false;
        }

        return true;
    }

    /// <summary>
    /// Updates the observed terrain generation without preparing reuse (e.g. during fast motion)
    /// so stopping motion does not waste an extra uncached frame on a stale terrain generation.
    /// </summary>
    public void ObserveTerrainGen(int terrainGen)
    {
        hasLastPreparedTerrainGen = true;
        lastPreparedTerrainGen = terrainGen;
    }

    /// <summary>
    /// Avoids paying guard-margin shadow box inflation and entity snapshotting while
    /// nearby chunks are actively streaming every frame without achieving a reuse hit.
    /// Re-engages on the first frame where <paramref name="terrainGen"/> stays steady.
    /// </summary>
    public bool ShouldPrepareReuseForTerrainGen(int terrainGen)
    {
        if (!hasLastPreparedTerrainGen)
        {
            hasLastPreparedTerrainGen = true;
            lastPreparedTerrainGen = terrainGen;
            return true;
        }

        bool changed = terrainGen != lastPreparedTerrainGen;
        lastPreparedTerrainGen = terrainGen;
        if (changed && !reusedSinceLastCommit)
        {
            Invalidate();
            return false;
        }

        return true;
    }

    public bool CanReuseMetadata(
        double camX, double camY, double camZ,
        int dimension,
        int shadowMapQuality,
        int viewportWidth, int viewportHeight,
        int fboId, int depthTexId, int fboWidth, int fboHeight,
        int fieldOfView, double zNear,
        double lightPosX, double lightPosY, double lightPosZ,
        bool usingMoon, double shadowBoxZExtend,
        bool vegSkip, bool chiselLod, int chiselDist, bool entityCull, int entityCullDist,
        int terrainGen,
        int miniDimensionCount)
    {
        return CanReuseMetadata(
            camX, camY, camZ, dimension, shadowMapQuality,
            viewportWidth, viewportHeight, fboId, depthTexId, fboWidth, fboHeight,
            fieldOfView, zNear, lightPosX, lightPosY, lightPosZ,
            usingMoon, shadowBoxZExtend, vegSkip, chiselLod, chiselDist, entityCull, entityCullDist,
            terrainGen, miniDimensionCount, 0UL, 0);
    }

    public bool CanReuseMetadata(
        double camX, double camY, double camZ,
        int dimension,
        int shadowMapQuality,
        int viewportWidth, int viewportHeight,
        int fboId, int depthTexId, int fboWidth, int fboHeight,
        int fieldOfView, double zNear,
        double lightPosX, double lightPosY, double lightPosZ,
        bool usingMoon, double shadowBoxZExtend,
        bool vegSkip, bool chiselLod, int chiselDist, bool entityCull, int entityCullDist,
        int terrainGen,
        int miniDimensionCount,
        ulong staticRendererDigest,
        int staticRendererCount)
    {
        lastMissReason = OptimumShadowFarMissReason.None;
        if (!valid) return false;
        if (!OptimumConfig.ShadowFarReuseEnabled || shadowMapQuality <= 1) { lastMissReason = OptimumShadowFarMissReason.Other; return false; }
        if (miniDimensionCount > 0) { lastMissReason = OptimumShadowFarMissReason.Other; return false; }
        if (dimension != cachedDimension || shadowMapQuality != cachedShadowMapQuality) { lastMissReason = OptimumShadowFarMissReason.Other; return false; }
        if (viewportWidth != cachedViewportWidth || viewportHeight != cachedViewportHeight) { lastMissReason = OptimumShadowFarMissReason.Other; return false; }
        if (fboId == 0 || depthTexId == 0 || fboId != cachedFboId || depthTexId != cachedDepthTexId ||
            fboWidth != cachedFboWidth || fboHeight != cachedFboHeight) { lastMissReason = OptimumShadowFarMissReason.Other; return false; }
        if (fieldOfView != cachedFieldOfView || zNear != cachedZNear) { lastMissReason = OptimumShadowFarMissReason.Other; return false; }
        if (vegSkip != cachedVegSkip || chiselLod != cachedChiselLod || chiselDist != cachedChiselDist ||
            entityCull != cachedEntityCull || entityCullDist != cachedEntityCullDist) { lastMissReason = OptimumShadowFarMissReason.Other; return false; }
        if (terrainGen != cachedTerrainGen) { lastMissReason = OptimumShadowFarMissReason.Terrain; return false; }
        if (staticRendererDigest != cachedStaticRendererDigest || staticRendererCount != cachedStaticRendererCount) { lastMissReason = OptimumShadowFarMissReason.External; return false; }
        if (usingMoon != cachedUsingMoon || !(Math.Abs(shadowBoxZExtend - cachedShadowBoxZExtend) <= MaxZExtendDrift)) { lastMissReason = OptimumShadowFarMissReason.Light; return false; }

        double dx = camX - cachedCamX;
        double dy = camY - cachedCamY;
        double dz = camZ - cachedCamZ;
        if (!IsCameraWithinGuardMargin(dx, dy, dz, GuardMarginBlocks)) { lastMissReason = OptimumShadowFarMissReason.Camera; return false; }

        int shadowMapResolution = Math.Max(1, Math.Max(fboWidth, fboHeight));
        double texelShift = ComputeLightTexelShift(
            cachedLightDirX, cachedLightDirY, cachedLightDirZ,
            lightPosX, lightPosY, lightPosZ,
            cachedShadowDistance, cachedMinBoxSpan, shadowMapResolution);
        if (!(texelShift <= MaxLightTexelShift))
        {
            lastMissReason = OptimumShadowFarMissReason.Light;
            return false;
        }
        return true;
    }

    public void BeginEntityCheck()
    {
        entityMatchedCount = 0;
        entityCheckInvalidated = false;
    }

    public bool CheckEntity(long entityId, double x, double y, double z)
    {
        if (entityCheckInvalidated) return false;
        if (!cachedEntities.TryGetValue(entityId, out EntitySnapshot snapshot))
        {
            entityCheckInvalidated = true;
            return false;
        }
        double dx = x - snapshot.X;
        double dy = y - snapshot.Y;
        double dz = z - snapshot.Z;
        if (dx * dx + dy * dy + dz * dz > EntityMoveThresholdSq)
        {
            entityCheckInvalidated = true;
            return false;
        }
        entityMatchedCount++;
        return true;
    }

    public bool FinishEntityCheck()
    {
        return !entityCheckInvalidated && entityMatchedCount == cachedEntities.Count;
    }

    public void Reproject(double camX, double camY, double camZ, float[] destMatrix)
    {
        reusedSinceLastCommit = true;
        hasPrevObservedCam = true;
        prevObservedCamX = camX;
        prevObservedCamY = camY;
        prevObservedCamZ = camZ;
        double dx = camX - cachedCamX;
        double dy = camY - cachedCamY;
        double dz = camZ - cachedCamZ;
        ReprojectToShadowMapSpaceMatrix(cachedBasePv, OffsetMatrix, dx, dy, dz, scratchReprojectedPv, scratchToShadow, destMatrix);
    }

    public bool IsSphereInCachedShadowFrustum(double worldX, double worldY, double worldZ, double radius)
    {
        if (!valid)
        {
            return true;
        }
        return IsSphereInShadowFrustum(
            cachedBasePv,
            worldX - cachedCamX,
            worldY - cachedCamY,
            worldZ - cachedCamZ,
            radius);
    }

    public void BeginSnapshotRecording()
    {
        cachedEntities.Clear();
    }

    public void RecordEntity(long entityId, double x, double y, double z)
    {
        cachedEntities[entityId] = new EntitySnapshot { X = x, Y = y, Z = z };
    }

    public void CommitFreshRender(
        double[] projectionViewMatrix,
        double camX, double camY, double camZ,
        int dimension,
        int shadowMapQuality,
        int viewportWidth, int viewportHeight,
        int fboId, int depthTexId, int fboWidth, int fboHeight,
        int fieldOfView, double zNear,
        float shadowRangeFar, double shadowDistance,
        double boxWidth, double boxHeight,
        double lightPosX, double lightPosY, double lightPosZ,
        bool usingMoon, double shadowBoxZExtend,
        bool vegSkip, bool chiselLod, int chiselDist, bool entityCull, int entityCullDist,
        int terrainGen)
    {
        CommitFreshRender(
            projectionViewMatrix, camX, camY, camZ, dimension, shadowMapQuality,
            viewportWidth, viewportHeight, fboId, depthTexId, fboWidth, fboHeight,
            fieldOfView, zNear, shadowRangeFar, shadowDistance, boxWidth, boxHeight,
            lightPosX, lightPosY, lightPosZ, usingMoon, shadowBoxZExtend,
            vegSkip, chiselLod, chiselDist, entityCull, entityCullDist,
            terrainGen, 0UL, 0);
    }

    public void CommitFreshRender(
        double[] projectionViewMatrix,
        double camX, double camY, double camZ,
        int dimension,
        int shadowMapQuality,
        int viewportWidth, int viewportHeight,
        int fboId, int depthTexId, int fboWidth, int fboHeight,
        int fieldOfView, double zNear,
        float shadowRangeFar, double shadowDistance,
        double boxWidth, double boxHeight,
        double lightPosX, double lightPosY, double lightPosZ,
        bool usingMoon, double shadowBoxZExtend,
        bool vegSkip, bool chiselLod, int chiselDist, bool entityCull, int entityCullDist,
        int terrainGen,
        ulong staticRendererDigest,
        int staticRendererCount)
    {
        if (projectionViewMatrix == null || projectionViewMatrix.Length < 16 || fboId == 0 || depthTexId == 0)
        {
            Invalidate();
            return;
        }
        if (!TryNormalize(lightPosX, lightPosY, lightPosZ, out double nx, out double ny, out double nz))
        {
            Invalidate();
            return;
        }

        Buffer.BlockCopy(projectionViewMatrix, 0, cachedBasePv, 0, 16 * sizeof(double));
        cachedCamX = camX;
        cachedCamY = camY;
        cachedCamZ = camZ;
        cachedDimension = dimension;
        cachedShadowMapQuality = shadowMapQuality;
        cachedViewportWidth = viewportWidth;
        cachedViewportHeight = viewportHeight;
        cachedFboId = fboId;
        cachedDepthTexId = depthTexId;
        cachedFboWidth = fboWidth;
        cachedFboHeight = fboHeight;
        cachedFieldOfView = fieldOfView;
        cachedZNear = zNear;
        cachedShadowRangeFar = shadowRangeFar;
        cachedShadowDistance = shadowDistance;
        cachedMinBoxSpan = Math.Min(boxWidth, boxHeight);
        cachedShadowBoxZExtend = shadowBoxZExtend;
        cachedLightDirX = nx;
        cachedLightDirY = ny;
        cachedLightDirZ = nz;
        cachedUsingMoon = usingMoon;
        cachedVegSkip = vegSkip;
        cachedChiselLod = chiselLod;
        cachedChiselDist = chiselDist;
        cachedEntityCull = entityCull;
        cachedEntityCullDist = entityCullDist;
        cachedTerrainGen = terrainGen;
        cachedStaticRendererDigest = staticRendererDigest;
        cachedStaticRendererCount = staticRendererCount;
        lastPreparedTerrainGen = terrainGen;
        hasLastPreparedTerrainGen = true;
        reusedSinceLastCommit = false;
        valid = true;
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "pos")]
    private static extern ref Vec3d? GetAnimatablePos(AnimatableRenderer renderer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "animator")]
    private static extern ref AnimatorBase? GetAnimatableAnimator(AnimatableRenderer renderer);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "activeAnimationsByAnimCode")]
    private static extern ref Dictionary<string, AnimationMetaData>? GetAnimatableActiveAnimations(AnimatableRenderer renderer);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong SplitMix64(ulong x)
    {
        x += 0x9E3779B97F4A7C15UL;
        x = (x ^ (x >> 30)) * 0xBF58476D1CE4E5B9UL;
        x = (x ^ (x >> 27)) * 0x94D049BB133111EBUL;
        return x ^ (x >> 31);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong MixChunkCoord(int chunkX, int chunkY, int chunkZ)
    {
        ulong h = SplitMix64(((ulong)(uint)chunkX) ^ (((ulong)(uint)chunkZ) << 32));
        return SplitMix64(h ^ (((ulong)(uint)chunkY) * 0xD6E8FEB86659FD93UL));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static long PackShadowFarRangeStamp(float shadowRangeFar, int playerDimension)
    {
        return ((long)playerDimension << 32) | (uint)BitConverter.SingleToInt32Bits(shadowRangeFar);
    }

    public static ulong ComputeHelveHammerPoseStamp(
        int posX, int posInternalY, int posZ,
        int facingIndex, float angleRad, int meshIdentity)
    {
        ulong h = SplitMix64(0x48454C564548414DUL ^ MixChunkCoord(posX, posInternalY, posZ));
        h = SplitMix64(h ^ (((ulong)(uint)facingIndex) | ((ulong)(uint)BitConverter.SingleToInt32Bits(angleRad) << 32)));
        return SplitMix64(h ^ (ulong)(uint)meshIdentity);
    }

    /// <summary>
    /// Inspects an <see cref="AnimatableRenderer"/> registered on <c>EnumRenderStage.ShadowFar</c>.
    /// Returns false when the renderer cannot emit shadow geometry in range (inactive, disposed,
    /// wrong dimension, or outside <paramref name="maxRange"/> plus conservative bounding radius).
    /// Returns true when in range: sets <paramref name="activelyAnimating"/> when an animation or
    /// custom transform may move between frames, or produces a deterministic <paramref name="staticPoseStamp"/>
    /// for stationary resting or settled hold poses.
    /// </summary>
    public static bool TryInspectAnimatableRenderer(
        AnimatableRenderer? anim,
        Vec3d camPos,
        int playerDimension,
        double maxRange,
        out bool activelyAnimating,
        out ulong staticPoseStamp)
    {
        activelyAnimating = false;
        staticPoseStamp = 0UL;
        if (anim == null || !anim.ShouldRender)
        {
            return false;
        }
        if (camPos == null || !double.IsFinite(camPos.X) || !double.IsFinite(camPos.Z) || !double.IsFinite(maxRange))
        {
            activelyAnimating = true;
            return true;
        }

        MultiTextureMeshRef? opaque = anim.mtmeshrefOpaque;
        if (opaque == null || opaque.Disposed || !opaque.Initialized)
        {
            return false;
        }

        Vec3d? pos = GetAnimatablePos(anim);
        if (pos == null || !double.IsFinite(pos.X) || !double.IsFinite(pos.Y) || !double.IsFinite(pos.Z))
        {
            activelyAnimating = true;
            return true;
        }

        int animDim = pos.Y >= 32768.0 ? (int)(pos.Y / 32768.0) : 0;
        if (animDim != playerDimension)
        {
            return false;
        }

        float sx = anim.ScaleX;
        float sy = anim.ScaleY;
        float sz = anim.ScaleZ;
        if (!float.IsFinite(sx) || !float.IsFinite(sy) || !float.IsFinite(sz))
        {
            activelyAnimating = true;
            return true;
        }

        double maxScale = Math.Max(Math.Abs((double)sx), Math.Max(Math.Abs((double)sy), Math.Abs((double)sz)));
        double radius = maxScale * 2.5 + 1.0;
        double limit = maxRange + radius;
        if (limit < 0.0)
        {
            return false;
        }
        double dx = pos.X + 0.5 - camPos.X;
        double dz = pos.Z + 0.5 - camPos.Z;
        if (dx * dx + dz * dz > limit * limit)
        {
            return false;
        }

        if (anim.CustomTransform != null)
        {
            activelyAnimating = true;
            return true;
        }

        AnimatorBase? animator = GetAnimatableAnimator(anim);
        if (animator == null)
        {
            activelyAnimating = true;
            return true;
        }

        Dictionary<string, AnimationMetaData>? activeAnims = GetAnimatableActiveAnimations(anim);
        int activeCodeCount = activeAnims != null ? activeAnims.Count : 0;
        int activeAnimCount = animator.ActiveAnimationCount;
        ulong animPoseHash = 0UL;

        if (activeCodeCount > 0 || activeAnimCount > 0)
        {
            if (!TryHashSettledHoldAnimations(animator, activeAnims, activeCodeCount, activeAnimCount, out animPoseHash))
            {
                activelyAnimating = true;
                return true;
            }
        }

        Vec3f? rot = anim.rotationDeg;
        float rx = rot != null ? rot.X : 0f;
        float ry = rot != null ? rot.Y : 0f;
        float rz = rot != null ? rot.Z : 0f;

        ulong h = SplitMix64(0x414E494D504F5345UL ^ (ulong)BitConverter.DoubleToInt64Bits(pos.X));
        h = SplitMix64(h ^ (ulong)BitConverter.DoubleToInt64Bits(pos.Y));
        h = SplitMix64(h ^ (ulong)BitConverter.DoubleToInt64Bits(pos.Z));
        h = SplitMix64(h ^ (((ulong)(uint)BitConverter.SingleToInt32Bits(rx)) | ((ulong)(uint)BitConverter.SingleToInt32Bits(ry) << 32)));
        h = SplitMix64(h ^ (((ulong)(uint)BitConverter.SingleToInt32Bits(rz)) | ((ulong)(uint)BitConverter.SingleToInt32Bits(sx) << 32)));
        h = SplitMix64(h ^ (((ulong)(uint)BitConverter.SingleToInt32Bits(sy)) | ((ulong)(uint)BitConverter.SingleToInt32Bits(sz) << 32)));
        h = SplitMix64(h ^ (((ulong)(uint)RuntimeHelpers.GetHashCode(opaque)) | ((ulong)(uint)RuntimeHelpers.GetHashCode(animator) << 32)));
        h = SplitMix64(h ^ (ulong)(uint)RuntimeHelpers.GetHashCode(anim));
        staticPoseStamp = SplitMix64(h ^ animPoseHash);
        return true;
    }

    private static bool TryHashSettledHoldAnimations(
        AnimatorBase animator,
        Dictionary<string, AnimationMetaData>? activeAnims,
        int activeCodeCount,
        int activeAnimCount,
        out ulong animPoseHash)
    {
        animPoseHash = 0UL;
        if (activeAnims == null || activeCodeCount != activeAnimCount)
        {
            return false;
        }

        RunningAnimation[]? curAnims = animator.CurAnims;
        if (curAnims == null || activeAnimCount > curAnims.Length)
        {
            return false;
        }

        ulong digest = 0UL;
        for (int i = 0; i < activeAnimCount; i++)
        {
            RunningAnimation? ra = curAnims[i];
            if (ra == null || ra.Animation == null || ra.meta == null || ra.Animation.Code == null)
            {
                return false;
            }
            if (!ra.Active || !ra.Running || ra.ShouldRewind || ra.ShouldPlayTillEnd)
            {
                return false;
            }
            if (!activeAnims.ContainsKey(ra.Animation.Code))
            {
                return false;
            }

            EnumEntityAnimationEndHandling onEnd = ra.Animation.OnAnimationEnd;
            bool frozenZeroSpeed = ra.meta.AnimationSpeed == 0f
                && !(ra.Iterations > 0 && (onEnd == EnumEntityAnimationEndHandling.Stop || onEnd == EnumEntityAnimationEndHandling.EaseOut));
            bool settledHold = ra.meta.AnimationSpeed > 0f
                && float.IsFinite(ra.meta.AnimationSpeed)
                && onEnd == EnumEntityAnimationEndHandling.Hold
                && ra.Iterations > 0
                && ra.EasingFactor >= 0.9999f
                && ra.CurrentFrame >= ra.Animation.QuantityFrames - 1 - 1e-4f;
            if (!frozenZeroSpeed && !settledHold)
            {
                return false;
            }

            // Canonicalize settled-hold easing to 1.0f so asymptotic float32 ULP drift above 0.9999f
            // does not trigger repeated cache invalidations on stationary held poses.
            float stampedEasing = settledHold ? 1.0f : ra.EasingFactor;
            ulong entry = SplitMix64((ulong)(uint)string.GetHashCode(ra.Animation.Code, StringComparison.Ordinal)
                ^ ((ulong)(uint)BitConverter.SingleToInt32Bits(ra.CurrentFrame) << 32));
            entry = SplitMix64(entry ^ (((ulong)(uint)BitConverter.SingleToInt32Bits(stampedEasing))
                | ((ulong)(uint)ra.Iterations << 32)));
            digest ^= entry;
        }

        animPoseHash = SplitMix64(digest ^ ((ulong)(uint)activeAnimCount * 0x9E3779B97F4A7C15UL));
        return true;
    }

    /// <summary>
    /// Conservative orthographic clip-space frustum check against a ShadowFar
    /// projection-view matrix (column-major, relative to the camera origin that
    /// generated <paramref name="pv"/>). Rejects entities outside the cached
    /// ShadowFar frustum (e.g., behind the camera) so they never trigger spurious
    /// cache invalidations.
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool IsSphereInShadowFrustum(
        double[]? pv,
        double relX, double relY, double relZ,
        double radius)
    {
        if (pv == null || pv.Length < 16
            || !double.IsFinite(relX) || !double.IsFinite(relY) || !double.IsFinite(relZ)
            || !double.IsFinite(radius) || radius < 0.0)
        {
            return true;
        }
        double cx = pv[0] * relX + pv[4] * relY + pv[8] * relZ + pv[12];
        double rx = radius * (Math.Abs(pv[0]) + Math.Abs(pv[4]) + Math.Abs(pv[8]));
        if (!(Math.Abs(cx) <= 1.0 + rx)) return false;

        double cy = pv[1] * relX + pv[5] * relY + pv[9] * relZ + pv[13];
        double ry = radius * (Math.Abs(pv[1]) + Math.Abs(pv[5]) + Math.Abs(pv[9]));
        if (!(Math.Abs(cy) <= 1.0 + ry)) return false;

        double cz = pv[2] * relX + pv[6] * relY + pv[10] * relZ + pv[14];
        double rz = radius * (Math.Abs(pv[2]) + Math.Abs(pv[6]) + Math.Abs(pv[10]));
        return !double.IsFinite(cz) || !double.IsFinite(rz) || Math.Abs(cz) <= 1.0 + rz;
    }

    public static bool IsKnownShadowFarRendererName(string? profilingName)
    {
        if (string.IsNullOrEmpty(profilingName)) return false;
        const string prefix = "ShadowFar-";
        ReadOnlySpan<char> name = profilingName.StartsWith(prefix, StringComparison.Ordinal)
            ? profilingName.AsSpan(prefix.Length)
            : profilingName.AsSpan();
        return name.Equals("res", StringComparison.Ordinal)
            || name.Equals("ret-sf", StringComparison.Ordinal)
            || name.Equals("ree", StringComparison.Ordinal)
            || name.Equals("mechnetwork", StringComparison.Ordinal);
    }

    public static bool IsCameraWithinGuardMargin(double deltaX, double deltaY, double deltaZ, double guardMargin = GuardMarginBlocks)
    {
        return deltaX * deltaX + deltaY * deltaY + deltaZ * deltaZ <= guardMargin * guardMargin;
    }

    public static bool TryNormalize(double x, double y, double z, out double nx, out double ny, out double nz)
    {
        double lenSq = x * x + y * y + z * z;
        if (lenSq <= 1e-18 || double.IsNaN(lenSq) || double.IsInfinity(lenSq))
        {
            nx = 0.0;
            ny = 0.0;
            nz = 0.0;
            return false;
        }
        double inv = 1.0 / Math.Sqrt(lenSq);
        nx = x * inv;
        ny = y * inv;
        nz = z * inv;
        return true;
    }

    public static double ComputeLightTexelShift(
        double normCachedX, double normCachedY, double normCachedZ,
        double lightPosX, double lightPosY, double lightPosZ,
        double shadowDistance, double minBoxSpan, int shadowMapResolution)
    {
        if (!TryNormalize(lightPosX, lightPosY, lightPosZ, out double nx, out double ny, out double nz))
        {
            return double.PositiveInfinity;
        }
        double dx = nx - normCachedX;
        double dy = ny - normCachedY;
        double dz = nz - normCachedZ;
        double chord = Math.Sqrt(dx * dx + dy * dy + dz * dz);
        // Issue #887: Reproject() reuses cachedBasePv (locked to the cached light basis),
        // so static terrain at shadowDistance does not drift across texels. Shadow-edge
        // displacement from sun rotation scales with local vertical caster relief height
        // divided by sin(elevation) (|ny|), capped to shadowDistance so low-sun angles
        // tighten automatically without re-rendering every ~80 ms at high sun.
        double reliefLever = MaxLightReliefLeverBlocks / Math.Max(Math.Abs(ny), MinLightElevationSin);
        double effectiveLever = Math.Min(Math.Max(0.0, shadowDistance), reliefLever);
        return (effectiveLever * chord * shadowMapResolution) / Math.Max(1.0, minBoxSpan);
    }

    public static int ComputeEntitySkyProbeTopOffset(Cuboidf? selectionBox)
    {
        if (selectionBox == null)
        {
            return 1;
        }
        double height = Math.Max((double)selectionBox.Y2, (double)selectionBox.YSize);
        if (!double.IsFinite(height))
        {
            return 1;
        }
        return (int)Math.Clamp(Math.Ceiling(height) - 1.0, 1.0, 8.0);
    }

    public static bool IsEntitySealedUnderground(int feetSunLight, int topSunLight)
    {
        return feetSunLight == 0 && topSunLight == 0;
    }

    public static bool IsChunkWithinShadowFarRange(
        double camX, double camZ, int playerDimension,
        double chunkCenterX, double chunkCenterZ, int chunkDimension,
        float shadowRangeFar, int miniDimensionsId)
    {
        if (chunkDimension == miniDimensionsId) return true;
        if (chunkDimension != playerDimension) return false;
        double shadowDistance = shadowRangeFar > 60.0f ? (double)shadowRangeFar * 0.5 : 60.0;
        // Match FrustumCulling.InFrustumShadowPass bounds (shadowRangeX = shadowDistance + zExtend + guard,
        // shadowRangeZ = shadowDistance + guard), covering nighttime zExtend up to 220 (SunPositionNormalized.Y = -1)
        // plus chunk bounds, guard margin, and third-person camera offset.
        double pad = 2.0 * GuardMarginBlocks + 48.0;
        double maxX = shadowDistance + 220.0 + pad;
        double maxZ = shadowDistance + pad;
        return Math.Abs(chunkCenterX - camX) <= maxX && Math.Abs(chunkCenterZ - camZ) <= maxZ;
    }

    public static void ReprojectToShadowMapSpaceMatrix(
        double[] basePv,
        double[] offsetMatrix,
        double deltaX, double deltaY, double deltaZ,
        double[] scratchTranslatedPv,
        double[] scratchToShadow,
        float[] destMatrix)
    {
        // Column-major post-translation: M * T(delta) adjusts only column 3.
        Array.Copy(basePv, scratchTranslatedPv, 12);
        scratchTranslatedPv[12] = basePv[0] * deltaX + basePv[4] * deltaY + basePv[8] * deltaZ + basePv[12];
        scratchTranslatedPv[13] = basePv[1] * deltaX + basePv[5] * deltaY + basePv[9] * deltaZ + basePv[13];
        scratchTranslatedPv[14] = basePv[2] * deltaX + basePv[6] * deltaY + basePv[10] * deltaZ + basePv[14];
        scratchTranslatedPv[15] = basePv[3] * deltaX + basePv[7] * deltaY + basePv[11] * deltaZ + basePv[15];

        for (int col = 0; col < 4; col++)
        {
            int colBase = col * 4;
            double b0 = scratchTranslatedPv[colBase];
            double b1 = scratchTranslatedPv[colBase + 1];
            double b2 = scratchTranslatedPv[colBase + 2];
            double b3 = scratchTranslatedPv[colBase + 3];
            for (int row = 0; row < 4; row++)
            {
                scratchToShadow[colBase + row] =
                    offsetMatrix[row] * b0 +
                    offsetMatrix[4 + row] * b1 +
                    offsetMatrix[8 + row] * b2 +
                    offsetMatrix[12 + row] * b3;
            }
        }

        for (int i = 0; i < 16; i++)
        {
            destMatrix[i] = (float)scratchToShadow[i];
        }
    }

    public static double[] CreateOffsetMatrix()
    {
        double[] m = new double[16];
        m[0] = 0.5;
        m[5] = 0.5;
        m[10] = 0.5;
        m[12] = 0.5;
        m[13] = 0.5;
        m[14] = 0.5;
        m[15] = 1.0;
        return m;
    }
}
