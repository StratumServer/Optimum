using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using Vintagestory.API.Common;

[assembly: InternalsVisibleTo("Optimum.Tests")]

namespace Vintagestory.API.Config;

/// <summary>
/// Runtime config for Optimum optimizations. Persists to ModConfig/optimum.json.
/// VintagestoryLib syncs these from ClientSettings at startup; forks read the static fields.
/// </summary>
public static class OptimumConfig
{
    private static int guiGpuBackendProbePassed;
    private static int guiGpuCertificationPassed;
    private static readonly bool environmentGuiGpuRender = string.Equals(Environment.GetEnvironmentVariable("OPTIMUM_GUI_GPU_RENDERING"), "1", StringComparison.Ordinal);
    /// <summary>
    /// Supplies the version to every managed assembly. Packaging scripts read
    /// the root VERSION file. Keep both values equal for each release.
    /// </summary>
    public const string Version = "0.4.13";

    public static bool RepulsionGateEnabled = true;
    public static int RepulsionDistance = 64;
    public static double RepulsionDistanceSq = 64.0 * 64.0;

    public static bool AnimBlockLodEnabled = true;

    /// <summary>
    /// Hard cap on animator updates per render frame, independent of the
    /// near/mid/far distance tiers above. Blocks over budget defer through
    /// the same skip-time accumulator the mid tier uses and catch up once
    /// their turn comes. 0 disables the cap.
    /// </summary>
    public static int AnimBlockLodFrameBudget = 256;

    public static bool WeatherWindThrottleEnabled = true;
    public static bool ParticleDistanceGateEnabled = true;
    public static bool ChiselLodEnabled = true;

    /// <summary>
    /// Playtested and measured in a running client (2026-07-09 and
    /// 2026-07-10 sessions, docs/benchmarking.md): the fragment-shader
    /// wrap (bug B3) works, OFF compiles bit-identical vanilla shaders,
    /// and ON at 8x8 trades ~3% mean FPS for a large stutter reduction
    /// (+84% 1% low FPS, p99 44->30 ms), ~10pp less CPU and ~30 MB less
    /// VRAM on a fragment-bound scene. Still default false: that is one
    /// trial per config on one route/GPU, and the 1%-low direction
    /// inverted between the two days' scenes, so the flip to true waits
    /// for a repeat run confirming the pattern (V2.2 in docs/todo.md).
    /// </summary>
    public static bool GreedyMeshEnabled = false;

    public const string GuiRenderBackendSkiaGpu = "skia-gpu";
    public const string GuiRenderBackendSkiaCpu = "skia-cpu";
    public const string GuiRenderBackendCairo = "cairo";

    /// <summary>Requests the static GUI GPU renderer; the effective value also requires a successful current-context probe.</summary>
    public static bool GuiGpuRenderEnabled = true;

    /// <summary>Selected GUI rendering backend ("skia-gpu", "skia-cpu", or "cairo"). Automatically downgrades and persists on backend failure.</summary>
    public static string GuiRenderBackend = GuiRenderBackendSkiaGpu;

    /// <summary>
    /// Caps the greedy merge span. Merged quads tile the texture via a
    /// UV-space fract() wrap in chunkopaque.fsh. Max 8 (3 bits in
    /// renderFlags). At 1x1 the emitter skips the whole pass (a 1x1
    /// "merge" would replace one vanilla quad with an identical one -
    /// all cost, no benefit), so 1 = merging off. Default 8 since the
    /// 2026-07-10 re-benchmark: 8x8 matched 4x4 on mean FPS and beat it
    /// on 1% lows (docs/benchmarking.md), and a default of 1 made
    /// enabling GreedyMeshEnabled silently do nothing. Inert while the
    /// master switch is false.
    /// </summary>
    public static int GreedyMeshMaxMergeWidth = 8;
    public static int GreedyMeshMaxMergeHeight = 8;

    /// <summary>
    /// Light quantization for greedy merge eligibility, 0-4. 0 = exact:
    /// faces merge only when all 4 corner light values are identical
    /// (pixel-identical to vanilla, but merges little with smooth
    /// lighting on). t > 0 quantizes each light channel to steps of 2^t
    /// (out of 255) before the equality test and emits the quantized
    /// value, letting faces that differ by under 2^t light levels merge.
    /// 1-2 is visually imperceptible in most scenes; the cost is a
    /// floor-quantization darkening of at most 2^t - 1 levels.
    /// </summary>
    public static int GreedyMeshLightTolerance = 0;

    /// <summary>
    /// Distance band for aggressive merging, in blocks, horizontal. 0 =
    /// uniform (GreedyMeshLightTolerance applies everywhere). > 0: chunks
    /// beyond this distance from the player merge with tolerance 4
    /// (16-level light) regardless of the base tolerance - a stretched
    /// light gradient 100+ blocks away is invisible, and far chunks are
    /// where vertex counts accumulate. Chunks pick up the new mode on
    /// their next natural retesselation when crossing the band, same as
    /// chisel LOD.
    /// </summary>
    public static int GreedyMeshFarDistance = 0;
    public static double GreedyMeshFarDistanceSq = 0;

    /// <summary>
    /// When true (default), merged quads sample the atlas with
    /// textureGrad() and derivatives taken from the unwrapped UV, which
    /// keeps mip selection seamless across the fract() wrap. When false,
    /// merged quads use a plain texture() lookup: visible mip seams can
    /// appear at tile boundaries on distant merged quads, but the
    /// explicit-gradient sampler cost (reduced-rate on some GPUs) goes
    /// away. Exists to isolate where the measured ON cost comes from
    /// (2026-07-10: ON at 8x8 costs ~3% mean FPS on a fragment-bound
    /// scene, docs/benchmarking.md) - flip to false, re-run the same
    /// route, and compare. Only affects shading when GreedyMeshEnabled
    /// is true and merges happen; requires a restart like the rest.
    /// </summary>
    public static bool GreedyMeshTextureGrad = true;

    public const string GreedyMeshPresetOff = "off";
    public const string GreedyMeshPresetBalanced = "balanced";
    public const string GreedyMeshPresetAggressive = "aggressive";

    public static string GetGreedyMeshPreset()
    {
        if (!GreedyMeshEnabled) return GreedyMeshPresetOff;
        if (GreedyMeshMaxMergeWidth >= 8 && GreedyMeshLightTolerance >= 2) return GreedyMeshPresetAggressive;
        return GreedyMeshPresetBalanced;
    }

    public static void SetGreedyMeshPreset(string? preset, bool save = false)
    {
        if (string.Equals(preset, GreedyMeshPresetOff, StringComparison.OrdinalIgnoreCase))
        {
            GreedyMeshEnabled = false;
        }
        else if (string.Equals(preset, GreedyMeshPresetAggressive, StringComparison.OrdinalIgnoreCase))
        {
            GreedyMeshEnabled = true;
            GreedyMeshMaxMergeWidth = 8;
            GreedyMeshMaxMergeHeight = 8;
            GreedyMeshLightTolerance = 2;
            GreedyMeshFarDistance = 0;
            GreedyMeshFarDistanceSq = 0.0;
        }
        else
        {
            GreedyMeshEnabled = true;
            GreedyMeshMaxMergeWidth = 4;
            GreedyMeshMaxMergeHeight = 4;
            GreedyMeshLightTolerance = 0;
            GreedyMeshFarDistance = 64;
            GreedyMeshFarDistanceSq = 64.0 * 64.0;
        }

        if (save)
        {
            Save();
        }
    }

    /// <summary>
    /// Set by the ShaderRegistry patch each time chunk shaders compile:
    /// true when they were stamped with #define GREEDYMESH 1. The emitter
    /// refuses to emit merged (tiled) quads unless this is true, so a
    /// config/shader mismatch (e.g. config edited mid-session before a
    /// shader reload) degrades to 1x1 merges instead of feeding sentinel
    /// bits to a shader that won't decode them. Not persisted.
    /// </summary>
    public static volatile bool GreedyMeshShadersCompiledOn;

    public static int ChiselLodDistance = 64;
    public static double ChiselLodDistanceSq = 64.0 * 64.0;

    /// <summary>
    /// Hysteresis factor for entity/chisel render distance. Entities that were
    /// visible last frame stay visible until they exceed innerRadius * 1.1.
    /// (1.1)^2 = 1.21, precomputed to avoid sqrt in the render loop.
    /// </summary>
    public static double HysteresisFactorSq = 1.21;

    /// <summary>
    /// R3: scale ChunkCuller's occlusion-culling engagement threshold by view
    /// distance instead of a fixed 100-chunk floor, so culling still pays for
    /// its own traversal cost at low view distances where fewer than 100
    /// chunks ever load.
    /// </summary>
    public static bool OcclusionCullingScaleEnabled = true;

    /// <summary>
    /// Issue #72: replace ChunkCuller's per-shell raycast visibility walk with a
    /// breadth-first flood fill over the same per-chunk face-connectivity graph
    /// (the technique Minecraft "cave culling" and Sodium use). The raycast marches
    /// up to 3 rays per shell position and, at high view distance, runs against
    /// thousands of chunks per recompute; the BFS is linear in loaded chunks and
    /// visits them front-to-back. Falls back to the vanilla raycast when false.
    ///
    /// Correctness: the face-connectivity flood is the CONSERVATIVE model - a chunk
    /// is culled only when EVERY path of mutually-open faces from the camera is
    /// blocked, in which case no straight sightline can reach it either, so it can
    /// never hide a chunk the player can see (Durand et al. SIGGRAPH 2000 PVS
    /// criterion). The vanilla raycast is the approximation: it over-marks (marks a
    /// chunk visible before testing it, plus a 2-chunk march overshoot) and samples
    /// sightlines with only 3 sub-rays per shell endpoint. The one flood failure mode
    /// that can hide a chunk (MC-70850) comes from testing only a single biased
    /// incoming "flow" face; this implementation avoids it by testing reachability
    /// through ALL incoming faces (bfsReachable), plus a first-ring exemption that
    /// mirrors the raycast's `num2 > 1` pass-through and the same camera-neighbourhood
    /// seeding vanilla does.
    ///
    /// Measured in-client (same fixed world, seed 72720): raycast ~12-13 ms/walk
    /// marking ~1000-1090 chunks visible; BFS ~1.9 ms/walk marking ~1026-1030 - about
    /// 6.5x faster with a comparable-or-slightly-tighter visible set (no deficit vs
    /// the raycast). Default true.
    /// </summary>
    public static bool BfsChunkVisibilityEnabled = true;

    /// <summary>
    /// Reuse the dynamic-light entity scan from the previous frame while the
    /// player is roughly stationary, instead of rescanning every frame.
    /// Refreshes on player movement past a small threshold or every 15
    /// frames, whichever comes first, so an entity crossing into or out of
    /// range is picked up within a quarter second at most while standing still.
    /// </summary>
    public static bool DynamicLightCacheEnabled = true;

    public static bool EntityLightBatchEnabled = true;
    public static bool EntityShaderStateCacheEnabled = true;

    /// <summary>
    /// Issue #75: Enables GPU indirect draw submission (glMultiDrawElementsIndirect)
    /// for chunk mesh pools when supported by the hardware and driver (OpenGL 4.3+ / ARB_multi_draw_indirect).
    /// Defaults to false during evaluation.
    /// </summary>
    public static bool IndirectDrawEnabled = false;

    /// <summary>
    /// Set at startup after OpenGL capability probe. False on macOS (OpenGL 4.1) and legacy drivers.
    /// </summary>
    public static bool IndirectDrawSupported = false;

    /// <summary>
    /// Issue #85: Tracks whether performance ecosystem mods are loaded in the client.
    /// Set dynamically by OptimumCompatibilityGuard during ModLoader startup or assembly scan.
    /// Not persisted to optimum.json.
    /// </summary>
    public static bool KometDetected;
    public static bool OptiTimeDetected;
    public static bool TungstenDetected;
    public static bool SynergyDetected;

    /// <summary>
    /// Runtime-only compatibility state refreshed from Komet's protocol feature
    /// state or the legacy InflowBrake.Enabled field. Not persisted: AdaptiveRadius
    /// remains the user's preference while the effective state follows negotiation.
    /// </summary>
    public static volatile bool KometAdaptiveChunkInflowEnabled;

    /// <summary>
    /// Issue #85: When true (default), Optimum guards its MDI/SIMD render paths for every
    /// detected Komet build. The current interop provider coordinates adaptive radius only;
    /// render-path overlaps remain unnegotiated. Persisted to ModConfig/optimum.json.
    /// </summary>
    public static bool KometGuardEnabled = true;
    public static bool GlFinalizerReclaimEnabled = true;
    public static bool MeshPoolReclaimEnabled = true;
    public static bool FrontToBackChunkSortEnabled = false;

    /// <summary>
    /// Issue #607/#629: Opt-in (default false). Improves vertex-bound iGPUs on static views,
    /// but the per-chunk quad bucketing and extra MultiDraw spans regressed dynamic streaming,
    /// frametime hitches, and FPS in multi-worker flight benchmarks (NVIDIA MX150 + i7-8550U).
    /// </summary>
    public static bool ChunkFaceBucketCullEnabled = false;
    public static bool SsaoDepthPositionEnabled = true;

    public static bool GlFinalizerReclaimActive => GlFinalizerReclaimEnabled;

    public static bool EffectiveIndirectDraw => IndirectDrawEnabled && IndirectDrawSupported &&
        !OptimumCompatibilityGuard.IsKometRenderGuardActive;

    /// <summary>
    /// Issue #75: Enables SIMD-vectorized frustum culling on CPU (AVX2 / ARM NEON)
    /// for bounding volumes in chunk mesh pools and model locations.
    /// </summary>
    public static bool SimdCullingEnabled = true;

    /// <summary>
    /// True when the CPU supports 128-bit or 256-bit vector operations.
    /// </summary>
    public static bool SimdCullingSupported => Vector128.IsHardwareAccelerated;

    public static bool EffectiveSimdCulling => SimdCullingEnabled && SimdCullingSupported &&
        !OptimumCompatibilityGuard.IsKometRenderGuardActive;

    /// <summary>
    /// Caps how many entities may re-tesselate their shape (EntityShapeRenderer.TesselateShape)
    /// in a single frame. A re-tesselation's synchronous cost - shape parse, clone,
    /// step-parenting, texture atlas insertion, animator rebuild - runs 50-230ms per entity for
    /// geared/dressed humanoids (measured via .optimum stutterwatch), and a burst of entities
    /// needing it at once (e.g. a trader caravan loading in) front-loads all of that into one
    /// frame. Entities over budget simply retry next frame - ShapeFresh stays false, no state
    /// to unwind. An entity's very first tesselation (no mesh yet) is never gated, so newly
    /// spawned/loaded entities don't sit invisible waiting for a budget slot. 0 disables the cap.
    /// </summary>
    public static int EntityTesselationFrameBudget = 2;

    /// <summary>
    /// Caches the fully assembled outfit shape (post gear step-parenting) and resolved texture
    /// set for EntityDressedHumanoid.OnTesselation, keyed by outfit signature - see
    /// OptimumOutfitShapeCache in VSSurvivalMod for the full mechanism and why it's safe (every
    /// consumer gets an independent Shape.Clone(), never a shared mutable instance). Deliberately
    /// does NOT share the animator/InitForAnimations output the way vanilla's own AnimationCache
    /// does for undressed entities - that needs a cache key vanilla's AnimationCache doesn't have,
    /// and is a separate, higher-risk follow-up. Default OFF until played with real gameplay:
    /// this is new code on the entity-appearance path, and only compile/unit-test verified so far.
    /// </summary>
    public static bool EntityOutfitShapeCacheEnabled = false;

    /// <summary>
    /// The higher-risk follow-up scoped out of EntityOutfitShapeCacheEnabled: shares the
    /// animator build (ClientAnimator/ServerAnimator RootElements+RootPoses+Animations) across
    /// entities with the same outfit signature, mirroring vanilla's own AnimationCache - see
    /// OptimumOutfitAnimatorCache in VSSurvivalMod. Vanilla's own cache keys only on
    /// entity.Code + base shape, which can't tell outfits apart, so EntityDressedHumanoid always
    /// takes the uncached AnimManager.LoadAnimator path (Shape.InitForAnimations +
    /// ClientAnimator.CreateForEntity's full element-tree walk) - this is the single largest
    /// remaining cost in the stutter this file's other outfit settings target (measured
    /// 7-8ms/call even with the shape+texture cache and prewarm enabled). Requires duplicating
    /// Entity.OnTesselation(ref Shape, string, ref bool)'s overlay/behavior/willDisableElements
    /// handling in EntityDressedHumanoid to intercept only the final animator build - safe today
    /// (trader/villager entity types have no shape overlays and no client behaviors that mutate
    /// the shape) but higher-risk than the other outfit settings if that ever changes. Default
    /// OFF pending real gameplay testing: only compile/unit-test verified so far.
    /// </summary>
    public static bool EntityOutfitAnimatorCacheEnabled = false;

    /// <summary>
    /// Prewarms the entity texture atlas with every outfit variant's textures, for every
    /// entity type with an outfit config, once during the loading screen (capi.Event.LevelFinalize)
    /// - see OptimumOutfitTexturePrewarmerModSystem in VSSurvivalMod for the full mechanism.
    /// Uses the same GetOrInsertTexture call EntityDressedHumanoid already makes at runtime;
    /// this only changes WHEN that cost is paid (loading screen, invisible) vs mid-gameplay
    /// (a 111-231ms single-call outlier the first time any NPC wears a given outfit piece,
    /// measured via .optimum stutterwatch). Default OFF pending real gameplay testing: this
    /// extends loading time by an amount proportional to outfit variant count, and is only
    /// compile/unit-test verified so far.
    /// </summary>
    public static bool EntityOutfitTexturePrewarmEnabled = false;

    [ThreadStatic]
    public static bool RouteChiselLodMeshes;

    /// <summary>
    /// Issue #73: pool the per-clone CustomMeshDataPart buffers that chunk mesh
    /// finalization (MeshData.CloneUsingRecycler) allocates. Profiling attributed
    /// ~45 KB/chunk (99% of finalize allocation) to these clones. Default on; the
    /// pool is bypassed (fresh clone) whenever the caller is not the single
    /// tessellation worker, so it is safe with the current 1-worker setup and
    /// degrades to vanilla behavior if that ever changes. Set false to disable.
    /// </summary>
    public static bool MeshPartPoolEnabled = true;

    /// <summary>
    /// Issue #73 / #612: true when the per-worker CustomMeshDataPart pool is
    /// enabled. Each worker owns thread-local pools backed by bounded MPSC
    /// return queues for main-thread reclamation, so pooling stays active under
    /// multi-worker chunk meshing.
    /// </summary>
    public static bool MeshPartPoolActive => MeshPartPoolEnabled;

    /// <summary>
    /// Issue #74: reuse a per-render-thread scratch ItemRenderInfo in the GUI item
    /// render path (InventoryItemRenderer.RenderItemstackToGui) instead of allocating
    /// a fresh one per visible slot per frame. Profiling measured ~104 B/slot/frame
    /// (up to 135 slots => ~14 KB/frame with an inventory open). The public
    /// IRenderAPI.GetItemStackRenderInfo API still returns a fresh instance, so mods
    /// that call it and retain the result are unaffected; only the internal per-slot
    /// path reuses, and the reused instance never escapes the synchronous
    /// RenderItemstackToGui call (the ItemRenderDelegate contract is per-call transient).
    /// All collectible render hooks still run every frame with identical inputs, so
    /// output is behaviour-identical. Set false to fall back to the vanilla allocation.
    /// </summary>
    public static bool ItemRenderInfoReuseEnabled = true;

    /// <summary>
    /// Issue #611: lazily tessellate and upload inventory block and item meshes on first
    /// access instead of eagerly building all inventory meshes during world join.
    /// Set false to restore vanilla startup pre-tessellation for mods that read the public
    /// *ModelRefsInventory arrays directly without calling GetDefaultBlockMeshRef/GetDefaultItemMeshRef.
    /// </summary>
    public static bool LazyInventoryMeshesEnabled = true;
    public static bool LazyInventoryMeshPrepEnabled = true;

    // Settings that live in VintagestoryLib (read per-frame from ClientSettings).
    // Mirrored here for persistence only.
    public static bool EntityShadowCull = true;
    public static int ShadowCullDistance = 80;
    public static bool DynamicLightScale = true;
    public static bool BackgroundFpsLimit = true;
    public static bool PreciseFramePacing = true;
    public static bool ShadowFarVegetation = true;
    public static bool ShadowFarReuseEnabled = true;

    /// <summary>
    /// T3: Reduce position-packet send frequency for distant entities (IsTracked==1,
    /// beyond ~50 blocks). Default OFF: this changes observable network behavior.
    /// FarTrackedTickStride=2 sends at 15Hz instead of 30Hz. Fast-moving entities
    /// and EntityItems bypass the throttle.
    /// </summary>
    public static bool DistanceSendFrequencyEnabled = false;
    public static int FarTrackedTickStride = 2;

    /// <summary>
    /// T4: Split the random tick pass into N sub-passes (default 8) at
    /// BlockTickInterval/N intervals. Each pass processes only 1/N of chunks
    /// (modulo filtering). Reduces tick-time sawtooth from ~48ms max to ~6ms
    /// per pass. Chunks still receive the same aggregate tick rate per cycle.
    /// Default ON: pure scheduling change, no gameplay logic change.
    /// </summary>
    public static bool RandomTickSliceEnabled = true;

    /// <summary>
    /// Lets diagnostic runs share worldgen passes across worker threads.
    /// Optimum suspends automatic worker scheduling until worldgen R1 isolates
    /// mutable generator state. The environment override controls experiments.
    /// </summary>
    public static bool WorldgenWorkStealingEnabled = false;

    /// <summary>
    /// Runtime cap for client tessellation workers. The startup scan lowers it
    /// to one when a foreign texture source can race on singleton state.
    /// </summary>
    public static volatile int TesselationWorkerCap = int.MaxValue;

    /// <summary>
    /// Explicit capacity of completed meshes waiting for render-thread upload. Zero, the
    /// default, derives it from the view distance with <see cref="GetTesselationUploadCapacity"/>.
    /// </summary>
    public static int TesselationUploadQueueCapacity = 0;

    private const int DefaultChunkMapSizeY = 8;
    private const int MinTesselationUploadCapacity = 64;
    private const int MaxTesselationUploadCapacity = 2048;
    private const int MinMultiWorkerBacklog = 20;
    private const int InitialMultiWorkerBacklog = 24;
    private const double TargetMultiWorkerBacklogSeconds = 0.16;

    /// <summary>
    /// Meshes the tessellation worker may leave waiting for upload before it pauses. One strip of
    /// new terrain is exposed each time the player crosses a chunk boundary, which is
    /// (2 * radius + 1) columns of <paramref name="chunkMapSizeY"/> chunks, so the queue holds one
    /// strip at the current view distance. <paramref name="chunkMapSizeY"/> is zero until the level
    /// is initialised, and then the usual eight chunks per column is assumed.
    /// </summary>
    public static int GetTesselationUploadCapacity(int viewDistanceBlocks, int chunkMapSizeY)
    {
        if (TesselationUploadQueueCapacity > 0)
        {
            return TesselationUploadQueueCapacity;
        }

        int radiusChunks = Math.Max(1, (viewDistanceBlocks + 31) / 32);
        int columns = 2 * radiusChunks + 1;
        int sizeY = chunkMapSizeY > 0 ? chunkMapSizeY : DefaultChunkMapSizeY;
        return Math.Clamp(columns * sizeY, MinTesselationUploadCapacity, MaxTesselationUploadCapacity);
    }

    /// <summary>
    /// Computes how many completed meshes background tessellation workers may stage in the upload
    /// queue ahead of the render thread. Single-worker and explicit overrides keep the legacy 3/4
    /// upload-capacity watermark; multi-worker runs pace the ready queue to ~160 ms of observed
    /// GPU upload throughput so workers do not build a multi-hundred-chunk backlog that ages
    /// in-frustum meshes past 250 ms or retains large MeshData graphs across GC cycles.
    /// </summary>
    public static int GetTesselationWorkerBacklogLimit(int uploadCapacity, int workerCount, double smoothedUploadsPerSecond)
    {
        int normalizedUploadCap = Math.Max(1, uploadCapacity);
        int legacyWatermark = Math.Max(1, normalizedUploadCap - normalizedUploadCap / 4);
        if (workerCount <= 1 || TesselationUploadQueueCapacity > 0)
        {
            return legacyWatermark;
        }

        int maxMultiWorkerWatermark = Math.Max(MinMultiWorkerBacklog, legacyWatermark);
        int paced = smoothedUploadsPerSecond > 0d && double.IsFinite(smoothedUploadsPerSecond)
            ? (int)Math.Ceiling(smoothedUploadsPerSecond * TargetMultiWorkerBacklogSeconds)
            : InitialMultiWorkerBacklog;
        return Math.Clamp(paced, Math.Min(MinMultiWorkerBacklog, normalizedUploadCap), maxMultiWorkerWatermark);
    }

    /// <summary>
    /// Radius in chunk columns the server may send to a client: the smaller of the configured
    /// maximum, the adaptive controller's effective radius and the radius the client's own view
    /// distance asks for. Nothing in this path can raise the radius above the view distance.
    /// </summary>
    public static int EffectiveSendRadius(int maxChunkRadius, int adaptiveEffectiveRadius, int viewDistanceRadius)
    {
        return Math.Max(0, Math.Min(Math.Min(maxChunkRadius, adaptiveEffectiveRadius), viewDistanceRadius));
    }

    /// <summary>
    /// Allows parallel worldgen with assemblies outside the audited set.
    /// This override can produce unsafe worldgen state and stays off by default.
    /// </summary>
    public static volatile bool WorldgenConcurrencyForce;

    /// <summary>
    /// Worldgen worker policy. Controls how many additional worldgen threads
    /// run alongside the main chunk thread.
    /// Values: "auto" (detect hardware), "serial" (0 workers), "1", "2", "3".
    /// Default "auto": serial on systems with 8 or fewer logical processors,
    /// 1 worker on systems with more than 8.
    /// Environment variables OPTIMUM_WORLDGEN_MT and OPTIMUM_WORLDGEN_WORKERS
    /// override this setting for benchmark automation.
    /// </summary>
    public static string WorldgenWorkerPolicy = "auto";

    /// <summary>
    /// Replace the vanilla ChunkMapLayer upload pipeline with a page-cached
    /// renderer. Pages (8x8 chunks, 256x256 pixels) persist to disk as
    /// zstd-compressed RGBA and upload to a GL_TEXTURE_2D_ARRAY for
    /// single-draw-call rendering. Explored chunks never re-generate on map
    /// open: the cache serves them in sub-100ms. Default true.
    /// </summary>
    public static bool MapPageCacheEnabled = true;

    public static bool EffectiveMapPageCache => MapPageCacheEnabled &&
        !IsShaderFeatureDisabled("MapPageCache");

    /// <summary>
    /// Number of layers in the GL_TEXTURE_2D_ARRAY used for map page
    /// rendering. Each layer holds one 256x256 page. 128 covers most
    /// viewport sizes at normal zoom; raise for extreme view distances.
    /// </summary>
    public static int MapPageCacheMaxLayers = 128;

    /// <summary>
    /// Use BC7 compressed textures (GL_ARB_texture_compression_bptc) for
    /// map pages when the GPU supports it. Cuts VRAM 4x and upload bandwidth
    /// proportionally. Falls back to RGBA8 when the extension is absent.
    /// </summary>
    public static bool MapPageCacheBc7 = true;

    /// <summary>
    /// Runtime flag: true when the GPU reports GL_ARB_texture_compression_bptc.
    /// Set at startup, not persisted.
    /// </summary>
    public static volatile bool MapPageCacheBc7Supported;

    /// <summary>
    /// Generate approximate biome-colored map tiles for chunks the player
    /// has not explored. Uses the world seed plus climate, ocean, and forest
    /// region maps to produce a low-fidelity terrain overview. The pregen
    /// pixels carry a desaturation tint so the player can distinguish them
    /// from real explored terrain at a glance. Default false (opt-in).
    /// </summary>
    public static bool MapPageCachePregen = false;

    /// <summary>
    /// Enables the parallel read-only SQLite connection pool for chunk column
    /// loading (OptimumChunkReadPool). In singleplayer, DB I/O dominates chunk
    /// thread time; the pool fans the per-Y-level SELECT queries out across
    /// several read-only connections in WAL mode. Default true.
    /// </summary>
    /// <summary>
    /// Issue #612: enables parallel chunk meshing across multiple dedicated
    /// ChunkTesselator worker threads. Disable to force single-worker meshing.
    /// Default true.
    /// </summary>
    public static bool MultiWorkerTesselationEnabled = true;

    /// <summary>
    /// Issue #612: number of chunk meshing worker threads when
    /// MultiWorkerTesselationEnabled is true. Values &lt;= 0 select automatic
    /// sizing via <see cref="GetEffectiveTesselationWorkers(int, bool)"/>;
    /// positive values are clamped to [1, 8] and bounded by TesselationWorkerCap.
    /// </summary>
    public static int TesselationWorkers = 0;

    /// <summary>
    /// Resolves the active chunk meshing worker count for the host processor
    /// count, respecting MultiWorkerTesselationEnabled and TesselationWorkerCap.
    /// Defaults to multiplayer sizing (no integrated server threads).
    /// </summary>
    public static int GetEffectiveTesselationWorkers(int logicalProcessors) =>
        GetEffectiveTesselationWorkers(logicalProcessors, isSingleplayer: false);

    /// <summary>
    /// Resolves the active chunk meshing worker count for the host processor
    /// count and session mode, respecting MultiWorkerTesselationEnabled and
    /// TesselationWorkerCap. In singleplayer, an integrated server, its worldgen
    /// pipeline, and the SQLite chunk read pool share the same CPU alongside the
    /// render and OpenGL driver threads, so auto sizing selects 1 on &lt;= 8
    /// threads, 2 on 9 to 12, 3 on 13 to 16, and 4 on 17+. In multiplayer,
    /// auto sizing selects 1 on &lt;= 3 threads, 2 on 4 to 6, 3 on 7, and 4 on 8+.
    /// </summary>
    public static int GetEffectiveTesselationWorkers(int logicalProcessors, bool isSingleplayer)
    {
        if (!MultiWorkerTesselationEnabled) return 1;
        int cap = Math.Max(1, TesselationWorkerCap);
        int requested = TesselationWorkers > 0
            ? Math.Clamp(TesselationWorkers, 1, 8)
            : isSingleplayer
                ? logicalProcessors switch
                {
                    <= 8 => 1,
                    <= 12 => 2,
                    <= 16 => 3,
                    _ => 4
                }
                : logicalProcessors switch
                {
                    <= 3 => 1,
                    <= 6 => 2,
                    7 => 3,
                    _ => 4
                };
        return Math.Min(requested, cap);
    }

    public static bool ChunkReadPoolEnabled = true;

    /// <summary>
    /// Number of read-only SQLite connections in the chunk read pool.
    /// Clamped to [1, 8] by OptimumChunkReadPool itself. Default 4.
    /// </summary>
    public static int ChunkReadPoolWorkers = 4;

    /// <summary>
    /// Computes the effective number of read workers based on logical processor count
    /// and whether this is a dedicated server or integrated singleplayer client.
    /// In singleplayer, dedicating too many threads to DB I/O and deserialization starves
    /// the client render and tesselator threads on CPUs with 8 or fewer cores (e.g. 6-core/6-thread).
    /// </summary>
    public static int GetEffectiveChunkReadPoolWorkers(int logicalProcessors, bool isDedicatedServer)
    {
        if (!ChunkReadPoolEnabled) return 0;
        if (!isDedicatedServer)
        {
            return logicalProcessors switch
            {
                <= 4 => 1,
                <= 6 => 2,
                <= 8 => 3,
                _ => Math.Min(ChunkReadPoolWorkers, Math.Min(6, logicalProcessors / 3))
            };
        }
        return Math.Min(ChunkReadPoolWorkers, Math.Min(8, Math.Max(2, logicalProcessors / 2)));
    }

    /// <summary>
    /// Adaptive chunk generation radius: reduces the effective view radius
    /// under gen-queue pressure (player exploring fast) so fewer columns
    /// queue at once. Recovers to full radius when the queue drains.
    /// Default OFF. When enabled in singleplayer, reduces view radius under
    /// gen pressure to ease chunk generation queue.
    /// </summary>
    public static bool AdaptiveRadiusEnabled = false;

    /// <summary>
    /// Effective state used by the radius controller: the user's preference, minus any hold an
    /// interop requester (Komet's adaptive chunk inflow, or Optimum's own probe of it) put on
    /// the feature. The persisted preference is never rewritten, so releasing the request
    /// restores the configured behaviour on the next tick.
    /// </summary>
    public static bool EffectiveAdaptiveRadiusEnabled =>
        AdaptiveRadiusEnabled && !VsModInterop.IsYielded(VsModInterop.FeatureAdaptiveRadius);

    /// <summary>
    /// Floor radius in chunks: the controller never drops below this value.
    /// 4 chunks = 128 blocks = still enough to avoid visible pop-in at
    /// normal walk speed.
    /// </summary>
    public static int AdaptiveRadiusFloor = 4;

    /// <summary>
    /// When the EWMA-smoothed queue depth exceeds this count, the controller
    /// shrinks the radius by 1 per tick. Default 60 = ~2x the typical
    /// steady-state queue when walking at normal speed.
    /// </summary>
    public static int AdaptiveRadiusHighThreshold = 60;

    /// <summary>
    /// When the smoothed queue depth falls below this count, the controller
    /// recovers the radius by 1 per tick. Default 20 = the queue has drained
    /// enough to safely grow the radius back.
    /// </summary>
    public static int AdaptiveRadiusLowThreshold = 20;

    /// <summary>
    /// Runtime-only: the current effective max chunk radius after adaptive
    /// scaling. Written by OptimumAdaptiveRadiusController.Tick(), read by
    /// ServerSystemSendChunks to cap how far out it requests chunks. When
    /// AdaptiveRadiusEnabled is false, stays at int.MaxValue (no cap).
    /// Not persisted.
    /// </summary>
    public static volatile int AdaptiveRadiusEffective = int.MaxValue;

    public const int DefaultLaunchTaskBudgetMs = 12;
    public const int MinLaunchTaskBudgetMs = 1;
    public const int MaxLaunchTaskBudgetMs = 500;

    /// <summary>
    /// When true, ExecuteMainThreadTasks drains multiple launch tasks per frame
    /// within LaunchTaskBudgetMs (yielding immediately on self-re-enqueuing polling tasks).
    /// When false, vanilla one-per-frame behavior.
    /// </summary>
    public static volatile bool LaunchTaskBudgetEnabled = true;

    /// <summary>
    /// Per-frame time budget in milliseconds for draining launch tasks.
    /// Clamped [1, 500]. Only effective when LaunchTaskBudgetEnabled is true.
    /// Default 12 ms leaves headroom for loading-screen rendering within a 60 Hz frame.
    /// </summary>
    public static volatile int LaunchTaskBudgetMs = DefaultLaunchTaskBudgetMs;

    /// <summary>
    /// Schema version persisted in optimum.json for one-time default migrations.
    /// v0 (absent in optimum.json): v0.4.7/v0.4.8 configs where MainThreadTaskBudgetEnabled defaulted to true.
    /// v1 (Issue #888): one-time migration resets legacy MainThreadTaskBudgetEnabled=true to false,
    /// while preserving explicit opt-in on subsequent edits where ConfigVersion >= 1.
    /// </summary>
    public const int CurrentConfigVersion = 1;
    public static int ConfigVersion = CurrentConfigVersion;

    public const int DefaultMainThreadTaskBudgetMs = 4;
    public const int MinMainThreadTaskBudgetMs = 1;
    public const int MaxMainThreadTaskBudgetMs = 100;
    public const int MainThreadTaskBacklogThreshold = 64;
    public const int MainThreadTaskBacklogMultiplier = 2;
    public const int MainThreadTaskCriticalBacklogThreshold = 256;
    public const int MainThreadTaskCriticalBacklogMultiplier = 4;

    /// <summary>
    /// Issue #888: Opt-in per-frame time budget for active in-world MainThreadTasks.
    /// Defaults to false because vanilla's MainThreadTasks is a synchronous cross-thread
    /// marshaling queue (chunk commits, tessellation-blocking atlas creation, network-blocking
    /// block updates, and mod GL handshakes) where global deferral regresses world-join
    /// streaming and 1% low frame times. When explicitly enabled, executes at least one task
    /// per frame and scales up under deep backlogs while preserving strict FIFO order.
    /// Bypassed during loading, pause, unfocus, and session exit.
    /// </summary>
    public static volatile bool MainThreadTaskBudgetEnabled = false;

    /// <summary>
    /// Per-frame time budget in milliseconds for draining in-world MainThreadTasks
    /// when MainThreadTaskBudgetEnabled is explicitly enabled.
    /// Clamped [1, 100]. Scales 2x above 64 queued tasks and 4x above 256 queued tasks.
    /// </summary>
    public static volatile int MainThreadTaskBudgetMs = DefaultMainThreadTaskBudgetMs;

    /// <summary>
    /// Parallelize ServerChunk.FromBytes deserialization after the read pool
    /// fetches raw bytes. Safe because each FromBytes call creates a new
    /// ServerChunk instance with no shared mutable state.
    /// </summary>
    public static volatile bool ChunkDeserializeParallel = true;

    /// <summary>
    /// Minimum chunkMapSizeY required before parallel deserialization kicks in.
    /// Below this threshold the overhead of Parallel.For exceeds serial.
    /// Clamped [2, 64].
    /// </summary>
    public static volatile int ChunkDeserializeParallelMinY = 4;

    /// <summary>
    /// Move shader asset I/O, ToText decode, and LoadShaderProgram to a
    /// background thread during loadRegisteredShaderPrograms. GL calls
    /// (Compile, SetCustomSampler) stay on the GL thread.
    /// </summary>
    public static volatile bool ShaderPreprocessParallel = true;

    /// <summary>
    /// FSR render scale: 1.0 = native (off), 0.85 = quality, 0.77 = balanced, 0.67 = performance.
    /// Multiplies ssaaLevel in SetupDefaultFrameBuffers. Disables FXAA when < 1.0.
    /// </summary>
    public static float RenderScale = 1.0f;

    /// <summary>
    /// FSR RCAS contrast-adaptive sharpness: 0.0 to 1.0. Default 0.2.
    /// </summary>
    public static float FsrSharpness = 0.2f;
    public static float OptimumFsrSharpness { get => FsrSharpness; set => FsrSharpness = value; }

    /// <summary>
    /// Issue #610: Adjust world offscreen resolution dynamically between quantized tiers
    /// (1.0, 0.85, 0.77, 0.67) over cached FBO sets using non-blocking GL_TIMESTAMP queries.
    /// Disabled by default to preserve strict native 4K sharpness unless opted in.
    /// </summary>
    public static bool DynamicRenderScaleEnabled = false;
    public static int DynamicRenderScaleTargetFps = 60;
    public static float DynamicRenderScaleMinScale = 0.67f;
    public static string DynamicRenderScaleUpscaler = "Auto";

    /// <summary>
    /// R4: cap the god-rays post-process at 100 texture samples when enabled.
    /// The disabled path sends the vanilla 180-sample limit. This option can
    /// change the post-process image, so it stays off by default.
    /// </summary>
    public const int VanillaGodRaysSampleLimit = 180;
    public const int OptimumGodRaysSampleLimit = 100;
    public static bool GodRaysSampleCapEnabled = false;
    public static int GodRaysSampleLimit => EffectiveGodRaysSampleCap
        ? OptimumGodRaysSampleLimit
        : VanillaGodRaysSampleLimit;

    // Issue #644: One-time migration to enable allowSSBOs for legacy clientsettings.json
    // files on OpenGL >= 4.3 hardware, skipping macOS and Intel Arc GPUs.
    public static bool LegacySsboMigrationEnabled = true;
    public static bool LegacySsboMigrated = false;

    // Issue #635: Skip Newtonsoft.Json LineInfoAnnotation allocation in Aggressive RAM mode
    // when DeveloperMode is off.
    public static bool IgnoreJsonLineInfoEnabled = true;
    private static int clientOptimizeRamMode;
    private static int clientDeveloperMode;

    public static int ClientOptimizeRamMode => Volatile.Read(ref clientOptimizeRamMode);
    public static bool ClientDeveloperMode => Volatile.Read(ref clientDeveloperMode) != 0;
    public static bool EffectiveIgnoreJsonLineInfo =>
        IgnoreJsonLineInfoEnabled
        && Volatile.Read(ref clientOptimizeRamMode) == 2
        && Volatile.Read(ref clientDeveloperMode) == 0;

    public static void SetClientJsonLineInfoState(int optimizeRamMode, bool developerMode)
    {
        Volatile.Write(ref clientOptimizeRamMode, optimizeRamMode);
        Volatile.Write(ref clientDeveloperMode, developerMode ? 1 : 0);
    }

    // Issue #637: Serialize and compress ServerAssets once, releasing the unserialized
    // Packet_ServerAssets tree and uncompressed buffer to eliminate heap retention.
    public static bool CompactServerAssetsEnabled = true;

    // Issue #641: Skip FirepitContentsRenderer registration and idle client ticks
    // on empty or static cold firepits until dynamic contents become active.
    public static bool FirepitIdleRendererEnabled = true;

    // Issue #645: Pause BlockEntityFirepit 100 ms / 500 ms server ticks when cold,
    // extinguished, and empty at ambient temperature until interacted with or ignited.
    public static bool FirepitIdleServerTickEnabled = true;

    // Issue #640: Reuse SoundAttributes.NatFloatOne and RandomPitch (plus static
    // Packet_NatFloat equivalents) when avg, var, dist, and zero offset match.
    public static bool ReuseCommonNatFloatEnabled = true;

    // Issue #634: Bake settled open doors, gates, trapdoors, and cabinet doors into
    // static chunk meshes so idle open doors emit zero AnimatableRenderer draw calls.
    public static bool BakeOpenDoorsEnabled = true;

    // Issue #642: Eliminate per-BlockEntity byte[], MemoryStream, BinaryReader/Writer,
    // and TreeAttribute allocations via span codecs and pooled serialization slabs.
    public static bool SpanBlockEntitySerializationEnabled = true;

    // Issue #648: Optimize /db prune and /db backuppartial SQLite queries, region
    // updates, and chunk header scanning without full protobuf deserialization.
    public static bool BatchedDbMaintenanceEnabled = true;

    // Issue #649: Reduce per-packet buffer churn in TCP/UDP networking and per-file
    // decoder state allocations in OggDecoder/LoadSoundsInitial.
    public static bool NetworkAndAudioBufferReuseEnabled = true;

    internal static bool IsIntelArcRenderer(string? glRenderer)
    {
        return !string.IsNullOrEmpty(glRenderer)
            && glRenderer.Contains("Arc(TM)", StringComparison.OrdinalIgnoreCase);
    }

    internal static bool TryParseGlMajorMinor(string? versionString, out int major, out int minor)
    {
        major = 0;
        minor = 0;
        if (string.IsNullOrWhiteSpace(versionString))
        {
            return false;
        }
        int i = 0;
        while (i < versionString.Length && !char.IsDigit(versionString[i]))
        {
            i++;
        }
        int majorStart = i;
        while (i < versionString.Length && char.IsDigit(versionString[i]))
        {
            i++;
        }
        if (i == majorStart || i >= versionString.Length || versionString[i] != '.')
        {
            return false;
        }
        if (!int.TryParse(versionString.AsSpan(majorStart, i - majorStart), NumberStyles.None, CultureInfo.InvariantCulture, out major))
        {
            return false;
        }
        int minorStart = i + 1;
        int minorEnd = minorStart;
        while (minorEnd < versionString.Length && char.IsDigit(versionString[minorEnd]))
        {
            minorEnd++;
        }
        if (minorEnd == minorStart)
        {
            return false;
        }
        return int.TryParse(versionString.AsSpan(minorStart, minorEnd - minorStart), NumberStyles.None, CultureInfo.InvariantCulture, out minor);
    }

    internal static bool TryParseGlslVersion(string? glslVersionString, out int glslVersion)
    {
        glslVersion = 0;
        if (!TryParseGlMajorMinor(glslVersionString, out int major, out int minor))
        {
            return false;
        }
        glslVersion = minor < 10 ? major * 100 + minor * 10 : major * 100 + minor;
        return true;
    }

    public static bool EvaluateLegacySsboMigration(
        bool currentAllowSsbo,
        bool isMac,
        string? glVersionString,
        string? glslVersionString,
        string? glRenderer,
        out bool markMigrated,
        out string? diagnosticMessage)
    {
        markMigrated = false;
        diagnosticMessage = null;

        if (!LegacySsboMigrationEnabled || LegacySsboMigrated)
        {
            return false;
        }

        if (currentAllowSsbo)
        {
            markMigrated = true;
            return false;
        }

        if (isMac)
        {
            diagnosticMessage = "[Optimum] Legacy allowSSBOs migration skipped: macOS is excluded.";
            return false;
        }

        if (!TryParseGlMajorMinor(glVersionString, out int glMajor, out int glMinor)
            || glMajor < 4 || (glMajor == 4 && glMinor < 3))
        {
            diagnosticMessage = $"[Optimum] Legacy allowSSBOs migration skipped: OpenGL '{glVersionString ?? "unknown"}' is below 4.3.";
            return false;
        }

        if (TryParseGlslVersion(glslVersionString, out int glslVersion) && glslVersion < 430)
        {
            diagnosticMessage = $"[Optimum] Legacy allowSSBOs migration skipped: GLSL {glslVersion} is below 430.";
            return false;
        }

        if (IsIntelArcRenderer(glRenderer))
        {
            diagnosticMessage = $"[Optimum] Legacy allowSSBOs migration skipped: Intel Arc GPU safeguard ({glRenderer}).";
            return false;
        }

        markMigrated = true;
        diagnosticMessage = $"[Optimum] Migrated legacy clientsettings.json allowSSBOs=false -> true (OpenGL {glMajor}.{glMinor}, renderer '{glRenderer ?? "unknown"}').";
        return true;
    }

    // Compatibility state comes from the launcher's metadata scan. It stays
    // outside OptimumConfigData so a mod cannot make a runtime fallback
    // persistent by changing its shader files.
    private static readonly HashSet<string> _shaderCompatibilityDisabledFeatures = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, List<string>> _shaderCompatibilityFeatureReasons = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, List<string>> _shaderCompatibilityFeatureSources = new(StringComparer.OrdinalIgnoreCase);
    private static readonly Dictionary<string, List<string>> _shaderCompatibilityFeatureMods = new(StringComparer.OrdinalIgnoreCase);
    private static readonly List<string> _shaderCompatibilityScanErrors = [];
    private static bool _shaderCompatibilityReportStale;
    private static bool _shaderCompatibilityScanFailed;
    private static bool _shaderCompatibilityReportMissing;
    private static bool _greedyMeshVertexShaderReady;
    private static bool _greedyMeshFragmentShaderReady;
    private static volatile bool _ssaoDepthPositionRuntimeCompatible = true;
    private static string? _shaderCompatibilityFingerprint;
    private static string? _dataPath;

    public static string NormalizeGuiRenderBackend(string? backend)
    {
        if (string.Equals(backend, GuiRenderBackendSkiaCpu, StringComparison.OrdinalIgnoreCase))
            return GuiRenderBackendSkiaCpu;
        if (string.Equals(backend, GuiRenderBackendCairo, StringComparison.OrdinalIgnoreCase))
            return GuiRenderBackendCairo;
        return GuiRenderBackendSkiaGpu;
    }

    public static void SetGuiRenderBackend(string? backend, bool save = false)
    {
        string normalized = NormalizeGuiRenderBackend(backend);
        GuiRenderBackend = normalized;
        GuiGpuRenderEnabled = string.Equals(normalized, GuiRenderBackendSkiaGpu, StringComparison.Ordinal);
        if (GuiGpuRenderEnabled)
        {
            ResetGuiGpuRevocation();
        }
        if (save)
        {
            Save();
        }
    }

    public static void ResetGuiGpuRevocation()
    {
        System.Threading.Volatile.Write(ref guiGpuCertificationRevoked, 0);
        if (GuiGpuCertificationWaived && guiGpuVendor == null)
        {
            System.Threading.Volatile.Write(ref guiGpuCertificationPassed, 1);
        }
    }

    public static bool DowngradeGuiRenderBackend(string targetBackend)
    {
        string normalizedTarget = NormalizeGuiRenderBackend(targetBackend);
        string current = GetEffectiveConfiguredGuiRenderBackend();
        if (GetGuiRenderBackendRank(normalizedTarget) >= GetGuiRenderBackendRank(current))
        {
            return false;
        }

        SetGuiRenderBackend(normalizedTarget, save: true);
        return true;
    }

    public static bool OnGuiGpuBackendFailure() => DowngradeGuiRenderBackend(GuiRenderBackendSkiaCpu);

    public static bool OnGuiSkiaCpuBackendFailure() => DowngradeGuiRenderBackend(GuiRenderBackendCairo);

    private static string GetEffectiveConfiguredGuiRenderBackend()
    {
        string normalized = NormalizeGuiRenderBackend(GuiRenderBackend);
        if (GuiGpuRenderEnabled)
        {
            return GuiRenderBackendSkiaGpu;
        }
        if (string.Equals(normalized, GuiRenderBackendSkiaGpu, StringComparison.Ordinal))
        {
            return GuiRenderBackendCairo;
        }
        return normalized;
    }

    private static int GetGuiRenderBackendRank(string backend) => backend switch
    {
        GuiRenderBackendSkiaGpu => 2,
        GuiRenderBackendSkiaCpu => 1,
        _ => 0,
    };

    public static bool GuiGpuRenderRequested => GuiGpuRenderEnabled || environmentGuiGpuRender;

    public static bool GuiSkiaCpuRequested => !GuiGpuRenderRequested &&
        string.Equals(NormalizeGuiRenderBackend(GuiRenderBackend), GuiRenderBackendSkiaCpu, StringComparison.Ordinal);

    private static int guiGpuCertificationRevoked;
    public static bool GuiGpuCertificationWaived { get; set; } = true;
    public static bool IsGuiGpuCertificationWaivedWithoutCertificate => GuiGpuCertificationWaived && guiGpuVendor == null;

    internal static bool GuiGpuCertificationPassed => System.Threading.Volatile.Read(ref guiGpuCertificationPassed) != 0;

    public static bool GuiGpuRecordingEligible => GuiGpuRenderRequested &&
        System.Threading.Volatile.Read(ref guiGpuCertificationRevoked) == 0 &&
        (GuiGpuCertificationWaived || System.Threading.Volatile.Read(ref guiGpuCertificationPassed) != 0);

    private static string? guiGpuVendor;
    private static string? guiGpuRenderer;
    private static string? guiGpuVersion;
    private static int guiGpuMajor;
    private static int guiGpuMinor;
    private static int guiGpuProfileMask;
    private static int guiGpuContextFlags;

    internal static void SetGuiGpuCertificationPassed(bool passed, string? vendor, string? renderer, string? version,
        int major, int minor, int profileMask, int contextFlags)
    {
        guiGpuVendor = passed ? vendor : null;
        guiGpuRenderer = passed ? renderer : null;
        guiGpuVersion = passed ? version : null;
        guiGpuMajor = passed ? major : 0;
        guiGpuMinor = passed ? minor : 0;
        guiGpuProfileMask = passed ? profileMask : 0;
        guiGpuContextFlags = passed ? contextFlags : 0;
        System.Threading.Volatile.Write(ref guiGpuCertificationPassed, passed ? 1 : 0);
        System.Threading.Volatile.Write(ref guiGpuCertificationRevoked, passed ? 0 : 1);
    }

    internal static bool GuiGpuDeviceMatches(string vendor, string renderer, string version,
        int major, int minor, int profileMask, int contextFlags) =>
        GuiGpuRecordingEligible && (
            (GuiGpuCertificationWaived && guiGpuVendor == null) || (
                string.Equals(guiGpuVendor, vendor, StringComparison.Ordinal) &&
                string.Equals(guiGpuRenderer, renderer, StringComparison.Ordinal) &&
                string.Equals(guiGpuVersion, version, StringComparison.Ordinal) &&
                guiGpuMajor == major && guiGpuMinor == minor &&
                guiGpuProfileMask == profileMask && guiGpuContextFlags == contextFlags));

    internal static void RevokeGuiGpuCertification()
    {
        System.Threading.Volatile.Write(ref guiGpuCertificationRevoked, 1);
        SetGuiGpuCertificationPassed(false, null, null, null, 0, 0, 0, 0);
    }

    public static bool EffectiveGuiGpuRender => GuiGpuRecordingEligible && System.Threading.Volatile.Read(ref guiGpuBackendProbePassed) != 0;

    internal static void SetGuiGpuBackendProbePassed(bool passed) => System.Threading.Volatile.Write(ref guiGpuBackendProbePassed, passed ? 1 : 0);

    public static bool EffectiveGreedyMesh => GreedyMeshEnabled &&
        !IsShaderFeatureDisabled("GreedyMesh") &&
        _greedyMeshVertexShaderReady && _greedyMeshFragmentShaderReady;

    public static float EffectiveRenderScale =>
        IsShaderFeatureDisabled("RenderScale") || OptimumCompatibilityGuard.IsKometVulkanActive ? 1.0f : RenderScale;

    public static bool EffectiveDynamicRenderScale =>
        DynamicRenderScaleEnabled && !IsShaderFeatureDisabled("RenderScale") && !OptimumCompatibilityGuard.IsKometVulkanActive;

    public static bool EffectiveGodRaysSampleCap => GodRaysSampleCapEnabled &&
        !IsShaderFeatureDisabled("GodRaysSampleCap");

    public static bool EffectiveEntityLightBatch => EntityLightBatchEnabled &&
        !IsShaderFeatureDisabled("EntityLightBatch");

    public static bool EffectiveEntityShaderStateCache => EntityShaderStateCacheEnabled &&
        !IsShaderFeatureDisabled("EntityShaderStateCache");

    public static bool EffectiveOit => !IsShaderFeatureDisabled("Oit");

    public static bool EffectiveShaderPreprocessParallel => ShaderPreprocessParallel &&
        !IsShaderFeatureDisabled("ShaderPreprocessParallel");

    public static bool EffectiveSsaoDepthPosition => SsaoDepthPositionEnabled &&
        !IsShaderFeatureDisabled("SsaoDepthPosition") &&
        _ssaoDepthPositionRuntimeCompatible &&
        !OptimumCompatibilityGuard.IsKometVulkanActive;

    public static bool IsShaderFeatureDisabled(string feature) =>
        _shaderCompatibilityScanFailed || _shaderCompatibilityDisabledFeatures.Contains(feature);

    public static bool IsShaderCompatibilityReportMissing => _shaderCompatibilityReportMissing;
    public static bool IsShaderCompatibilityScanFailed => _shaderCompatibilityScanFailed;

    // The report was written by an older Optimum, so mod names may be missing
    // or approximate until the launcher rescans.
    public static bool IsShaderCompatibilityReportStale => _shaderCompatibilityReportStale;

    public static IReadOnlyCollection<string> ShaderCompatibilityDisabledFeatures => _shaderCompatibilityDisabledFeatures;

    public static string ShaderCompatibilityReportStatus
    {
        get
        {
            if (IsShaderCompatibilityReportMissing) return "missing";
            if (IsShaderCompatibilityScanFailed) return "scan_failed";
            if (IsShaderCompatibilityReportStale) return "stale";
            return "clean";
        }
    }

    // Display names of the mods that blocked the feature, without file paths
    // (those stay in GetShaderFeatureBlockReason for diagnostics).
    public static string GetShaderFeatureBlockMods(string feature) =>
        _shaderCompatibilityFeatureMods.TryGetValue(feature, out List<string>? mods) ? string.Join(", ", mods) : string.Empty;


    public static string GetShaderFeatureBlockReason(string feature)
    {
        if (!IsShaderFeatureDisabled(feature)) return string.Empty;
        var reasons = _shaderCompatibilityFeatureReasons.TryGetValue(feature, out List<string>? values)
            ? values
            : [];
        var sources = _shaderCompatibilityFeatureSources.TryGetValue(feature, out List<string>? owners)
            ? owners
            : [];
        var details = new List<string>();
        if (_shaderCompatibilityScanFailed)
        {
            details.Add(_shaderCompatibilityScanErrors.Count > 0
                ? $"Compatibility scan failed: {string.Join("; ", _shaderCompatibilityScanErrors)}"
                : "Compatibility scan failed; this feature is disabled for safety.");
        }
        details.AddRange(reasons);
        if (sources.Count > 0) details.Add($"Source: {string.Join(", ", sources)}.");
        if (details.Count == 0) details.Add("Disabled by the shader compatibility scan.");
        return string.Join(" ", details);
    }

    public static void SetGreedyMeshShaderAbi(bool vertexShaderReady, bool fragmentShaderReady)
    {
        _greedyMeshVertexShaderReady = vertexShaderReady;
        _greedyMeshFragmentShaderReady = fragmentShaderReady;
        GreedyMeshShadersCompiledOn = vertexShaderReady && fragmentShaderReady;
    }

    public static void SetSsaoDepthPositionRuntimeCompatible(bool compatible)
    {
        _ssaoDepthPositionRuntimeCompatible = compatible;
    }

    public static void ResetShaderCompatibilityAfterReload()
    {
        SetGreedyMeshShaderAbi(false, false);
        _ssaoDepthPositionRuntimeCompatible = true;
    }

    public static void ResetShaderCompatibilityForTests()
    {
        _shaderCompatibilityDisabledFeatures.Clear();
        _shaderCompatibilityFeatureReasons.Clear();
        _shaderCompatibilityFeatureSources.Clear();
        _shaderCompatibilityFeatureMods.Clear();
        _shaderCompatibilityScanErrors.Clear();
        _shaderCompatibilityScanFailed = false;
        _shaderCompatibilityReportMissing = false;
        _shaderCompatibilityReportStale = false;
        _shaderCompatibilityFingerprint = null;
        ResetShaderCompatibilityAfterReload();
    }

    private static void LoadShaderCompatibilityReport()
    {
        _shaderCompatibilityDisabledFeatures.Clear();
        _shaderCompatibilityFeatureReasons.Clear();
        _shaderCompatibilityFeatureSources.Clear();
        _shaderCompatibilityFeatureMods.Clear();
        _shaderCompatibilityScanErrors.Clear();
        _shaderCompatibilityScanFailed = false;
        _shaderCompatibilityReportMissing = false;
        _shaderCompatibilityReportStale = false;
        _shaderCompatibilityFingerprint = null;
        ResetShaderCompatibilityAfterReload();

        if (_dataPath == null)
        {
            _shaderCompatibilityReportMissing = true;
            return;
        }

        string reportPath = Path.Combine(_dataPath, ".optimum", "shader-compatibility.json");
        try
        {
            if (!File.Exists(reportPath))
            {
                _shaderCompatibilityReportMissing = true;
                return;
            }

            string json = File.ReadAllText(reportPath);
            var report = JsonSerializer.Deserialize<ShaderCompatibilityState>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            if (report == null)
            {
                _shaderCompatibilityScanFailed = true;
                _shaderCompatibilityScanErrors.Add("The compatibility report is empty.");
                return;
            }

            if (report.DisabledFeatures != null)
            {
                foreach (string? feature in report.DisabledFeatures)
                {
                    if (!string.IsNullOrWhiteSpace(feature)) _shaderCompatibilityDisabledFeatures.Add(feature);
                }
            }

            _shaderCompatibilityScanFailed = report.ScanFailed;
            _shaderCompatibilityFingerprint = report.Fingerprint;
            if (report.FeatureReasons != null)
                foreach (var (feature, reasons) in report.FeatureReasons)
                    if (reasons != null) _shaderCompatibilityFeatureReasons[feature] = reasons.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (report.FeatureSources != null)
                foreach (var (feature, sources) in report.FeatureSources)
                    if (sources != null) _shaderCompatibilityFeatureSources[feature] = sources.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (report.ScanErrors != null) _shaderCompatibilityScanErrors.AddRange(report.ScanErrors.Where(x => !string.IsNullOrWhiteSpace(x)));
            if (report.FeatureMods != null)
                foreach (var (feature, mods) in report.FeatureMods)
                    if (mods != null) _shaderCompatibilityFeatureMods[feature] = mods.Where(x => !string.IsNullOrWhiteSpace(x)).ToList();
            if (report.SchemaVersion < CurrentShaderReportSchemaVersion)
            {
                // Older reports carry no per-feature mod names. List every mod
                // that ships shaders or render hooks, which is a superset of the
                // real cause, and tell the player to refresh the scan.
                _shaderCompatibilityReportStale = true;
                if (!_shaderCompatibilityScanFailed && report.Sources != null)
                {
                    var approximate = report.Sources
                        .Where(x => !string.IsNullOrWhiteSpace(x.Name) && ((x.ShaderFiles?.Count ?? 0) > 0 || (x.Indicators?.Any(IsShaderHookIndicator) ?? false)))
                        .Select(x => x.Name!)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    foreach (string feature in _shaderCompatibilityDisabledFeatures)
                        if (!_shaderCompatibilityFeatureMods.ContainsKey(feature)) _shaderCompatibilityFeatureMods[feature] = approximate;
                }
            }

            if (report.Sources != null && report.Sources.Count > 0)
            {
                var specificSources = report.Sources.Where(s => !string.IsNullOrWhiteSpace(s.SourcePath)).ToList();
                if (specificSources.Count > 0 && specificSources.All(s => !IsSourcePathPresent(s.SourcePath)) && !report.ScanFailed)
                {
                    _shaderCompatibilityDisabledFeatures.Clear();
                    _shaderCompatibilityFeatureMods.Clear();
                    _shaderCompatibilityFeatureReasons.Clear();
                    _shaderCompatibilityFeatureSources.Clear();
                    _shaderCompatibilityReportStale = true;
                }
            }
        }
        catch (Exception)
        {
            _shaderCompatibilityDisabledFeatures.Clear();
            _shaderCompatibilityFeatureReasons.Clear();
            _shaderCompatibilityFeatureSources.Clear();
            _shaderCompatibilityFeatureMods.Clear();
            _shaderCompatibilityScanErrors.Clear();
            _shaderCompatibilityScanFailed = true;
            _shaderCompatibilityScanErrors.Add("The compatibility report could not be read.");
            _shaderCompatibilityFingerprint = null;
        }
    }

    public static void ReloadShaderCompatibilityReport()
    {
        LoadShaderCompatibilityReport();
    }

    private static bool IsSourcePathPresent(string? sourcePath)
    {
        if (string.IsNullOrWhiteSpace(sourcePath)) return true;
        if (Path.IsPathRooted(sourcePath) && (File.Exists(sourcePath) || Directory.Exists(sourcePath))) return true;
        if (_dataPath != null)
        {
            string p = Path.Combine(_dataPath, sourcePath);
            if (File.Exists(p) || Directory.Exists(p)) return true;
        }
        string? baseDir = AppContext.BaseDirectory;
        if (baseDir != null)
        {
            string p = Path.Combine(baseDir, sourcePath);
            if (File.Exists(p) || Directory.Exists(p)) return true;
        }
        return false;
    }

    public static bool RefreshShaderCompatibilityIfStale(string? dataPath, string? gameDir)
        => RefreshShaderCompatibilityIfStale(dataPath, gameDir, null);

    public static bool RefreshShaderCompatibilityIfStale(string? dataPath, string? gameDir, IEnumerable<string>? disabledMods)
    {
        if (string.IsNullOrWhiteSpace(dataPath)) return false;
        string reportPath = Path.Combine(dataPath, ".optimum", "shader-compatibility.json");
        bool needsRescan = false;

        if (!File.Exists(reportPath))
        {
            needsRescan = true;
        }
        else
        {
            try
            {
                string json = File.ReadAllText(reportPath);
                var report = JsonSerializer.Deserialize<ShaderCompatibilityState>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });

                if (report == null || report.SchemaVersion < CurrentShaderReportSchemaVersion)
                {
                    needsRescan = true;
                }
                else if (report.Sources != null && report.Sources.Count > 0)
                {
                    foreach (var src in report.Sources)
                    {
                        if (!string.IsNullOrWhiteSpace(src.SourcePath))
                        {
                            string p1 = Path.Combine(dataPath, src.SourcePath);
                            string? p2 = gameDir != null ? Path.Combine(gameDir, src.SourcePath) : null;
                            if (!File.Exists(p1) && !Directory.Exists(p1) && (p2 == null || (!File.Exists(p2) && !Directory.Exists(p2))))
                            {
                                needsRescan = true;
                                break;
                            }
                        }
                    }
                }
            }
            catch
            {
                needsRescan = true;
            }
        }

        if (needsRescan)
        {
            try
            {
                string targetGameDir = !string.IsNullOrWhiteSpace(gameDir) ? gameDir : AppContext.BaseDirectory;
                var freshReport = Optimum.Launcher.ShaderCompatibilityScanner.Scan(dataPath, targetGameDir, Version, disabledMods);
                Optimum.Launcher.ShaderCompatibilityScanner.SaveReport(dataPath, freshReport);
                SetDataPath(dataPath);
                return true;
            }
            catch
            {
                return false;
            }
        }

        return false;
    }

    public static void RefreshShaderCompatibility(string? dataPath = null, string? gameDir = null, IEnumerable<string>? disabledMods = null)
    {
        string? targetDataPath = !string.IsNullOrWhiteSpace(dataPath) ? dataPath : (_dataPath ?? GamePaths.DataPath);
        if (string.IsNullOrWhiteSpace(targetDataPath)) return;
        string targetGameDir = !string.IsNullOrWhiteSpace(gameDir) ? gameDir : AppContext.BaseDirectory;

        try
        {
            var freshReport = Optimum.Launcher.ShaderCompatibilityScanner.Scan(targetDataPath, targetGameDir, Version, disabledMods);
            Optimum.Launcher.ShaderCompatibilityScanner.SaveReport(targetDataPath, freshReport);
            SetDataPath(targetDataPath);
        }
        catch
        {
            // Defensive: rescan failure should not crash game
        }
    }

    public static void RefreshCompatibilityAfterModReload(IEnumerable<string>? disabledMods = null, IModLoader? modLoader = null)
    {
        try
        {
            RefreshShaderCompatibility(null, null, disabledMods);
            OptimumCompatibilityGuard.ResetDetection();
            OptimumCompatibilityGuard.RunDetection(modLoader, null, disabledMods);
        }
        catch
        {
            // Defensive
        }
    }

    private static string? _configPath;

    public static void SetRepulsionDistance(int blocks)
    {
        RepulsionDistance = blocks;
        RepulsionDistanceSq = (double)blocks * blocks;
    }

    public static void SetChiselLodDistance(int blocks)
    {
        int clamped = Math.Max(48, blocks);
        ChiselLodDistance = clamped;
        ChiselLodDistanceSq = (double)clamped * clamped;
    }

    /// <summary>
    /// Resolves the worker count from the persisted policy ("auto", "serial", "1"-"3").
    /// Serial on systems with 8 or fewer logical processors (APU/iGPU saturation).
    /// 1 worker on 8+ core systems with headroom for parallel terrain generation.
    /// </summary>
    public static int GetWorldgenWorkerCount(int logicalProcessors, bool reducedServerThreads)
    {
        if (reducedServerThreads) return 0;

        string policy = WorldgenWorkerPolicy ?? "auto";
        return policy switch
        {
            "serial" or "0" => 0,
            "1" => 1,
            "2" => Math.Min(2, Math.Max(0, logicalProcessors / 4 - 1)),
            "3" => Math.Min(3, Math.Max(0, logicalProcessors / 4 - 1)),
            _ => logicalProcessors > 8 ? 1 : 0, // "auto"
        };
    }

    /// <summary>
    /// Worker ceiling for adaptive scaling. Returns 0 when serial, otherwise
    /// the configured or auto-detected ceiling.
    /// </summary>
    public static int GetWorldgenWorkerCeiling(int logicalProcessors, bool reducedServerThreads)
    {
        if (reducedServerThreads) return 0;

        string policy = WorldgenWorkerPolicy ?? "auto";
        return policy switch
        {
            "serial" or "0" => 0,
            "1" => 1,
            "2" => 2,
            "3" => 3,
            _ => logicalProcessors > 8 ? 2 : 0, // "auto" ceiling
        };
    }

    /// <summary>
    /// Resolves the exact worker count for a diagnostic environment override.
    /// Priority: env var > config policy > auto default.
    /// Reduced-thread mode forces serial regardless.
    /// </summary>
    public static int ResolveWorldgenWorkerCount(
        int logicalProcessors,
        bool reducedServerThreads,
        string? mtOverride,
        string? workerCountOverride)
    {
        if (reducedServerThreads) return 0;

        // Env var explicit override (highest priority, for benchmarks)
        if (mtOverride == "1" && workerCountOverride != null)
        {
            return workerCountOverride switch
            {
                "1" => 1,
                "2" => 2,
                "3" => 3,
                _ => 0,
            };
        }

        // Env var explicitly disables
        if (mtOverride == "0") return 0;

        // Fall through to config-based policy
        return GetWorldgenWorkerCount(logicalProcessors, reducedServerThreads);
    }

    /// <summary>
    /// One entry per field OptimumConfigData persists, keyed by the persisted
    /// name rather than the backing static field's own identifier (they differ
    /// for a few toggles, e.g. RepulsionGateEnabled persists as RepulsionGate).
    /// Drives .optimum status and the coverage test that keeps this in sync
    /// with OptimumConfigData whenever a field gets added or removed.
    /// </summary>
    private static string GetAdaptiveRadiusToggleValue()
    {
        if (!AdaptiveRadiusEnabled) return "False";

        // Name who holds it down: the toggle shows the effective state, and "False" alone reads
        // like the user's own setting was ignored.
        string held = VsModInterop.DescribeHold(VsModInterop.FeatureAdaptiveRadius);
        return held.Length == 0 ? "True" : "False (yielded to " + held + ")";
    }

    public static (string Name, string Value)[] DescribeToggles() => new (string, string)[]
    {
        (nameof(OptimumConfigData.ConfigVersion), ConfigVersion.ToString()),
        (nameof(OptimumConfigData.EntityShadowCull), EntityShadowCull.ToString()),
        (nameof(OptimumConfigData.ShadowCullDistance), ShadowCullDistance.ToString()),
        (nameof(OptimumConfigData.DynamicLightScale), DynamicLightScale.ToString()),
        (nameof(OptimumConfigData.BackgroundFpsLimit), BackgroundFpsLimit.ToString()),
        (nameof(OptimumConfigData.PreciseFramePacing), PreciseFramePacing.ToString()),
        (nameof(OptimumConfigData.RepulsionGate), RepulsionGateEnabled.ToString()),
        (nameof(OptimumConfigData.RepulsionDistance), RepulsionDistance.ToString()),
        (nameof(OptimumConfigData.AnimBlockLod), AnimBlockLodEnabled.ToString()),
        (nameof(OptimumConfigData.AnimBlockLodFrameBudget), AnimBlockLodFrameBudget.ToString()),
        (nameof(OptimumConfigData.ShadowFarVegetation), ShadowFarVegetation.ToString()),
        (nameof(OptimumConfigData.ShadowFarReuse), ShadowFarReuseEnabled.ToString()),
        (nameof(OptimumConfigData.WeatherWindThrottle), WeatherWindThrottleEnabled.ToString()),
        (nameof(OptimumConfigData.ParticleDistanceGate), ParticleDistanceGateEnabled.ToString()),
        (nameof(OptimumConfigData.ChiselLod), ChiselLodEnabled.ToString()),
        (nameof(OptimumConfigData.ChiselLodDistance), ChiselLodDistance.ToString()),
        (nameof(OptimumConfigData.OcclusionCullingScale), OcclusionCullingScaleEnabled.ToString()),
        (nameof(OptimumConfigData.BfsChunkVisibility), BfsChunkVisibilityEnabled.ToString()),
        (nameof(OptimumConfigData.MeshPartPool), MeshPartPoolEnabled.ToString()),
        (nameof(OptimumConfigData.ItemRenderInfoReuse), ItemRenderInfoReuseEnabled.ToString()),
        (nameof(OptimumConfigData.LazyInventoryMeshes), LazyInventoryMeshesEnabled.ToString()),
        (nameof(OptimumConfigData.LazyInventoryMeshPrep), LazyInventoryMeshPrepEnabled.ToString()),
        (nameof(OptimumConfigData.DynamicLightCache), DynamicLightCacheEnabled.ToString()),
        (nameof(OptimumConfigData.EntityLightBatch), EntityLightBatchEnabled.ToString()),
        (nameof(OptimumConfigData.EntityShaderStateCache), EntityShaderStateCacheEnabled.ToString()),
        (nameof(OptimumConfigData.EntityTesselationFrameBudget), EntityTesselationFrameBudget.ToString()),
        (nameof(OptimumConfigData.EntityOutfitShapeCache), EntityOutfitShapeCacheEnabled.ToString()),
        (nameof(OptimumConfigData.EntityOutfitAnimatorCache), EntityOutfitAnimatorCacheEnabled.ToString()),
        (nameof(OptimumConfigData.EntityOutfitTexturePrewarm), EntityOutfitTexturePrewarmEnabled.ToString()),
        (nameof(OptimumConfigData.GreedyMeshEnabled), GreedyMeshEnabled.ToString()),
        (nameof(OptimumConfigData.GuiGpuRenderEnabled), GuiGpuRenderEnabled.ToString()),
        (nameof(OptimumConfigData.GuiRenderBackend), GetEffectiveConfiguredGuiRenderBackend()),
        (nameof(OptimumConfigData.GreedyMeshMaxMergeWidth), GreedyMeshMaxMergeWidth.ToString()),
        (nameof(OptimumConfigData.GreedyMeshMaxMergeHeight), GreedyMeshMaxMergeHeight.ToString()),
        (nameof(OptimumConfigData.GreedyMeshLightTolerance), GreedyMeshLightTolerance.ToString()),
        (nameof(OptimumConfigData.GreedyMeshFarDistance), GreedyMeshFarDistance.ToString()),
        (nameof(OptimumConfigData.GreedyMeshTextureGrad), GreedyMeshTextureGrad.ToString()),
        (nameof(OptimumConfigData.RenderScale), RenderScale.ToString("F2")),
        (nameof(OptimumConfigData.FsrSharpness), FsrSharpness.ToString("F2")),
        (nameof(OptimumConfigData.DynamicRenderScale), DynamicRenderScaleEnabled.ToString()),
        (nameof(OptimumConfigData.DynamicRenderScaleTargetFps), DynamicRenderScaleTargetFps.ToString(CultureInfo.InvariantCulture)),
        (nameof(OptimumConfigData.DynamicRenderScaleMinScale), DynamicRenderScaleMinScale.ToString("F2", CultureInfo.InvariantCulture)),
        (nameof(OptimumConfigData.DynamicRenderScaleUpscaler), DynamicRenderScaleUpscaler),
        (nameof(OptimumConfigData.GodRaysSampleCap), GodRaysSampleCapEnabled.ToString()),
        (nameof(OptimumConfigData.MapPageCache), MapPageCacheEnabled.ToString()),
        (nameof(OptimumConfigData.MapPageCacheMaxLayers), MapPageCacheMaxLayers.ToString()),
        (nameof(OptimumConfigData.MapPageCacheBc7), MapPageCacheBc7.ToString()),
        (nameof(OptimumConfigData.RandomTickSlice), RandomTickSliceEnabled.ToString()),
        (nameof(OptimumConfigData.WorldgenWorkStealing), WorldgenWorkStealingEnabled.ToString()),
        (nameof(OptimumConfigData.ChunkReadPoolEnabled), ChunkReadPoolEnabled.ToString()),
        (nameof(OptimumConfigData.ChunkReadPoolWorkers), ChunkReadPoolWorkers.ToString()),
        (nameof(OptimumConfigData.MultiWorkerTesselation), MultiWorkerTesselationEnabled.ToString()),
        (nameof(OptimumConfigData.TesselationWorkers), TesselationWorkers.ToString()),
        (nameof(OptimumConfigData.AdaptiveRadius), GetAdaptiveRadiusToggleValue()),
        (nameof(OptimumConfigData.AdaptiveRadiusFloor), AdaptiveRadiusFloor.ToString()),
        (nameof(OptimumConfigData.AdaptiveRadiusHighThreshold), AdaptiveRadiusHighThreshold.ToString()),
        (nameof(OptimumConfigData.AdaptiveRadiusLowThreshold), AdaptiveRadiusLowThreshold.ToString()),
        (nameof(OptimumConfigData.LaunchTaskBudgetEnabled), LaunchTaskBudgetEnabled.ToString()),
        (nameof(OptimumConfigData.LaunchTaskBudgetMs), LaunchTaskBudgetMs.ToString()),
        (nameof(OptimumConfigData.MainThreadTaskBudgetEnabled), MainThreadTaskBudgetEnabled.ToString()),
        (nameof(OptimumConfigData.MainThreadTaskBudgetMs), MainThreadTaskBudgetMs.ToString()),
        (nameof(OptimumConfigData.WorldgenWorkerPolicy), WorldgenWorkerPolicy),
        (nameof(OptimumConfigData.ChunkDeserializeParallel), ChunkDeserializeParallel.ToString()),
        (nameof(OptimumConfigData.ChunkDeserializeParallelMinY), ChunkDeserializeParallelMinY.ToString()),
        (nameof(OptimumConfigData.ShaderPreprocessParallel), ShaderPreprocessParallel.ToString()),
        (nameof(OptimumConfigData.IndirectDraw), IndirectDrawEnabled.ToString()),
        (nameof(OptimumConfigData.SimdCulling), SimdCullingEnabled.ToString()),
        (nameof(OptimumConfigData.KometGuard), KometGuardEnabled.ToString()),
        (nameof(OptimumConfigData.GlFinalizerReclaim), GlFinalizerReclaimEnabled.ToString()),
        (nameof(OptimumConfigData.MeshPoolReclaim), MeshPoolReclaimEnabled.ToString()),
        (nameof(OptimumConfigData.FrontToBackChunkSort), FrontToBackChunkSortEnabled.ToString()),
        (nameof(OptimumConfigData.ChunkFaceBucketCull), ChunkFaceBucketCullEnabled.ToString()),
        (nameof(OptimumConfigData.SsaoDepthPosition), SsaoDepthPositionEnabled.ToString()),
        (nameof(OptimumConfigData.LegacySsboMigration), LegacySsboMigrationEnabled.ToString()),
        (nameof(OptimumConfigData.LegacySsboMigrated), LegacySsboMigrated.ToString()),
        (nameof(OptimumConfigData.IgnoreJsonLineInfo), IgnoreJsonLineInfoEnabled.ToString()),
        (nameof(OptimumConfigData.CompactServerAssets), CompactServerAssetsEnabled.ToString()),
        (nameof(OptimumConfigData.FirepitIdleRenderer), FirepitIdleRendererEnabled.ToString()),
        (nameof(OptimumConfigData.FirepitIdleServerTick), FirepitIdleServerTickEnabled.ToString()),
        (nameof(OptimumConfigData.ReuseCommonNatFloat), ReuseCommonNatFloatEnabled.ToString()),
        (nameof(OptimumConfigData.BakeOpenDoors), BakeOpenDoorsEnabled.ToString()),
    };

    /// <summary>
    /// Set the data path root (e.g. GamePaths.DataPath). Call once at startup.
    /// </summary>
    public static void SetDataPath(string dataPath)
    {
        if (dataPath == null)
        {
            _dataPath = null;
            _configPath = null;
            ResetShaderCompatibilityForTests();
            return;
        }
        string dir = Path.Combine(dataPath, "ModConfig");
        Directory.CreateDirectory(dir);
        _configPath = Path.Combine(dir, "optimum.json");
        _dataPath = dataPath;
        LoadShaderCompatibilityReport();
    }

    /// <summary>
    /// Load config from optimum.json. Missing keys keep their compiled
    /// defaults. After a successful load the file is written back, so
    /// clamped values are normalized on disk and fields added since the
    /// file was written appear in it automatically; a missing file is
    /// created with the defaults on first run. A file that fails to
    /// parse is left untouched (never clobber what the user typed).
    /// </summary>
    public static void Load()
    {
        if (_configPath == null) return;

        if (!File.Exists(_configPath))
        {
            Save();
            return;
        }

        try
        {
            string json = File.ReadAllText(_configPath);
            var data = JsonSerializer.Deserialize<OptimumConfigData>(json);
            if (data == null) return;

            EntityShadowCull = data.EntityShadowCull;
            ShadowCullDistance = data.ShadowCullDistance;
            DynamicLightScale = data.DynamicLightScale;
            BackgroundFpsLimit = data.BackgroundFpsLimit;
            PreciseFramePacing = data.PreciseFramePacing;
            RepulsionGateEnabled = data.RepulsionGate;
            RepulsionDistance = data.RepulsionDistance;
            RepulsionDistanceSq = (double)data.RepulsionDistance * data.RepulsionDistance;
            AnimBlockLodEnabled = data.AnimBlockLod;
            AnimBlockLodFrameBudget = data.AnimBlockLodFrameBudget;
            ShadowFarVegetation = data.ShadowFarVegetation;
            ShadowFarReuseEnabled = data.ShadowFarReuse;
            WeatherWindThrottleEnabled = data.WeatherWindThrottle;
            ParticleDistanceGateEnabled = data.ParticleDistanceGate;
            ChiselLodEnabled = data.ChiselLod;
            ChiselLodDistance = Math.Max(48, data.ChiselLodDistance);
            ChiselLodDistanceSq = (double)ChiselLodDistance * ChiselLodDistance;
            OcclusionCullingScaleEnabled = data.OcclusionCullingScale;
            BfsChunkVisibilityEnabled = data.BfsChunkVisibility;
            MeshPartPoolEnabled = data.MeshPartPool;
            ItemRenderInfoReuseEnabled = data.ItemRenderInfoReuse;
            LazyInventoryMeshesEnabled = data.LazyInventoryMeshes;
            LazyInventoryMeshPrepEnabled = data.LazyInventoryMeshPrep;
            DynamicLightCacheEnabled = data.DynamicLightCache;
            EntityLightBatchEnabled = data.EntityLightBatch;
            EntityShaderStateCacheEnabled = data.EntityShaderStateCache;
            EntityTesselationFrameBudget = Math.Max(0, data.EntityTesselationFrameBudget);
            EntityOutfitShapeCacheEnabled = data.EntityOutfitShapeCache;
            EntityOutfitAnimatorCacheEnabled = data.EntityOutfitAnimatorCache;
            EntityOutfitTexturePrewarmEnabled = data.EntityOutfitTexturePrewarm;
            GreedyMeshEnabled = data.GreedyMeshEnabled;
            if (string.IsNullOrWhiteSpace(data.GuiRenderBackend))
            {
                SetGuiRenderBackend(data.GuiGpuRenderEnabled ? GuiRenderBackendSkiaGpu : GuiRenderBackendCairo);
            }
            else if (string.Equals(data.GuiRenderBackend, GuiRenderBackendSkiaGpu, StringComparison.OrdinalIgnoreCase) && !data.GuiGpuRenderEnabled)
            {
                SetGuiRenderBackend(GuiRenderBackendCairo);
            }
            else
            {
                SetGuiRenderBackend(data.GuiRenderBackend);
            }
            // Clamped to the tile-count encoding's ceiling (3 bits, max 8)
            // so a hand-edited optimum.json can't request a merge wider
            // than the shader can tile.
            GreedyMeshMaxMergeWidth = Math.Clamp(data.GreedyMeshMaxMergeWidth, 1, 8);
            GreedyMeshMaxMergeHeight = Math.Clamp(data.GreedyMeshMaxMergeHeight, 1, 8);
            GreedyMeshLightTolerance = Math.Clamp(data.GreedyMeshLightTolerance, 0, 4);
            GreedyMeshFarDistance = Math.Max(0, data.GreedyMeshFarDistance);
            GreedyMeshFarDistanceSq = (double)GreedyMeshFarDistance * GreedyMeshFarDistance;
            GreedyMeshTextureGrad = data.GreedyMeshTextureGrad;
            RenderScale = Math.Clamp(data.RenderScale, 0.5f, 1.0f);
            FsrSharpness = Math.Clamp(data.FsrSharpness, 0.0f, 1.0f);
            DynamicRenderScaleEnabled = data.DynamicRenderScale;
            DynamicRenderScaleTargetFps = Math.Clamp(data.DynamicRenderScaleTargetFps, OptimumDynamicRenderScale.MinTargetFps, OptimumDynamicRenderScale.MaxTargetFps);
            DynamicRenderScaleMinScale = Math.Clamp(data.DynamicRenderScaleMinScale, 0.5f, 1.0f);
            DynamicRenderScaleUpscaler = OptimumDynamicRenderScale.FormatUpscalerPreference(
                OptimumDynamicRenderScale.ParseUpscalerPreference(data.DynamicRenderScaleUpscaler));
            GodRaysSampleCapEnabled = data.GodRaysSampleCap;
            MapPageCacheEnabled = data.MapPageCache;
            MapPageCacheMaxLayers = Math.Clamp(data.MapPageCacheMaxLayers, 16, 512);
            MapPageCacheBc7 = data.MapPageCacheBc7;
            RandomTickSliceEnabled = data.RandomTickSlice;
            WorldgenWorkStealingEnabled = data.WorldgenWorkStealing;
            ChunkReadPoolEnabled = data.ChunkReadPoolEnabled;
            ChunkReadPoolWorkers = Math.Clamp(data.ChunkReadPoolWorkers, 1, 8);
            MultiWorkerTesselationEnabled = data.MultiWorkerTesselation;
            TesselationWorkers = data.TesselationWorkers <= 0 ? 0 : Math.Clamp(data.TesselationWorkers, 1, 8);
            ChunkDeserializeParallel = data.ChunkDeserializeParallel;
            ChunkDeserializeParallelMinY = Math.Clamp(data.ChunkDeserializeParallelMinY, 2, 64);
            ShaderPreprocessParallel = data.ShaderPreprocessParallel;
            AdaptiveRadiusEnabled = data.AdaptiveRadius;
            AdaptiveRadiusFloor = Math.Clamp(data.AdaptiveRadiusFloor, 1, 48);
            AdaptiveRadiusHighThreshold = Math.Max(1, data.AdaptiveRadiusHighThreshold);
            AdaptiveRadiusLowThreshold = Math.Max(1, data.AdaptiveRadiusLowThreshold);
            LaunchTaskBudgetEnabled = data.LaunchTaskBudgetEnabled;
            LaunchTaskBudgetMs = Math.Clamp(data.LaunchTaskBudgetMs, MinLaunchTaskBudgetMs, MaxLaunchTaskBudgetMs);
            ConfigVersion = Math.Max(data.ConfigVersion, CurrentConfigVersion);
            MainThreadTaskBudgetEnabled = data.ConfigVersion < 1
                ? false
                : data.MainThreadTaskBudgetEnabled;
            MainThreadTaskBudgetMs = Math.Clamp(data.MainThreadTaskBudgetMs, MinMainThreadTaskBudgetMs, MaxMainThreadTaskBudgetMs);
            WorldgenWorkerPolicy = data.WorldgenWorkerPolicy ?? "auto";
            IndirectDrawEnabled = data.IndirectDraw;
            SimdCullingEnabled = data.SimdCulling;
            KometGuardEnabled = data.KometGuard;
            GlFinalizerReclaimEnabled = data.GlFinalizerReclaim;
            MeshPoolReclaimEnabled = data.MeshPoolReclaim;
            FrontToBackChunkSortEnabled = data.FrontToBackChunkSort;
            ChunkFaceBucketCullEnabled = data.ChunkFaceBucketCull;
            SsaoDepthPositionEnabled = data.SsaoDepthPosition;
            LegacySsboMigrationEnabled = data.LegacySsboMigration;
            LegacySsboMigrated = data.LegacySsboMigrated;
            IgnoreJsonLineInfoEnabled = data.IgnoreJsonLineInfo;
            CompactServerAssetsEnabled = data.CompactServerAssets;
            FirepitIdleRendererEnabled = data.FirepitIdleRenderer;
            FirepitIdleServerTickEnabled = data.FirepitIdleServerTick;
            ReuseCommonNatFloatEnabled = data.ReuseCommonNatFloat;
            BakeOpenDoorsEnabled = data.BakeOpenDoors;
        }
        catch (Exception)
        {
            // Corrupt file: ignore, use defaults, and do NOT write back.
            return;
        }

        // Successful parse: re-persist so the on-disk file always carries
        // the full field set at the (clamped) values actually in effect.
        Save();
    }

    /// <summary>
    /// Persist current state to optimum.json.
    /// </summary>
    public static void Save()
    {
        if (_configPath == null) return;

        string effectiveGuiBackend = GetEffectiveConfiguredGuiRenderBackend();
        GuiRenderBackend = effectiveGuiBackend;
        GuiGpuRenderEnabled = string.Equals(effectiveGuiBackend, GuiRenderBackendSkiaGpu, StringComparison.Ordinal);

        var data = new OptimumConfigData
        {
            ConfigVersion = Math.Max(ConfigVersion, CurrentConfigVersion),
            EntityShadowCull = EntityShadowCull,
            ShadowCullDistance = ShadowCullDistance,
            DynamicLightScale = DynamicLightScale,
            BackgroundFpsLimit = BackgroundFpsLimit,
            PreciseFramePacing = PreciseFramePacing,
            RepulsionGate = RepulsionGateEnabled,
            RepulsionDistance = RepulsionDistance,
            AnimBlockLod = AnimBlockLodEnabled,
            AnimBlockLodFrameBudget = AnimBlockLodFrameBudget,
            ShadowFarVegetation = ShadowFarVegetation,
            ShadowFarReuse = ShadowFarReuseEnabled,
            WeatherWindThrottle = WeatherWindThrottleEnabled,
            ParticleDistanceGate = ParticleDistanceGateEnabled,
            ChiselLod = ChiselLodEnabled,
            ChiselLodDistance = ChiselLodDistance,
            OcclusionCullingScale = OcclusionCullingScaleEnabled,
            BfsChunkVisibility = BfsChunkVisibilityEnabled,
            MeshPartPool = MeshPartPoolEnabled,
            ItemRenderInfoReuse = ItemRenderInfoReuseEnabled,
            LazyInventoryMeshes = LazyInventoryMeshesEnabled,
            LazyInventoryMeshPrep = LazyInventoryMeshPrepEnabled,
            DynamicLightCache = DynamicLightCacheEnabled,
            EntityLightBatch = EntityLightBatchEnabled,
            EntityShaderStateCache = EntityShaderStateCacheEnabled,
            EntityTesselationFrameBudget = EntityTesselationFrameBudget,
            EntityOutfitShapeCache = EntityOutfitShapeCacheEnabled,
            EntityOutfitAnimatorCache = EntityOutfitAnimatorCacheEnabled,
            EntityOutfitTexturePrewarm = EntityOutfitTexturePrewarmEnabled,
            GreedyMeshEnabled = GreedyMeshEnabled,
            GuiGpuRenderEnabled = GuiGpuRenderEnabled,
            GuiRenderBackend = GuiRenderBackend,
            GreedyMeshMaxMergeWidth = GreedyMeshMaxMergeWidth,
            GreedyMeshMaxMergeHeight = GreedyMeshMaxMergeHeight,
            GreedyMeshLightTolerance = GreedyMeshLightTolerance,
            GreedyMeshFarDistance = GreedyMeshFarDistance,
            GreedyMeshTextureGrad = GreedyMeshTextureGrad,
            RenderScale = RenderScale,
            FsrSharpness = FsrSharpness,
            DynamicRenderScale = DynamicRenderScaleEnabled,
            DynamicRenderScaleTargetFps = DynamicRenderScaleTargetFps,
            DynamicRenderScaleMinScale = DynamicRenderScaleMinScale,
            DynamicRenderScaleUpscaler = DynamicRenderScaleUpscaler,
            GodRaysSampleCap = GodRaysSampleCapEnabled,
            MapPageCache = MapPageCacheEnabled,
            MapPageCacheMaxLayers = MapPageCacheMaxLayers,
            MapPageCacheBc7 = MapPageCacheBc7,
            RandomTickSlice = RandomTickSliceEnabled,
            WorldgenWorkStealing = WorldgenWorkStealingEnabled,
            ChunkReadPoolEnabled = ChunkReadPoolEnabled,
            ChunkReadPoolWorkers = ChunkReadPoolWorkers,
            MultiWorkerTesselation = MultiWorkerTesselationEnabled,
            TesselationWorkers = TesselationWorkers,
            ChunkDeserializeParallel = ChunkDeserializeParallel,
            ChunkDeserializeParallelMinY = ChunkDeserializeParallelMinY,
            ShaderPreprocessParallel = ShaderPreprocessParallel,
            AdaptiveRadius = AdaptiveRadiusEnabled,
            AdaptiveRadiusFloor = AdaptiveRadiusFloor,
            AdaptiveRadiusHighThreshold = AdaptiveRadiusHighThreshold,
            AdaptiveRadiusLowThreshold = AdaptiveRadiusLowThreshold,
            LaunchTaskBudgetEnabled = LaunchTaskBudgetEnabled,
            LaunchTaskBudgetMs = LaunchTaskBudgetMs,
            MainThreadTaskBudgetEnabled = MainThreadTaskBudgetEnabled,
            MainThreadTaskBudgetMs = MainThreadTaskBudgetMs,
            WorldgenWorkerPolicy = WorldgenWorkerPolicy,
            IndirectDraw = IndirectDrawEnabled,
            SimdCulling = SimdCullingEnabled,
            KometGuard = KometGuardEnabled,
            GlFinalizerReclaim = GlFinalizerReclaimEnabled,
            MeshPoolReclaim = MeshPoolReclaimEnabled,
            FrontToBackChunkSort = FrontToBackChunkSortEnabled,
            ChunkFaceBucketCull = ChunkFaceBucketCullEnabled,
            SsaoDepthPosition = SsaoDepthPositionEnabled,
            LegacySsboMigration = LegacySsboMigrationEnabled,
            LegacySsboMigrated = LegacySsboMigrated,
            IgnoreJsonLineInfo = IgnoreJsonLineInfoEnabled,
            CompactServerAssets = CompactServerAssetsEnabled,
            FirepitIdleRenderer = FirepitIdleRendererEnabled,
            FirepitIdleServerTick = FirepitIdleServerTickEnabled,
            ReuseCommonNatFloat = ReuseCommonNatFloatEnabled,
            BakeOpenDoors = BakeOpenDoorsEnabled,
        };

        try
        {
            string json = JsonSerializer.Serialize(data, _jsonOpts);
            File.WriteAllText(_configPath, json);
        }
        catch (Exception)
        {
            // Disk full or permissions: silently skip.
        }

        if (KometDetected && KometKapiBridge.IsConnected)
        {
            KometKapiBridge.ReconcileHolds();
        }
    }

    private static readonly JsonSerializerOptions _jsonOpts = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    // Keep in step with ShaderCompatibilityScanner.CurrentSchemaVersion.
    private const int CurrentShaderReportSchemaVersion = 2;

    private static bool IsShaderHookIndicator(string indicator) =>
        indicator is "ShaderRegistry" or "LoadShader" or "ShaderProgram" or "Harmony" or "RenderHook";

    private sealed class ShaderCompatibilitySourceState
    {
        public string? Name { get; set; }
        public string? SourcePath { get; set; }
        public List<string>? ShaderFiles { get; set; }
        public List<string>? Indicators { get; set; }
    }

    private sealed class ShaderCompatibilityState
    {
        public bool ScanFailed { get; set; }
        public string? Fingerprint { get; set; }
        public List<string>? DisabledFeatures { get; set; }
        public Dictionary<string, List<string>>? FeatureReasons { get; set; }
        public Dictionary<string, List<string>>? FeatureSources { get; set; }
        public Dictionary<string, List<string>>? FeatureMods { get; set; }
        public List<string>? ScanErrors { get; set; }
        public int SchemaVersion { get; set; }
        public List<ShaderCompatibilitySourceState>? Sources { get; set; }
    }
}

internal sealed class OptimumConfigData
{
    public int ConfigVersion { get; set; } = 0;
    public bool EntityShadowCull { get; set; } = true;
    public int ShadowCullDistance { get; set; } = 80;
    public bool DynamicLightScale { get; set; } = true;
    public bool BackgroundFpsLimit { get; set; } = true;
    public bool PreciseFramePacing { get; set; } = true;
    public bool RepulsionGate { get; set; } = true;
    public int RepulsionDistance { get; set; } = 64;
    public bool AnimBlockLod { get; set; } = true;
    public int AnimBlockLodFrameBudget { get; set; } = 256;
    public bool ShadowFarVegetation { get; set; } = true;
    public bool ShadowFarReuse { get; set; } = true;
    public bool WeatherWindThrottle { get; set; } = true;
    public bool ParticleDistanceGate { get; set; } = true;
    public bool ChiselLod { get; set; } = true;
    public int ChiselLodDistance { get; set; } = 64;
    public bool OcclusionCullingScale { get; set; } = true;
    public bool BfsChunkVisibility { get; set; } = true;
    public bool MeshPartPool { get; set; } = true;
    public bool ItemRenderInfoReuse { get; set; } = true;
    public bool LazyInventoryMeshes { get; set; } = true;
    public bool LazyInventoryMeshPrep { get; set; } = true;
    public bool DynamicLightCache { get; set; } = true;
    public bool EntityLightBatch { get; set; } = true;
    public bool EntityShaderStateCache { get; set; } = true;
    public int EntityTesselationFrameBudget { get; set; } = 2;
    public bool EntityOutfitShapeCache { get; set; } = false;
    public bool EntityOutfitAnimatorCache { get; set; } = false;
    public bool EntityOutfitTexturePrewarm { get; set; } = false;
    public bool GreedyMeshEnabled { get; set; } = false;
    public bool GuiGpuRenderEnabled { get; set; } = true;
    public string? GuiRenderBackend { get; set; }
    public int GreedyMeshMaxMergeWidth { get; set; } = 8;
    public int GreedyMeshMaxMergeHeight { get; set; } = 8;
    public int GreedyMeshLightTolerance { get; set; } = 0;
    public int GreedyMeshFarDistance { get; set; } = 0;
    public bool GreedyMeshTextureGrad { get; set; } = true;
    public float RenderScale { get; set; } = 1.0f;
    public float FsrSharpness { get; set; } = 0.2f;
    public bool DynamicRenderScale { get; set; } = false;
    public int DynamicRenderScaleTargetFps { get; set; } = 60;
    public float DynamicRenderScaleMinScale { get; set; } = 0.67f;
    public string DynamicRenderScaleUpscaler { get; set; } = "Auto";
    public bool GodRaysSampleCap { get; set; } = false;
    public bool MapPageCache { get; set; } = true;
    public int MapPageCacheMaxLayers { get; set; } = 128;
    public bool MapPageCacheBc7 { get; set; } = true;
    public bool RandomTickSlice { get; set; } = true;
    public bool WorldgenWorkStealing { get; set; } = false;
    public bool ChunkReadPoolEnabled { get; set; } = true;
    public int ChunkReadPoolWorkers { get; set; } = 4;
    public bool MultiWorkerTesselation { get; set; } = true;
    public int TesselationWorkers { get; set; } = 0;
    public bool ChunkDeserializeParallel { get; set; } = true;
    public int ChunkDeserializeParallelMinY { get; set; } = 4;
    public bool ShaderPreprocessParallel { get; set; } = true;
    public bool AdaptiveRadius { get; set; } = false;
    public int AdaptiveRadiusFloor { get; set; } = 4;
    public int AdaptiveRadiusHighThreshold { get; set; } = 60;
    public int AdaptiveRadiusLowThreshold { get; set; } = 20;
    public bool LaunchTaskBudgetEnabled { get; set; } = true;
    public int LaunchTaskBudgetMs { get; set; } = OptimumConfig.DefaultLaunchTaskBudgetMs;
    public bool MainThreadTaskBudgetEnabled { get; set; } = false;
    public int MainThreadTaskBudgetMs { get; set; } = OptimumConfig.DefaultMainThreadTaskBudgetMs;
    public string WorldgenWorkerPolicy { get; set; } = "auto";
    public bool IndirectDraw { get; set; } = false;
    public bool SimdCulling { get; set; } = true;
    public bool KometGuard { get; set; } = true;
    public bool GlFinalizerReclaim { get; set; } = true;
    public bool MeshPoolReclaim { get; set; } = true;
    public bool FrontToBackChunkSort { get; set; } = false;
    public bool ChunkFaceBucketCull { get; set; } = false;
    public bool SsaoDepthPosition { get; set; } = true;
    public bool LegacySsboMigration { get; set; } = true;
    public bool LegacySsboMigrated { get; set; } = false;
    public bool IgnoreJsonLineInfo { get; set; } = true;
    public bool CompactServerAssets { get; set; } = true;
    public bool FirepitIdleRenderer { get; set; } = true;
    public bool FirepitIdleServerTick { get; set; } = true;
    public bool ReuseCommonNatFloat { get; set; } = true;
    public bool BakeOpenDoors { get; set; } = true;
}

public static class OptimumDiagnostics
{
    /// <summary>
    /// Version of the stable, numeric benchmark metrics contract. Bump when
    /// metric keys or their meanings change.
    /// </summary>
    public const int BenchmarkMetricsSchemaVersion = 4;

    // Garbage collection pause instrumentation
    public const double DefaultGcPauseHitchThresholdMs = 16.0;
    private static long _gcPauseHitchCount;
    private static long _gcMaxPauseDurationTicks;
    private static long _gcLastTotalPauseTicks = GC.GetTotalPauseDuration().Ticks;

    public static long GcPauseHitchCount => Interlocked.Read(ref _gcPauseHitchCount);
    public static long GcMaxPauseDurationTicks => Interlocked.Read(ref _gcMaxPauseDurationTicks);

    internal static double TimeSpanTicksToMs(long timeSpanTicks) =>
        timeSpanTicks > 0 ? timeSpanTicks / (double)TimeSpan.TicksPerMillisecond : 0.0;

    internal static long MsToStopwatchTicks(double pauseMs, long stopwatchFrequency)
    {
        if (!double.IsFinite(pauseMs) || pauseMs <= 0.0 || stopwatchFrequency <= 0)
        {
            return 0L;
        }

        double scaled = pauseMs * stopwatchFrequency / 1000.0;
        if (scaled >= long.MaxValue)
        {
            return long.MaxValue;
        }

        return Math.Max(1L, (long)Math.Round(scaled));
    }

    private static long ClaimGcPauseTimeSpanTicksDelta()
    {
        long currentTotalTicks = GC.GetTotalPauseDuration().Ticks;
        long lastTotal = Interlocked.Read(ref _gcLastTotalPauseTicks);
        while (currentTotalTicks > lastTotal)
        {
            long observed = Interlocked.CompareExchange(ref _gcLastTotalPauseTicks, currentTotalTicks, lastTotal);
            if (observed == lastTotal)
            {
                return currentTotalTicks - lastTotal;
            }
            lastTotal = observed;
        }

        return 0L;
    }

    internal static bool RecordObservedGcPauseTimeSpanTicks(
        long pauseTimeSpanTicks,
        double hitchThresholdMs,
        long stopwatchFrequency,
        out double pauseMs)
    {
        pauseMs = TimeSpanTicksToMs(pauseTimeSpanTicks);
        if (pauseTimeSpanTicks <= 0)
        {
            return false;
        }

        long stopwatchTicks = MsToStopwatchTicks(pauseMs, stopwatchFrequency);
        UpdatePeak(ref _gcMaxPauseDurationTicks, stopwatchTicks);

        if (double.IsFinite(hitchThresholdMs) && hitchThresholdMs >= 0.0 && pauseMs >= hitchThresholdMs)
        {
            Interlocked.Increment(ref _gcPauseHitchCount);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Lightweight per-frame GC pause sampler for the client render loop.
    /// Performs no heap allocations, skips GC.GetGCMemoryInfo(), and performs no atomic writes
    /// on frames where no GC pause occurred.
    /// </summary>
    public static bool SampleGcPauseFrame(double hitchThresholdMs = DefaultGcPauseHitchThresholdMs)
    {
        long pauseTimeSpanTicks = ClaimGcPauseTimeSpanTicksDelta();
        if (pauseTimeSpanTicks <= 0)
        {
            return false;
        }

        return RecordObservedGcPauseTimeSpanTicks(pauseTimeSpanTicks, hitchThresholdMs, Stopwatch.Frequency, out _);
    }

    /// <summary>
    /// Checks for garbage collection pauses since the last check. If a pause phase exceeds the
    /// hitch threshold (default 16 ms), records the hitch and returns true with diagnostic details.
    /// </summary>
    public static bool CheckGcPauseHitch(double hitchThresholdMs, out double pauseMs, out int generation, out long committedHeapBytes)
    {
        long pauseTimeSpanTicks = ClaimGcPauseTimeSpanTicksDelta();

        GCMemoryInfo memInfo = GC.GetGCMemoryInfo();
        generation = memInfo.Generation;
        committedHeapBytes = memInfo.TotalCommittedBytes;

        return RecordObservedGcPauseTimeSpanTicks(pauseTimeSpanTicks, hitchThresholdMs, Stopwatch.Frequency, out pauseMs);
    }

    /// <summary>
    /// Records an observed GC pause duration and updates hitch statistics.
    /// </summary>
    public static void RecordGcPauseHitch(double pauseMs, int generation, long committedHeapBytes)
    {
        if (!double.IsFinite(pauseMs) || pauseMs <= 0.0)
        {
            return;
        }

        Interlocked.Increment(ref _gcPauseHitchCount);
        UpdatePeak(ref _gcMaxPauseDurationTicks, MsToStopwatchTicks(pauseMs, Stopwatch.Frequency));
    }

    public static void ResetGcPauseDiagnostics()
    {
        ClaimGcPauseTimeSpanTicksDelta();
        Interlocked.Exchange(ref _gcPauseHitchCount, 0);
        Interlocked.Exchange(ref _gcMaxPauseDurationTicks, 0);
    }

    public static string GetGcPauseSummary()
    {
        TimeSpan total = GC.GetTotalPauseDuration();
        long hitches = Interlocked.Read(ref _gcPauseHitchCount);
        long maxTicks = Interlocked.Read(ref _gcMaxPauseDurationTicks);
        double maxMs = maxTicks * 1000.0 / Stopwatch.Frequency;
        return string.Format(
            CultureInfo.InvariantCulture,
            "Optimum GC pause: totalPauseMs={0:0.##}, hitches(>16ms)={1}, maxPauseMs={2:0.##}",
            total.TotalMilliseconds,
            hitches,
            maxMs);
    }

    // Stratum-ported optimization counters (server-side ports)
    private static long _serverTickCount;
    private static long _collisionFastPathHits;
    private static long _collisionFastPathSkips;
    private static long _pathNodePoolRents;
    private static long _pathNodePoolOverflows;
    private static long _collectEntitiesStridedSkips;
    private static long _mechPowerTickCount;

    public static long ServerTickCount => Interlocked.Read(ref _serverTickCount);
    public static long CollisionFastPathHits => Interlocked.Read(ref _collisionFastPathHits);
    public static long CollisionFastPathSkips => Interlocked.Read(ref _collisionFastPathSkips);
    public static long PathNodePoolRents => Interlocked.Read(ref _pathNodePoolRents);
    public static long PathNodePoolOverflows => Interlocked.Read(ref _pathNodePoolOverflows);
    public static long CollectEntitiesStridedSkips => Interlocked.Read(ref _collectEntitiesStridedSkips);
    public static long MechPowerTickCount => Interlocked.Read(ref _mechPowerTickCount);

    public static void RecordServerTick() => Interlocked.Increment(ref _serverTickCount);
    public static void RecordCollisionFastPathHit() => Interlocked.Increment(ref _collisionFastPathHits);
    public static void RecordCollisionFastPathSkip() => Interlocked.Increment(ref _collisionFastPathSkips);
    public static void RecordPathNodePoolRent() => Interlocked.Increment(ref _pathNodePoolRents);
    public static void RecordPathNodePoolOverflow() => Interlocked.Increment(ref _pathNodePoolOverflows);
    public static void RecordCollectEntitiesStridedSkip() => Interlocked.Increment(ref _collectEntitiesStridedSkips);
    public static void RecordMechPowerTick() => Interlocked.Increment(ref _mechPowerTickCount);

    public static void ResetStratumCounters()
    {
        Interlocked.Exchange(ref _serverTickCount, 0);
        Interlocked.Exchange(ref _collisionFastPathHits, 0);
        Interlocked.Exchange(ref _collisionFastPathSkips, 0);
        Interlocked.Exchange(ref _pathNodePoolRents, 0);
        Interlocked.Exchange(ref _pathNodePoolOverflows, 0);
        Interlocked.Exchange(ref _collectEntitiesStridedSkips, 0);
        Interlocked.Exchange(ref _mechPowerTickCount, 0);
    }

    public static string GetStratumSummary()
    {
        return $"[Optimum Stratum ports] ticks={ServerTickCount} collFP={CollisionFastPathHits}/{CollisionFastPathSkips} " +
               $"pathPool={PathNodePoolRents}/{PathNodePoolOverflows} collectSkips={CollectEntitiesStridedSkips} " +
               $"mechTicks={MechPowerTickCount}";
    }

    // Optimum-native optimization counters (client-side)
    private static long _chiselLodBlocks;
    private static long _chiselLodFullMeshContributions;
    private static long _chiselLodProxyMeshContributions;
    private static long _chiselLodFallbackMeshContributions;
    private static long _chiselLodFullTriangles;
    private static long _chiselLodProxyTriangles;
    private static long _chiselLodTesselationTicks;

    private static long _animBlockRuns;
    private static long _animBlockTicks;

    private static long _greedyMeshChunks;
    private static long _greedyMeshQuads;
    private static long _greedyMeshBlocksConsumed;

    private static long _entityLightBatchFrames;
    private static long _entityLightSamples;
    private static long _entityLightPreparedSamples;
    private static long _entityLightChunkGroups;
    private static long _entityLightFailedChunkGroups;
    private static long _entityLightCoordinateMismatches;
    private static long _entityLightChunkInvalidations;
    private static long _entityLightLockBatches;
    private static long _entityLightMaxBatchSize;
    private static long _entityLightTimedFrames;
    private static long _entityLightBatchTicks;

    private static long _entityShaderSegments;
    private static long _entityShaderUses;
    private static long _entityShaderUniformUploadsAvoided;
    private static long _entityShaderUboLookupsAvoided;

    public static void RecordEntityLightBatch(int samples, int preparedSamples, int chunkGroups, int failedChunkGroups, int lockBatches = 0, int maxBatchSize = 0, long elapsedTicks = 0)
    {
        Interlocked.Increment(ref _entityLightBatchFrames);
        Interlocked.Add(ref _entityLightSamples, samples);
        Interlocked.Add(ref _entityLightPreparedSamples, preparedSamples);
        Interlocked.Add(ref _entityLightChunkGroups, chunkGroups);
        Interlocked.Add(ref _entityLightFailedChunkGroups, failedChunkGroups);
        Interlocked.Add(ref _entityLightLockBatches, lockBatches);
        Interlocked.Add(ref _entityLightBatchTicks, elapsedTicks);
        if (elapsedTicks > 0)
        {
            Interlocked.Increment(ref _entityLightTimedFrames);
        }
        long observed = Volatile.Read(ref _entityLightMaxBatchSize);
        while (maxBatchSize > observed)
        {
            long previous = Interlocked.CompareExchange(ref _entityLightMaxBatchSize, maxBatchSize, observed);
            if (previous == observed)
            {
                break;
            }
            observed = previous;
        }
    }

    public static void RecordEntityLightCoordinateMismatch()
    {
        Interlocked.Increment(ref _entityLightCoordinateMismatches);
    }

    public static void RecordEntityLightChunkInvalidation()
    {
        Interlocked.Increment(ref _entityLightChunkInvalidations);
    }

    public static void RecordEntityShaderSegment(int useCount)
    {
        Interlocked.Increment(ref _entityShaderSegments);
        Interlocked.Add(ref _entityShaderUses, useCount);
        int sharedCallsAvoided = Math.Max(0, useCount - 1);
        Interlocked.Add(ref _entityShaderUniformUploadsAvoided, sharedCallsAvoided * 2L);
        Interlocked.Add(ref _entityShaderUboLookupsAvoided, sharedCallsAvoided);
    }

    public static void ResetEntityRenderP0()
    {
        Interlocked.Exchange(ref _entityLightBatchFrames, 0);
        Interlocked.Exchange(ref _entityLightSamples, 0);
        Interlocked.Exchange(ref _entityLightPreparedSamples, 0);
        Interlocked.Exchange(ref _entityLightChunkGroups, 0);
        Interlocked.Exchange(ref _entityLightFailedChunkGroups, 0);
        Interlocked.Exchange(ref _entityLightCoordinateMismatches, 0);
        Interlocked.Exchange(ref _entityLightChunkInvalidations, 0);
        Interlocked.Exchange(ref _entityLightLockBatches, 0);
        Interlocked.Exchange(ref _entityLightMaxBatchSize, 0);
        Interlocked.Exchange(ref _entityLightTimedFrames, 0);
        Interlocked.Exchange(ref _entityLightBatchTicks, 0);
        Interlocked.Exchange(ref _entityShaderSegments, 0);
        Interlocked.Exchange(ref _entityShaderUses, 0);
        Interlocked.Exchange(ref _entityShaderUniformUploadsAvoided, 0);
        Interlocked.Exchange(ref _entityShaderUboLookupsAvoided, 0);
    }

    /// <summary>
    /// One call per BuildBlockPolygons invocation from OptimumGreedyMeshEmitter
    /// (bug B7). quads/blocksConsumed are 0 when the chunk had no eligible
    /// interior faces this pass.
    /// </summary>
    public static void RecordGreedyMeshChunk(int quads, int blocksConsumed)
    {
        Interlocked.Increment(ref _greedyMeshChunks);
        Interlocked.Add(ref _greedyMeshQuads, quads);
        Interlocked.Add(ref _greedyMeshBlocksConsumed, blocksConsumed);
    }

    public static void ResetGreedyMesh()
    {
        Interlocked.Exchange(ref _greedyMeshChunks, 0);
        Interlocked.Exchange(ref _greedyMeshQuads, 0);
        Interlocked.Exchange(ref _greedyMeshBlocksConsumed, 0);
    }

    public static string GetGreedyMeshSummary()
    {
        long chunks = Interlocked.Read(ref _greedyMeshChunks);
        long quads = Interlocked.Read(ref _greedyMeshQuads);
        long blocksConsumed = Interlocked.Read(ref _greedyMeshBlocksConsumed);
        double blocksPerQuad = quads == 0 ? 0 : (double)blocksConsumed / quads;

        // The memory the merge actually removed from the chunk pools:
        // each vanilla quad a merge absorbed would have been one FaceData
        // struct (64 bytes, std430: 3x vec3 padded + uv + uvSize + ivec4
        // flags + colormapData) plus 6 ints of indices (24 bytes) on the
        // SSBO path. The GL 3.3 vertex path is in the same ballpark
        // (4 verts x ~32 bytes + indices), and the emitter only merges on
        // the SSBO path anyway, so one number is honest enough here.
        long quadsSaved = blocksConsumed - quads;
        double poolMBSaved = quadsSaved * 88.0 / (1024.0 * 1024.0);

        return $"Optimum greedy mesh: enabled={OptimumConfig.GreedyMeshEnabled}, maxMergeWidth={OptimumConfig.GreedyMeshMaxMergeWidth}, maxMergeHeight={OptimumConfig.GreedyMeshMaxMergeHeight}, lightTolerance={OptimumConfig.GreedyMeshLightTolerance}, farDistance={OptimumConfig.GreedyMeshFarDistance}, chunks={chunks}, quads={quads}, blocksConsumed={blocksConsumed}, blocksPerQuad={blocksPerQuad:0.00}, quadsSaved={quadsSaved}, estPoolMBSaved={poolMBSaved:0.00}";
    }

    // --- Issue #73 mesh-construction profiler (diagnostic only) ---
    // Per NowProcessChunk call: wall-clock ticks and thread-allocated bytes,
    // split into the tessellation phase (BuildBlockPolygons: the per-block
    // loop) and the finalize phase (populateTesselatedChunkPart +
    // MergeTesselatedChunkParts: the part-object + clone allocations). Runs on
    // the tesselation thread. Enabled by OPTIMUM_MESH_PROFILE=1 via
    // OptimumConfig.MeshProfileEnabled.
    private static long _meshChunks;
    private static long _meshTessTicks;
    private static long _meshFinalizeTicks;
    private static long _meshTotalTicks;
    private static long _meshTessAllocBytes;
    private static long _meshFinalizeAllocBytes;
    private static long _meshPartsCreated;
    private static long _meshCloneAllocBytes;
    private static long _meshCloneSmallVerts;
    private static long _meshCloneLargeVerts;
    private static long _meshSinceLog;

    public static void RecordMeshClone(long bytes, int smallVerts, int largeVerts)
    {
        Interlocked.Add(ref _meshCloneAllocBytes, bytes);
        Interlocked.Add(ref _meshCloneSmallVerts, smallVerts);
        Interlocked.Add(ref _meshCloneLargeVerts, largeVerts);
    }
    public static volatile bool MeshProfileEnabled;
    public const int MeshProfileLogEvery = 200;

    public static void RecordMeshTess(long tessTicks, long tessAllocBytes)
    {
        Interlocked.Add(ref _meshTessTicks, tessTicks);
        Interlocked.Add(ref _meshTessAllocBytes, tessAllocBytes);
    }

    /// <summary>Returns true when a mesh-profile summary should be logged now.</summary>
    public static bool RecordMeshFinalize(long finalizeTicks, long finalizeAllocBytes, int partsCreated, long totalTicks)
    {
        Interlocked.Increment(ref _meshChunks);
        Interlocked.Add(ref _meshFinalizeTicks, finalizeTicks);
        Interlocked.Add(ref _meshFinalizeAllocBytes, finalizeAllocBytes);
        Interlocked.Add(ref _meshPartsCreated, partsCreated);
        Interlocked.Add(ref _meshTotalTicks, totalTicks);
        if (!MeshProfileEnabled) return false;
        return Interlocked.Increment(ref _meshSinceLog) % MeshProfileLogEvery == 0;
    }

    public static void ResetMeshProfile()
    {
        Interlocked.Exchange(ref _meshChunks, 0);
        Interlocked.Exchange(ref _meshTessTicks, 0);
        Interlocked.Exchange(ref _meshFinalizeTicks, 0);
        Interlocked.Exchange(ref _meshTotalTicks, 0);
        Interlocked.Exchange(ref _meshTessAllocBytes, 0);
        Interlocked.Exchange(ref _meshFinalizeAllocBytes, 0);
        Interlocked.Exchange(ref _meshCloneAllocBytes, 0);
        Interlocked.Exchange(ref _meshCloneSmallVerts, 0);
        Interlocked.Exchange(ref _meshCloneLargeVerts, 0);
        Interlocked.Exchange(ref _meshPartsCreated, 0);
        Interlocked.Exchange(ref _meshSinceLog, 0);
    }

    public static string GetMeshProfileSummary()
    {
        long chunks = Interlocked.Read(ref _meshChunks);
        if (chunks == 0) return "Optimum mesh profile: no chunks tesselated";
        double f = System.Diagnostics.Stopwatch.Frequency / 1000.0;
        long tessTicks = Interlocked.Read(ref _meshTessTicks);
        long finTicks = Interlocked.Read(ref _meshFinalizeTicks);
        long totalTicks = tessTicks + finTicks;
        long tessAlloc = Interlocked.Read(ref _meshTessAllocBytes);
        long finAlloc = Interlocked.Read(ref _meshFinalizeAllocBytes);
        long cloneAlloc = Interlocked.Read(ref _meshCloneAllocBytes);
        long smallV = Interlocked.Read(ref _meshCloneSmallVerts);
        long largeV = Interlocked.Read(ref _meshCloneLargeVerts);
        long parts = Interlocked.Read(ref _meshPartsCreated);
        double totalAllocMB = (tessAlloc + finAlloc) / (1024.0 * 1024.0);
        return $"Optimum mesh profile: chunks={chunks}"
            + $", total meanMs={totalTicks / f / chunks:0.000}"
            + $", tess meanMs={tessTicks / f / chunks:0.000}"
            + $", finalize meanMs={finTicks / f / chunks:0.000}"
            + $", allocPerChunk={(tessAlloc + finAlloc) / (double)chunks:0} B"
            + $" (tess={tessAlloc / (double)chunks:0} B, finalize={finAlloc / (double)chunks:0} B, ofWhichClone={cloneAlloc / (double)chunks:0} B)"
            + $", cloneVertsPerChunk small={smallV / (double)chunks:0}/large={largeV / (double)chunks:0}"
            + $", partsPerChunk={parts / (double)chunks:0.0}"
            + $", totalAllocMB={totalAllocMB:0.0}";
    }

    // --- Issue #74 item-render profiler (diagnostic only) ---
    // Counts GetItemStackRenderInfo calls (one per visible item slot per frame) and
    // the thread-allocated bytes they cost, logged every ItemRenderProfileLogEvery
    // frames. Runs on the render thread. Enabled by OPTIMUM_ITEM_PROFILE=1. This
    // measures whether per-slot item render info is a real per-frame CPU/GC hotspot
    // (e.g. inventory or chest open) before optimizing it.
    public static volatile bool ItemRenderProfileEnabled;
    public const int ItemRenderProfileLogEvery = 120;
    private static long _itemRenderCalls;
    private static long _itemRenderAllocBytes;
    private static long _itemRenderFrames;
    private static long _itemRenderSinceLog;
    private static long _itemRenderCallsThisFrame;
    private static long _itemRenderMaxCallsPerFrame;

    /// <summary>Record one GetItemStackRenderInfo call and the bytes it allocated.</summary>
    public static void RecordItemRender(long allocBytes)
    {
        _itemRenderCalls++;
        _itemRenderCallsThisFrame++;
        _itemRenderAllocBytes += allocBytes;
    }

    /// <summary>Call once per rendered frame; returns true when a summary is due.</summary>
    public static bool ItemRenderEndFrame()
    {
        _itemRenderFrames++;
        if (_itemRenderCallsThisFrame > _itemRenderMaxCallsPerFrame)
            _itemRenderMaxCallsPerFrame = _itemRenderCallsThisFrame;
        _itemRenderCallsThisFrame = 0;
        if (!ItemRenderProfileEnabled) return false;
        _itemRenderSinceLog++;
        return _itemRenderSinceLog % ItemRenderProfileLogEvery == 0;
    }

    public static string GetItemRenderProfileSummary()
    {
        long frames = _itemRenderFrames;
        if (frames == 0) return "Optimum item-render profile: no frames";
        return $"Optimum item-render profile: frames={frames}"
            + $", callsPerFrame={_itemRenderCalls / (double)frames:0.0}"
            + $", maxCallsPerFrame={_itemRenderMaxCallsPerFrame}"
            + $", allocPerFrame={_itemRenderAllocBytes / (double)frames:0} B"
            + $", allocPerCall={(_itemRenderCalls == 0 ? 0 : _itemRenderAllocBytes / (double)_itemRenderCalls):0} B"
            + $", totalCalls={_itemRenderCalls}";
    }

    public static void RecordChiselLod(int fullTriangles, int proxyTriangles, bool fallback, long elapsedTicks)
    {
        Interlocked.Increment(ref _chiselLodBlocks);
        Interlocked.Increment(ref _chiselLodFullMeshContributions);
        Interlocked.Add(ref _chiselLodFullTriangles, fullTriangles);
        Interlocked.Add(ref _chiselLodTesselationTicks, elapsedTicks);

        if (fallback)
        {
            Interlocked.Increment(ref _chiselLodFallbackMeshContributions);
        }
        else
        {
            Interlocked.Increment(ref _chiselLodProxyMeshContributions);
            Interlocked.Add(ref _chiselLodProxyTriangles, proxyTriangles);
        }
    }

    public static void ResetChiselLod()
    {
        Interlocked.Exchange(ref _chiselLodBlocks, 0);
        Interlocked.Exchange(ref _chiselLodFullMeshContributions, 0);
        Interlocked.Exchange(ref _chiselLodProxyMeshContributions, 0);
        Interlocked.Exchange(ref _chiselLodFallbackMeshContributions, 0);
        Interlocked.Exchange(ref _chiselLodFullTriangles, 0);
        Interlocked.Exchange(ref _chiselLodProxyTriangles, 0);
        Interlocked.Exchange(ref _chiselLodTesselationTicks, 0);
    }

    public static string GetChiselLodSummary()
    {
        long blocks = Interlocked.Read(ref _chiselLodBlocks);
        long fullMeshes = Interlocked.Read(ref _chiselLodFullMeshContributions);
        long proxyMeshes = Interlocked.Read(ref _chiselLodProxyMeshContributions);
        long fallbackMeshes = Interlocked.Read(ref _chiselLodFallbackMeshContributions);
        long fullTriangles = Interlocked.Read(ref _chiselLodFullTriangles);
        long proxyTriangles = Interlocked.Read(ref _chiselLodProxyTriangles);
        long ticks = Interlocked.Read(ref _chiselLodTesselationTicks);

        double proxyRate = blocks == 0 ? 0 : (double)proxyMeshes * 100.0 / blocks;
        double elapsedMs = ticks * 1000.0 / Stopwatch.Frequency;

        return $"Optimum chisel LOD: blocks={blocks}, fullMeshes={fullMeshes}, proxyMeshes={proxyMeshes}, proxyRate={proxyRate:0.0}%, fallbackMeshes={fallbackMeshes}, fullTriangles={fullTriangles}, proxyTriangles={proxyTriangles}, microblockTesselationMs={elapsedMs:0.###}";
    }

    // Chisel LOD shadow-pass cull diagnostics (OptimumApiBridge.InFrustumShadowPass, added
    // 92a4c72). Reset once per frame by the stutter watch below, so the summary always
    // reflects only the current frame's cost rather than a lifetime total.
    private static long _chiselShadowCullCalls;
    private static long _chiselShadowCullTicks;

    public static void RecordChiselShadowCull(long elapsedTicks)
    {
        Interlocked.Increment(ref _chiselShadowCullCalls);
        Interlocked.Add(ref _chiselShadowCullTicks, elapsedTicks);
    }

    public static void ResetChiselShadowCull()
    {
        Interlocked.Exchange(ref _chiselShadowCullCalls, 0);
        Interlocked.Exchange(ref _chiselShadowCullTicks, 0);
    }

    public static string GetChiselShadowCullSummary()
    {
        long calls = Interlocked.Read(ref _chiselShadowCullCalls);
        long ticks = Interlocked.Read(ref _chiselShadowCullTicks);
        double elapsedMs = ticks * 1000.0 / Stopwatch.Frequency;
        return $"Optimum chisel shadow cull: calls={calls}, elapsedMs={elapsedMs:0.###}";
    }

    /// <summary>
    /// Captures available numeric benchmark metrics on demand. Values are counts,
    /// bytes, queue sizes, or raw Stopwatch ticks as indicated by stable key names;
    /// <c>timing.stopwatchFrequencyHz</c> converts tick values to durations.
    /// Metrics without instrumentation are omitted. Capture allocates only when
    /// requested; existing counter recording and per-frame paths are unchanged.
    /// </summary>
    public static IReadOnlyDictionary<string, double> CaptureBenchmarkMetrics()
    {
        using Process process = Process.GetCurrentProcess();
        process.Refresh();
        var values = new Dictionary<string, double>(216, StringComparer.Ordinal)
        {
            ["timing.stopwatchFrequencyHz"] = Stopwatch.Frequency,
            ["runtime.processorCount.count"] = Environment.ProcessorCount,
            ["runtime.process.cpuTime.timeSpanTicks"] = process.TotalProcessorTime.Ticks,
            ["runtime.process.threadCount.count"] = process.Threads.Count,
            ["runtime.process.memory.workingSet.bytes"] = process.WorkingSet64,
            ["runtime.process.memory.private.bytes"] = process.PrivateMemorySize64,
            ["runtime.process.memory.virtual.bytes"] = process.VirtualMemorySize64,
            ["runtime.gc.heap.bytes"] = GC.GetTotalMemory(forceFullCollection: false),
            ["runtime.gc.totalAllocated.bytes"] = GC.GetTotalAllocatedBytes(precise: false),
            ["runtime.gc.collections.gen0.count"] = GC.CollectionCount(0),
            ["runtime.gc.collections.gen1.count"] = GC.CollectionCount(1),
            ["runtime.gc.collections.gen2.count"] = GC.CollectionCount(2),
            ["runtime.gc.totalPauseDuration.timeSpanTicks"] = GC.GetTotalPauseDuration().Ticks,
            ["runtime.gc.totalPauseDuration.ms"] = GC.GetTotalPauseDuration().TotalMilliseconds,
            ["runtime.gc.pauseHitches.count"] = Interlocked.Read(ref _gcPauseHitchCount),
            ["runtime.gc.maxPauseDuration.stopwatchTicks"] = Interlocked.Read(ref _gcMaxPauseDurationTicks),
            ["counters.stratum.serverTicks.count"] = Interlocked.Read(ref _serverTickCount),
            ["counters.stratum.collisionFastPath.hits"] = Interlocked.Read(ref _collisionFastPathHits),
            ["counters.stratum.collisionFastPath.skips"] = Interlocked.Read(ref _collisionFastPathSkips),
            ["counters.stratum.pathNodePool.rents"] = Interlocked.Read(ref _pathNodePoolRents),
            ["counters.stratum.pathNodePool.overflows"] = Interlocked.Read(ref _pathNodePoolOverflows),
            ["counters.stratum.collectEntities.stridedSkips"] = Interlocked.Read(ref _collectEntitiesStridedSkips),
            ["counters.stratum.mechPower.ticks"] = Interlocked.Read(ref _mechPowerTickCount),

            ["mesh.chiselLod.blocks.count"] = Interlocked.Read(ref _chiselLodBlocks),
            ["mesh.chiselLod.fullMeshContributions.count"] = Interlocked.Read(ref _chiselLodFullMeshContributions),
            ["mesh.chiselLod.proxyMeshContributions.count"] = Interlocked.Read(ref _chiselLodProxyMeshContributions),
            ["mesh.chiselLod.fallbackMeshContributions.count"] = Interlocked.Read(ref _chiselLodFallbackMeshContributions),
            ["mesh.chiselLod.fullTriangles.count"] = Interlocked.Read(ref _chiselLodFullTriangles),
            ["mesh.chiselLod.proxyTriangles.count"] = Interlocked.Read(ref _chiselLodProxyTriangles),
            ["mesh.chiselLod.tessellation.stopwatchTicks"] = Interlocked.Read(ref _chiselLodTesselationTicks),
            ["render.chiselShadowCull.calls.count"] = Interlocked.Read(ref _chiselShadowCullCalls),
            ["render.chiselShadowCull.elapsed.stopwatchTicks"] = Interlocked.Read(ref _chiselShadowCullTicks),

            ["mesh.greedy.chunks.count"] = Interlocked.Read(ref _greedyMeshChunks),
            ["mesh.greedy.quads.count"] = Interlocked.Read(ref _greedyMeshQuads),
            ["mesh.greedy.blocksConsumed.count"] = Interlocked.Read(ref _greedyMeshBlocksConsumed),

            ["render.entityLightBatch.frames.count"] = Interlocked.Read(ref _entityLightBatchFrames),
            ["render.entityLightBatch.samples.count"] = Interlocked.Read(ref _entityLightSamples),
            ["render.entityLightBatch.preparedSamples.count"] = Interlocked.Read(ref _entityLightPreparedSamples),
            ["render.entityLightBatch.chunkGroups.count"] = Interlocked.Read(ref _entityLightChunkGroups),
            ["render.entityLightBatch.failedChunkGroups.count"] = Interlocked.Read(ref _entityLightFailedChunkGroups),
            ["render.entityLightBatch.coordinateMismatches.count"] = Interlocked.Read(ref _entityLightCoordinateMismatches),
            ["render.entityLightBatch.chunkInvalidations.count"] = Interlocked.Read(ref _entityLightChunkInvalidations),
            ["render.entityLightBatch.lockBatches.count"] = Interlocked.Read(ref _entityLightLockBatches),
            ["render.entityLightBatch.maxBatchSize.count"] = Interlocked.Read(ref _entityLightMaxBatchSize),
            ["render.entityLightBatch.timedFrames.count"] = Interlocked.Read(ref _entityLightTimedFrames),
            ["render.entityLightBatch.elapsed.stopwatchTicks"] = Interlocked.Read(ref _entityLightBatchTicks),
            ["render.entityShaderStateCache.segments.count"] = Interlocked.Read(ref _entityShaderSegments),
            ["render.entityShaderStateCache.uses.count"] = Interlocked.Read(ref _entityShaderUses),
            ["render.entityShaderStateCache.uniformUploadsAvoided.count"] = Interlocked.Read(ref _entityShaderUniformUploadsAvoided),
            ["render.entityShaderStateCache.uboLookupsAvoided.count"] = Interlocked.Read(ref _entityShaderUboLookupsAvoided),

            ["render.animBlock.runs.count"] = Interlocked.Read(ref _animBlockRuns),
            ["render.animBlock.elapsed.stopwatchTicks"] = Interlocked.Read(ref _animBlockTicks),
            ["render.entityAnimation.matrixBuilds.elapsed.stopwatchTicks"] = Interlocked.Read(ref _entityAnimationMatrixTicks),

            ["launch.frames.count"] = Interlocked.Read(ref _gameLaunchTaskFrames),
            ["launch.tasks.count"] = Interlocked.Read(ref _gameLaunchTaskCount),
            ["launch.tasks.elapsed.stopwatchTicks"] = Interlocked.Read(ref _gameLaunchTaskTicks),
            ["launch.tasks.max.stopwatchTicks"] = Interlocked.Read(ref _gameLaunchTaskMaxTicks),
            ["launch.queue.peakDepth.count"] = Interlocked.Read(ref _gameLaunchTaskPeakDepth),

            ["render.chunk.frames.count"] = Interlocked.Read(ref _chunkRenderFrames),
            ["render.chunk.drawCalls.count"] = Interlocked.Read(ref _chunkDrawCalls),
            ["render.chunk.poolsRendered.count"] = Interlocked.Read(ref _chunkPoolsRendered),
            ["render.chunk.poolsCulled.count"] = Interlocked.Read(ref _chunkPoolsCulled),
            ["render.chunk.visibleGroups.count"] = Interlocked.Read(ref _chunkVisibleGroups),
            ["render.chunk.frustumCull.elapsed.stopwatchTicks"] = Interlocked.Read(ref _chunkFrustumCullTicks),
            ["render.chunk.window.samples.count"] = Interlocked.Read(ref _chunkWindowSampleCount),
            ["render.chunk.window.drawCalls.count"] = Interlocked.Read(ref _chunkWindowDrawCallsTotal),
            ["render.chunk.window.poolsRendered.count"] = Interlocked.Read(ref _chunkWindowPoolsRenderedTotal),
            ["render.chunk.window.poolsCulled.count"] = Interlocked.Read(ref _chunkWindowPoolsCulledTotal),
            ["render.chunk.window.visibleGroups.count"] = Interlocked.Read(ref _chunkWindowVisibleGroupsTotal),
            ["render.chunk.window.frustumCull.elapsed.stopwatchTicks"] = Interlocked.Read(ref _chunkWindowFrustumCullTicksTotal),

            ["render.chunkUpload.frames.count"] = Interlocked.Read(ref _chunkUploadFrames),
            ["render.chunkUpload.bytes.count"] = Interlocked.Read(ref _chunkUploadBytes),
            ["render.chunkUpload.calls.count"] = Interlocked.Read(ref _chunkUploadCalls),
            ["render.chunkUpload.elapsed.stopwatchTicks"] = Interlocked.Read(ref _chunkUploadTicks),

            ["tessellation.chunksProcessed.count"] = Interlocked.Read(ref _tessChunksProcessed),
            ["tessellation.elapsed.stopwatchTicks"] = Interlocked.Read(ref _tessTotalTicks),
            ["tessellation.queue.peakDepth.count"] = Interlocked.Read(ref _tessPeakQueueDepth),
            ["tessellation.queue.currentDepth.count"] = Volatile.Read(ref _tessCurrentQueueDepth),
            ["tessellation.readyToUpload.count"] = Interlocked.Read(ref _tessReadyToUploadCount),
            ["tessellation.readyToUpload.elapsed.stopwatchTicks"] = Interlocked.Read(ref _tessReadyToUploadTicks),
            ["tessellation.retries.count"] = Interlocked.Read(ref _tessRetryRequeueTotal),
            ["tessellation.retries.worstPerChunk.count"] = Interlocked.Read(ref _tessRetryRequeueWorst),
            ["tessellation.backpressure.count"] = Interlocked.Read(ref _tessBackpressureCount),
            ["tessellation.handoff.capacity.count"] = Interlocked.Read(ref _tessHandoffCapacity),
            ["tessellation.handoff.peakReserved.count"] = Interlocked.Read(ref _tessHandoffPeak),
            ["tessellation.workers.registered.count"] = GetTessWorkerCount(),

            ["worldgen.columns.count"] = Interlocked.Read(ref _worldgenTotalColumns),
            ["chunkDeserializeParallel.columns.count"] = Interlocked.Read(ref _chunkDeserializeParallelColumns),
            ["chunkDeserializeParallel.chunks.count"] = Interlocked.Read(ref _chunkDeserializeParallelChunks),

            ["inventory.meshPrep.hits.count"] = Interlocked.Read(ref _inventoryMeshPreparedHits),
            ["inventory.meshPrep.batchPreps.count"] = Interlocked.Read(ref _inventoryMeshBatchPreps),
            ["inventory.meshPrep.lookaheadPreps.count"] = Interlocked.Read(ref _inventoryMeshLookaheadPreps),
            ["inventory.meshPrep.syncFallbacks.count"] = Interlocked.Read(ref _inventoryMeshSyncFallbacks),
        };

        foreach (var (name, counter) in Counters)
        {
            var (hits, skips) = counter.Snapshot();
            values["counters." + name + ".hits"] = hits;
            values["counters." + name + ".skips"] = skips;
        }

        for (int band = 0; band < EntityAnimationBandCount; band++)
        {
            string prefix = "render.entityAnimation." + EntityAnimationBandNames[band] + ".";
            values[prefix + "managerCalls.count"] = Interlocked.Read(ref _entityAnimationManagerCalls[band]);
            values[prefix + "managerSkips.count"] = Interlocked.Read(ref _entityAnimationManagerSkips[band]);
            values[prefix + "headUpdates.count"] = Interlocked.Read(ref _entityAnimationHeadUpdates[band]);
            values[prefix + "poseUpdates.count"] = Interlocked.Read(ref _entityAnimationPoseUpdates[band]);
            values[prefix + "poseSkips.count"] = Interlocked.Read(ref _entityAnimationPoseSkips[band]);
            values[prefix + "matrixBuilds.count"] = Interlocked.Read(ref _entityAnimationMatrixBuilds[band]);
            values[prefix + "matrixSkips.count"] = Interlocked.Read(ref _entityAnimationMatrixSkips[band]);
            values[prefix + "loopingSoundPasses.count"] = Interlocked.Read(ref _entityAnimationLoopingSoundPasses[band]);
        }

        for (int pass = 0; pass < WorldgenPassCount; pass++)
        {
            string prefix = "worldgen." + WorldgenPassNames[pass] + ".";
            values[prefix + "columns.count"] = Interlocked.Read(ref _worldgenPassColumns[pass]);
            values[prefix + "elapsed.stopwatchTicks"] = Interlocked.Read(ref _worldgenPassTicks[pass]);
        }

        OptimumChunkStreamStats.AddMetrics(values);

        return new ReadOnlyDictionary<string, double>(values);
    }

    private static long GetTessWorkerCount()
    {
        lock (_tessWorkerGate)
        {
            return _tessWorkerIds.Count;
        }
    }

    /// <summary>
    /// Opt-in per-frame stutter diagnostic. When enabled, ClientPlatformWindows logs
    /// <see cref="BuildStutterReport"/> to the client log for every frame at or above
    /// <see cref="StutterWatchThresholdMs"/>, attributing the frame to Optimum's own
    /// per-frame subsystems so a slow frame can be traced without an external profiler.
    /// Session-only: not persisted, toggled via the ".optimum stutterwatch" command.
    /// </summary>
    public static volatile bool StutterWatchEnabled;
    public static volatile int StutterWatchThresholdMs = 25;

    /// <summary>
    /// Attributes ONLY the Optimum-owned per-frame subsystems below (each counter is reset
    /// every frame by <see cref="ResetPerFrameStutterCounters"/>, so every number here is
    /// this frame's cost, not a lifetime total). It cannot see vanilla's own baseline render
    /// cost, GC pauses, disk I/O, or GPU/driver stalls - a stutter with none of these
    /// subsystems standing out did NOT come from Optimum's own code, and needs vanilla's
    /// own frame profiler (".debug logticks &lt;ms&gt;", logs the full vanilla+Optimum stage
    /// breakdown to the client log) or an external trace to localize.
    /// </summary>
    public static string BuildStutterReport(double frameMs)
    {
        var sb = new StringBuilder();
        sb.Append($"[Optimum stutter-watch] frame took {frameMs:0.##} ms (threshold {StutterWatchThresholdMs} ms) - Optimum-owned subsystems only, see \".debug logticks\" for the full vanilla+Optimum breakdown:");
        sb.Append("\n  ").Append(GetChiselShadowCullSummary());
        sb.Append("\n  ").Append(GetChiselLodSummary());
        sb.Append("\n  ").Append(GetAnimBlockSummary());
        sb.Append("\n  ").Append(GetGreedyMeshSummary());
        sb.Append("\n  ").Append(GetChunkRenderSummary());
        sb.Append("\n  ").Append(GetChunkUploadSummary());
        sb.Append("\n  ").Append(GetEntityAnimationSummary());
        sb.Append("\n  ").Append(GetGcPauseSummary());
        {
            var (hits, skips) = EntityTesselationBudget.Snapshot();
            sb.Append($"\n  Optimum entity tesselation budget: tesselated={hits}, deferred={skips}");
        }
        return sb.ToString();
    }

    /// <summary>
    /// Resets every counter fed into <see cref="BuildStutterReport"/>. Called once per frame
    /// by ClientPlatformWindows when stutter-watch is enabled, so each counter always
    /// reflects only the frame that just ended rather than an accumulating lifetime total.
    /// </summary>
    public static void ResetPerFrameStutterCounters()
    {
        ResetChiselShadowCull();
        ResetChiselLod();
        ResetAnimBlock();
        ResetGreedyMesh();
        ResetChunkRenderFrame();
        ResetChunkUpload();
        ResetEntityAnimation();
        EntityTesselationBudget.Reset();
    }

    private const int EntityAnimationBandCount = 5;
    private const int EntityAnimationUnknownBand = 4;
    private static readonly string[] EntityAnimationBandNames = { "player", "near", "mid", "far", "unknown" };
    private static readonly long[] _entityAnimationManagerCalls = new long[EntityAnimationBandCount];
    private static readonly long[] _entityAnimationManagerSkips = new long[EntityAnimationBandCount];
    private static readonly long[] _entityAnimationHeadUpdates = new long[EntityAnimationBandCount];
    private static readonly long[] _entityAnimationPoseUpdates = new long[EntityAnimationBandCount];
    private static readonly long[] _entityAnimationPoseSkips = new long[EntityAnimationBandCount];
    private static readonly long[] _entityAnimationMatrixBuilds = new long[EntityAnimationBandCount];
    private static readonly long[] _entityAnimationMatrixSkips = new long[EntityAnimationBandCount];
    private static readonly long[] _entityAnimationLoopingSoundPasses = new long[EntityAnimationBandCount];
    private static long _entityAnimationMatrixTicks;

    [ThreadStatic]
    private static bool _entityAnimationContextActive;

    [ThreadStatic]
    private static int _entityAnimationBand;

    /// <summary>
    /// Sets the distance band for the entity whose animation manager runs next.
    /// Stutter-watch owns this context, so normal frames perform no distance work.
    /// </summary>
    public static void BeginEntityAnimationContext(bool isPlayer, double distanceSq)
    {
        if (!StutterWatchEnabled) return;

        _entityAnimationBand = isPlayer ? 0 : distanceSq <= 24.0 * 24.0 ? 1 : distanceSq <= 48.0 * 48.0 ? 2 : 3;
        _entityAnimationContextActive = true;
    }

    public static void EndEntityAnimationContext()
    {
        _entityAnimationContextActive = false;
    }

    public static void RecordEntityAnimationManagerCall() => AddEntityAnimationCount(_entityAnimationManagerCalls);
    public static void RecordEntityAnimationManagerSkip() => AddEntityAnimationCount(_entityAnimationManagerSkips);
    public static void RecordEntityAnimationHeadUpdate() => AddEntityAnimationCount(_entityAnimationHeadUpdates);
    public static void RecordEntityAnimationPoseUpdate() => AddEntityAnimationCount(_entityAnimationPoseUpdates);
    public static void RecordEntityAnimationPoseSkip() => AddEntityAnimationCount(_entityAnimationPoseSkips);
    public static void RecordEntityAnimationMatrixBuild() => AddEntityAnimationCount(_entityAnimationMatrixBuilds);

    public static void RecordEntityAnimationMatrixTicks(long elapsedTicks)
    {
        Interlocked.Add(ref _entityAnimationMatrixTicks, elapsedTicks);
    }

    public static void RecordEntityAnimationMatrixSkip() => AddEntityAnimationCount(_entityAnimationMatrixSkips);
    public static void RecordEntityAnimationLoopingSoundPass() => AddEntityAnimationCount(_entityAnimationLoopingSoundPasses);

    private static void AddEntityAnimationCount(long[] counts)
    {
        if (!StutterWatchEnabled) return;
        int band = _entityAnimationContextActive ? _entityAnimationBand : EntityAnimationUnknownBand;
        Interlocked.Increment(ref counts[band]);
    }

    public static void ResetEntityAnimation()
    {
        Array.Clear(_entityAnimationManagerCalls);
        Array.Clear(_entityAnimationManagerSkips);
        Array.Clear(_entityAnimationHeadUpdates);
        Array.Clear(_entityAnimationPoseUpdates);
        Array.Clear(_entityAnimationPoseSkips);
        Array.Clear(_entityAnimationMatrixBuilds);
        Array.Clear(_entityAnimationMatrixSkips);
        Array.Clear(_entityAnimationLoopingSoundPasses);
        Interlocked.Exchange(ref _entityAnimationMatrixTicks, 0);
    }

    public static string GetEntityAnimationSummary()
    {
        long managerCalls = SumEntityAnimationCounts(_entityAnimationManagerCalls);
        long managerSkips = SumEntityAnimationCounts(_entityAnimationManagerSkips);
        long headUpdates = SumEntityAnimationCounts(_entityAnimationHeadUpdates);
        long poseUpdates = SumEntityAnimationCounts(_entityAnimationPoseUpdates);
        long poseSkips = SumEntityAnimationCounts(_entityAnimationPoseSkips);
        long matrixBuilds = SumEntityAnimationCounts(_entityAnimationMatrixBuilds);
        long matrixSkips = SumEntityAnimationCounts(_entityAnimationMatrixSkips);
        long loopingSoundPasses = SumEntityAnimationCounts(_entityAnimationLoopingSoundPasses);
        double matrixMs = Interlocked.Read(ref _entityAnimationMatrixTicks) * 1000.0 / Stopwatch.Frequency;

        var sb = new StringBuilder();
        sb.Append($"Optimum entity animation: managerCalls={managerCalls}, managerSkips={managerSkips}, headUpdates={headUpdates}, poseUpdates={poseUpdates}, poseSkips={poseSkips}, matrixBuilds={matrixBuilds}, matrixSkips={matrixSkips}, loopingSoundPasses={loopingSoundPasses}, matrixMs={matrixMs:0.###}, bands=");
        for (int i = 0; i < EntityAnimationBandCount; i++)
        {
            if (i > 0) sb.Append(';');
            sb.Append(EntityAnimationBandNames[i]).Append(':')
                .Append(Interlocked.Read(ref _entityAnimationManagerCalls[i])).Append('/')
                .Append(Interlocked.Read(ref _entityAnimationPoseUpdates[i])).Append('/')
                .Append(Interlocked.Read(ref _entityAnimationPoseSkips[i])).Append('/')
                .Append(Interlocked.Read(ref _entityAnimationMatrixBuilds[i])).Append('/')
                .Append(Interlocked.Read(ref _entityAnimationMatrixSkips[i]));
        }

        return sb.ToString();
    }

    private static long SumEntityAnimationCounts(long[] counts)
    {
        long total = 0;
        for (int i = 0; i < counts.Length; i++)
        {
            total += Interlocked.Read(ref counts[i]);
        }

        return total;
    }

    // Entity re-tesselation frame budget (EntityTesselationFrameBudget). Reset once per frame
    // from SystemRenderEntities.OnBeforeRender; consumed by EntityShapeRenderer.BeforeRender
    // before calling TesselateShape() on an entity that already has a mesh (first tesselation
    // is never gated). Interlocked since entity rendering only runs on the render thread today,
    // but the check-and-decrement must still be atomic against itself for correctness.
    private static int _entityTesselationBudgetRemaining;

    public static void ResetEntityTesselationBudget()
    {
        Volatile.Write(ref _entityTesselationBudgetRemaining, OptimumConfig.EntityTesselationFrameBudget);
    }

    /// <summary>
    /// Returns true if a re-tesselation is allowed this frame (and consumes one unit of
    /// budget), false if the frame's budget is already spent. A budget of 0 disables the cap
    /// entirely (always returns true).
    /// </summary>
    public static bool TryConsumeEntityTesselationBudget()
    {
        if (OptimumConfig.EntityTesselationFrameBudget <= 0) return true;

        while (true)
        {
            int current = Volatile.Read(ref _entityTesselationBudgetRemaining);
            if (current <= 0) return false;
            if (Interlocked.CompareExchange(ref _entityTesselationBudgetRemaining, current - 1, current) == current)
            {
                return true;
            }
        }
    }

    /// <summary>
    /// Accumulates the animator.OnFrame cost for animated blocks that actually
    /// ran this frame (near tier, or mid tier on a due frame). Two timestamp
    /// reads per call is noise next to the OnFrame work itself.
    /// </summary>
    public static void RecordAnimBlockTicks(long elapsedTicks)
    {
        Interlocked.Increment(ref _animBlockRuns);
        Interlocked.Add(ref _animBlockTicks, elapsedTicks);
    }

    public static void ResetAnimBlock()
    {
        Interlocked.Exchange(ref _animBlockRuns, 0);
        Interlocked.Exchange(ref _animBlockTicks, 0);
    }

    public static string GetAnimBlockSummary()
    {
        long runs = Interlocked.Read(ref _animBlockRuns);
        long ticks = Interlocked.Read(ref _animBlockTicks);
        double elapsedMs = ticks * 1000.0 / Stopwatch.Frequency;

        return $"Optimum anim block LOD: runs={runs}, animatorMs={elapsedMs:0.###}";
    }

    /// <summary>
    /// Lock-free hit/skip pair for one optimization. Hit means the full
    /// (vanilla-equivalent) path ran; skip means the optimization's fast
    /// path fired instead. A single Interlocked.Increment per call, no
    /// allocation, safe to call from a per-frame or per-entity hot path.
    /// </summary>
    public sealed class HitSkipCounter
    {
        private long _hits;
        private long _skips;

        public void Hit() => Interlocked.Increment(ref _hits);
        public void Skip() => Interlocked.Increment(ref _skips);

        public void Reset()
        {
            Interlocked.Exchange(ref _hits, 0);
            Interlocked.Exchange(ref _skips, 0);
        }

        public (long Hits, long Skips) Snapshot() => (Interlocked.Read(ref _hits), Interlocked.Read(ref _skips));
    }

    public static readonly HitSkipCounter EntityShadowCull = new();
    public static readonly HitSkipCounter EntityRenderCull = new();
    public static readonly HitSkipCounter DynamicLightRadius = new();
    public static readonly HitSkipCounter BackgroundFpsLimiter = new();
    public static readonly HitSkipCounter PreciseFramePacing = new();
    public static readonly HitSkipCounter HudEntityNameTags = new();
    public static readonly HitSkipCounter ShadowFarVegetation = new();
    // Issue #608: hit = cached ShadowFar map reused via reprojection, skip = full ShadowFar render pass.
    public static readonly HitSkipCounter ShadowFarReuse = new();
    public static readonly HitSkipCounter RepulseAgents = new();
    public static readonly HitSkipCounter WeatherWindThrottle = new();
    public static readonly HitSkipCounter AnimBlockLodNear = new();
    public static readonly HitSkipCounter AnimBlockLodMid = new();
    public static readonly HitSkipCounter AnimBlockLodFar = new();
    public static readonly HitSkipCounter AnimBlockLodDeferred = new();
    public static readonly HitSkipCounter ParticleDistanceGate = new();
    public static readonly HitSkipCounter OcclusionCullingScale = new();
    public static readonly HitSkipCounter BfsChunkVisibility = new();
    public static readonly HitSkipCounter DynamicLightCache = new();
    public static readonly HitSkipCounter ChunkUploadSort = new();
    public static readonly HitSkipCounter EntityLightBatch = new();
    public static readonly HitSkipCounter EntityShaderStateCache = new();
    public static readonly HitSkipCounter EntityTesselationBudget = new();
    public static readonly HitSkipCounter EntityOutfitShapeCache = new();
    public static readonly HitSkipCounter EntityOutfitAnimatorCache = new();
    // Issue #73: hit = a CustomMeshDataPart clone served from the pool, skip = a
    // fresh allocation (cold pool, non-poolable part, or pool inactive).
    public static readonly HitSkipCounter MeshPartPool = new();

    /// <summary>
    /// Every hit/skip counter above, keyed by name, for .optimum status and
    /// the coverage test that keeps this list honest. Declared after the
    /// individual fields so their static initializers have already run.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, HitSkipCounter> Counters = new Dictionary<string, HitSkipCounter>
    {
        [nameof(EntityShadowCull)] = EntityShadowCull,
        [nameof(EntityRenderCull)] = EntityRenderCull,
        [nameof(DynamicLightRadius)] = DynamicLightRadius,
        [nameof(BackgroundFpsLimiter)] = BackgroundFpsLimiter,
        [nameof(PreciseFramePacing)] = PreciseFramePacing,
        [nameof(HudEntityNameTags)] = HudEntityNameTags,
        [nameof(ShadowFarVegetation)] = ShadowFarVegetation,
        [nameof(ShadowFarReuse)] = ShadowFarReuse,
        [nameof(RepulseAgents)] = RepulseAgents,
        [nameof(WeatherWindThrottle)] = WeatherWindThrottle,
        [nameof(AnimBlockLodNear)] = AnimBlockLodNear,
        [nameof(AnimBlockLodMid)] = AnimBlockLodMid,
        [nameof(AnimBlockLodFar)] = AnimBlockLodFar,
        [nameof(AnimBlockLodDeferred)] = AnimBlockLodDeferred,
        [nameof(ParticleDistanceGate)] = ParticleDistanceGate,
        [nameof(OcclusionCullingScale)] = OcclusionCullingScale,
        [nameof(BfsChunkVisibility)] = BfsChunkVisibility,
        [nameof(DynamicLightCache)] = DynamicLightCache,
        [nameof(ChunkUploadSort)] = ChunkUploadSort,
        [nameof(EntityLightBatch)] = EntityLightBatch,
        [nameof(EntityShaderStateCache)] = EntityShaderStateCache,
        [nameof(EntityTesselationBudget)] = EntityTesselationBudget,
        [nameof(EntityOutfitShapeCache)] = EntityOutfitShapeCache,
        [nameof(EntityOutfitAnimatorCache)] = EntityOutfitAnimatorCache,
        [nameof(MeshPartPool)] = MeshPartPool,
    };

    public static void ResetAllCounters()
    {
        foreach (var counter in Counters.Values)
        {
            counter.Reset();
        }
        ResetChiselLod();
        ResetAnimBlock();
        ResetGreedyMesh();
        ResetEntityRenderP0();
        ResetTessellation();
        ResetEntityAnimation();
        ResetGameLaunchTasks();
        ResetMainThreadTasks();
        ResetWorldgenPassTiming();
        ResetMeshPoolReclaimCounters();
        ResetChunkDrawSortCounters();
        ResetChunkFaceBucketCullCounters();
        ResetSsaoDepthPositionDiagnostics();
        ResetDynamicRenderScaleDiagnostics();
        ResetCommonNatFloatCounters();
        ResetOpenDoorBakeCounters();
        ResetFirepitServerTickCounters();
        ResetShadowFarMissCounters();
        ResetGcPauseDiagnostics();
    }

    // Game launch task diagnostics. Tracks per-frame coalescing, peak depth,
    // and the task Code responsible for the longest single launch task.
    private static long _gameLaunchTaskFrames;
    private static long _gameLaunchTaskCount;
    private static long _gameLaunchTaskTicks;
    private static long _gameLaunchTaskMaxTicks;
    private static long _gameLaunchTaskPeakDepth;
    private static string? _gameLaunchTaskMaxCode;

    public static void RecordGameLaunchTask(long elapsedTicks, int queueDepth)
    {
        RecordGameLaunchTask(elapsedTicks, queueDepth, null);
    }

    public static void RecordGameLaunchTask(long elapsedTicks, int queueDepth, string? taskCode)
    {
        Interlocked.Increment(ref _gameLaunchTaskCount);
        Interlocked.Add(ref _gameLaunchTaskTicks, elapsedTicks);
        if (TryUpdatePeak(ref _gameLaunchTaskMaxTicks, elapsedTicks))
        {
            Volatile.Write(ref _gameLaunchTaskMaxCode, string.IsNullOrEmpty(taskCode) ? "unknown" : taskCode);
        }
        UpdatePeak(ref _gameLaunchTaskPeakDepth, queueDepth);
    }

    /// <summary>
    /// Called once per frame that processes at least one launch task.
    /// Separated from RecordGameLaunchTask so multi-task frames count
    /// as one frame but multiple tasks.
    /// </summary>
    public static void RecordGameLaunchTaskFrame()
    {
        Interlocked.Increment(ref _gameLaunchTaskFrames);
    }

    public static void ResetGameLaunchTasks()
    {
        Interlocked.Exchange(ref _gameLaunchTaskFrames, 0);
        Interlocked.Exchange(ref _gameLaunchTaskCount, 0);
        Interlocked.Exchange(ref _gameLaunchTaskTicks, 0);
        Interlocked.Exchange(ref _gameLaunchTaskMaxTicks, 0);
        Interlocked.Exchange(ref _gameLaunchTaskPeakDepth, 0);
        Volatile.Write(ref _gameLaunchTaskMaxCode, null);
    }

    public static string GetGameLaunchTaskSummary()
    {
        long frames = Interlocked.Read(ref _gameLaunchTaskFrames);
        long count = Interlocked.Read(ref _gameLaunchTaskCount);
        long totalTicks = Interlocked.Read(ref _gameLaunchTaskTicks);
        long maxTicks = Interlocked.Read(ref _gameLaunchTaskMaxTicks);
        double totalMs = totalTicks * 1000.0 / Stopwatch.Frequency;
        double averageMs = count == 0 ? 0 : totalMs / count;
        double maxMs = maxTicks * 1000.0 / Stopwatch.Frequency;
        double tasksPerFrame = frames == 0 ? 0 : (double)count / frames;
        string maxCode = Volatile.Read(ref _gameLaunchTaskMaxCode) ?? "none";

        return $"Optimum game launch tasks: frames={frames}, tasks={count}, tasks/frame={tasksPerFrame:0.00}, averageMs={averageMs:0.###}, maxMs={maxMs:0.###}, totalMs={totalMs:0.###}, peakQueueDepth={Interlocked.Read(ref _gameLaunchTaskPeakDepth)}, maxCode={maxCode}";
    }

    // In-world main thread task budget diagnostics. Recorded once per non-empty MTT frame.
    private static long _mainThreadTaskFrames;
    private static long _mainThreadTaskCount;
    private static long _mainThreadTaskDeferredFrames;
    private static long _mainThreadTaskTicks;
    private static long _mainThreadTaskMaxFrameTicks;
    private static long _mainThreadTaskPeakDepth;

    public static void RecordMainThreadTaskFrame(int tasksRun, int deferredRemaining, int startQueueDepth, long elapsedTicks)
    {
        Interlocked.Increment(ref _mainThreadTaskFrames);
        Interlocked.Add(ref _mainThreadTaskCount, tasksRun);
        if (deferredRemaining > 0)
        {
            Interlocked.Increment(ref _mainThreadTaskDeferredFrames);
        }
        Interlocked.Add(ref _mainThreadTaskTicks, elapsedTicks);
        UpdatePeak(ref _mainThreadTaskMaxFrameTicks, elapsedTicks);
        UpdatePeak(ref _mainThreadTaskPeakDepth, startQueueDepth);
    }

    public static void ResetMainThreadTasks()
    {
        Interlocked.Exchange(ref _mainThreadTaskFrames, 0);
        Interlocked.Exchange(ref _mainThreadTaskCount, 0);
        Interlocked.Exchange(ref _mainThreadTaskDeferredFrames, 0);
        Interlocked.Exchange(ref _mainThreadTaskTicks, 0);
        Interlocked.Exchange(ref _mainThreadTaskMaxFrameTicks, 0);
        Interlocked.Exchange(ref _mainThreadTaskPeakDepth, 0);
    }

    public static string GetMainThreadTaskSummary()
    {
        long frames = Interlocked.Read(ref _mainThreadTaskFrames);
        long count = Interlocked.Read(ref _mainThreadTaskCount);
        long deferredFrames = Interlocked.Read(ref _mainThreadTaskDeferredFrames);
        long totalTicks = Interlocked.Read(ref _mainThreadTaskTicks);
        long maxTicks = Interlocked.Read(ref _mainThreadTaskMaxFrameTicks);
        double totalMs = totalTicks * 1000.0 / Stopwatch.Frequency;
        double averageFrameMs = frames == 0 ? 0 : totalMs / frames;
        double maxFrameMs = maxTicks * 1000.0 / Stopwatch.Frequency;

        return $"Optimum main thread tasks: frames={frames}, tasks={count}, deferredFrames={deferredFrames}, averageFrameMs={averageFrameMs:0.###}, maxFrameMs={maxFrameMs:0.###}, totalMs={totalMs:0.###}, peakQueueDepth={Interlocked.Read(ref _mainThreadTaskPeakDepth)}";
    }

    private static bool TryUpdatePeak(ref long target, long value)
    {
        long current = Interlocked.Read(ref target);
        while (value > current)
        {
            long previous = Interlocked.CompareExchange(ref target, value, current);
            if (previous == current)
            {
                return true;
            }
            current = previous;
        }
        return false;
    }

    private static void UpdatePeak(ref long target, long value)
    {
        TryUpdatePeak(ref target, value);
    }

    // Chunk render diagnostics (Phase 1 for rank 2 command batching evaluation)
    private static long _chunkRenderFrames;
    private static long _chunkDrawCalls;
    private static long _chunkPoolsRendered;
    private static long _chunkPoolsCulled;
    private static long _chunkVisibleGroups;
    private static long _chunkFrustumCullTicks;

    // Issue #75: GPU indirect vs conventional draw submission timing & counters
    private static long _chunkIndirectDrawCalls;
    private static long _chunkConventionalDrawCalls;
    private static long _chunkIndirectSubmissionTicks;
    private static long _chunkConventionalSubmissionTicks;
    private static long _chunkIndirectGroups;
    private static long _chunkConventionalGroups;

    public static long ChunkIndirectDrawCalls => Interlocked.Read(ref _chunkIndirectDrawCalls);
    public static long ChunkConventionalDrawCalls => Interlocked.Read(ref _chunkConventionalDrawCalls);
    public static long ChunkIndirectSubmissionTicks => Interlocked.Read(ref _chunkIndirectSubmissionTicks);
    public static long ChunkConventionalSubmissionTicks => Interlocked.Read(ref _chunkConventionalSubmissionTicks);
    public static long ChunkIndirectGroups => Interlocked.Read(ref _chunkIndirectGroups);
    public static long ChunkConventionalGroups => Interlocked.Read(ref _chunkConventionalGroups);

    public static void RecordChunkDrawSubmission(int groupCount, bool isIndirect, long elapsedTicks)
    {
        if (isIndirect)
        {
            Interlocked.Increment(ref _chunkIndirectDrawCalls);
            Interlocked.Add(ref _chunkIndirectGroups, groupCount);
            Interlocked.Add(ref _chunkIndirectSubmissionTicks, elapsedTicks);
        }
        else
        {
            Interlocked.Increment(ref _chunkConventionalDrawCalls);
            Interlocked.Add(ref _chunkConventionalGroups, groupCount);
            Interlocked.Add(ref _chunkConventionalSubmissionTicks, elapsedTicks);
        }
    }

    public static void ResetChunkDrawSubmissionCounters()
    {
        Interlocked.Exchange(ref _chunkIndirectDrawCalls, 0);
        Interlocked.Exchange(ref _chunkConventionalDrawCalls, 0);
        Interlocked.Exchange(ref _chunkIndirectSubmissionTicks, 0);
        Interlocked.Exchange(ref _chunkConventionalSubmissionTicks, 0);
        Interlocked.Exchange(ref _chunkIndirectGroups, 0);
        Interlocked.Exchange(ref _chunkConventionalGroups, 0);
    }

    // Issue #75 Tier 2: SIMD frustum culling counters
    private static long _simdFrustumTests;
    private static long _simdFrustumCulled;

    public static long SimdFrustumTests => Interlocked.Read(ref _simdFrustumTests);
    public static long SimdFrustumCulled => Interlocked.Read(ref _simdFrustumCulled);

    public static void RecordSimdFrustumTest(bool culled)
    {
        Interlocked.Increment(ref _simdFrustumTests);
        if (culled)
        {
            Interlocked.Increment(ref _simdFrustumCulled);
        }
    }

    public static void RecordSimdFrustumBatch(int tests, int culled)
    {
        if (tests > 0) Interlocked.Add(ref _simdFrustumTests, tests);
        if (culled > 0) Interlocked.Add(ref _simdFrustumCulled, culled);
    }

    public static void ResetSimdFrustumCounters()
    {
        Interlocked.Exchange(ref _simdFrustumTests, 0);
        Interlocked.Exchange(ref _simdFrustumCulled, 0);
    }

    private const int ChunkRenderWindowSize = 120;
    private static readonly long[] _chunkWindowDrawCalls = new long[ChunkRenderWindowSize];
    private static readonly long[] _chunkWindowPoolsRendered = new long[ChunkRenderWindowSize];
    private static readonly long[] _chunkWindowPoolsCulled = new long[ChunkRenderWindowSize];
    private static readonly long[] _chunkWindowVisibleGroups = new long[ChunkRenderWindowSize];
    private static readonly long[] _chunkWindowFrustumCullTicks = new long[ChunkRenderWindowSize];
    private static long _chunkWindowSampleCount;
    private static long _chunkWindowDrawCallsTotal;
    private static long _chunkWindowPoolsRenderedTotal;
    private static long _chunkWindowPoolsCulledTotal;
    private static long _chunkWindowVisibleGroupsTotal;
    private static long _chunkWindowFrustumCullTicksTotal;
    private static long _chunkWindowLastDrawCalls;
    private static long _chunkWindowLastPoolsRendered;
    private static long _chunkWindowLastPoolsCulled;
    private static long _chunkWindowLastVisibleGroups;
    private static long _chunkWindowLastFrustumCullTicks;
    private static long _chunkWindowNextSample;
    private static int _chunkWindowBaselineReady;

    /// <summary>
    /// Called once per MeshDataPool.RenderMesh invocation (one MultiDrawElements call).
    /// </summary>
    public static void RecordChunkDrawCall(int groupCount)
    {
        Interlocked.Increment(ref _chunkDrawCalls);
        Interlocked.Add(ref _chunkVisibleGroups, groupCount);
    }

    /// <summary>
    /// Called once per MeshDataPoolManager.Render.
    /// poolsRendered counts pools with visible groups in this render pass.
    /// poolsCulled counts normal-dimension pools with no visible groups after frustum culling.
    /// </summary>
    public static void RecordChunkRenderPass(int poolsRendered)
    {
        RecordChunkRenderPass(poolsRendered, 0);
    }

    public static void RecordChunkRenderPass(int poolsRendered, int poolsCulled)
    {
        if (poolsRendered > 0)
        {
            Interlocked.Add(ref _chunkPoolsRendered, poolsRendered);
        }
        if (poolsCulled > 0)
        {
            Interlocked.Add(ref _chunkPoolsCulled, poolsCulled);
        }
    }

    /// <summary>
    /// Called once per client frame from MeshDataPoolMasterManager.OnFrame.
    /// </summary>
    public static void RecordChunkRenderFrame()
    {
        Interlocked.Increment(ref _chunkRenderFrames);
        if (Interlocked.Exchange(ref _chunkWindowBaselineReady, 1) == 0)
        {
            SetChunkWindowBaseline();
            return;
        }

        RecordChunkWindowSample();
    }

    private static void SetChunkWindowBaseline()
    {
        Interlocked.Exchange(ref _chunkWindowLastDrawCalls, Interlocked.Read(ref _chunkDrawCalls));
        Interlocked.Exchange(ref _chunkWindowLastPoolsRendered, Interlocked.Read(ref _chunkPoolsRendered));
        Interlocked.Exchange(ref _chunkWindowLastPoolsCulled, Interlocked.Read(ref _chunkPoolsCulled));
        Interlocked.Exchange(ref _chunkWindowLastVisibleGroups, Interlocked.Read(ref _chunkVisibleGroups));
        Interlocked.Exchange(ref _chunkWindowLastFrustumCullTicks, Interlocked.Read(ref _chunkFrustumCullTicks));
    }

    private static void RecordChunkWindowSample()
    {
        long draws = Interlocked.Read(ref _chunkDrawCalls);
        long pools = Interlocked.Read(ref _chunkPoolsRendered);
        long culled = Interlocked.Read(ref _chunkPoolsCulled);
        long groups = Interlocked.Read(ref _chunkVisibleGroups);
        long cullTicks = Interlocked.Read(ref _chunkFrustumCullTicks);
        long sampleNumber = Interlocked.Increment(ref _chunkWindowNextSample);
        long drawDelta = draws - Interlocked.Exchange(ref _chunkWindowLastDrawCalls, draws);
        long poolDelta = pools - Interlocked.Exchange(ref _chunkWindowLastPoolsRendered, pools);
        long culledDelta = culled - Interlocked.Exchange(ref _chunkWindowLastPoolsCulled, culled);
        long groupDelta = groups - Interlocked.Exchange(ref _chunkWindowLastVisibleGroups, groups);
        long cullTickDelta = cullTicks - Interlocked.Exchange(ref _chunkWindowLastFrustumCullTicks, cullTicks);
        int slot = (int)((sampleNumber - 1) % ChunkRenderWindowSize);

        Interlocked.Add(ref _chunkWindowDrawCallsTotal, drawDelta - _chunkWindowDrawCalls[slot]);
        Interlocked.Add(ref _chunkWindowPoolsRenderedTotal, poolDelta - _chunkWindowPoolsRendered[slot]);
        Interlocked.Add(ref _chunkWindowPoolsCulledTotal, culledDelta - _chunkWindowPoolsCulled[slot]);
        Interlocked.Add(ref _chunkWindowVisibleGroupsTotal, groupDelta - _chunkWindowVisibleGroups[slot]);
        Interlocked.Add(ref _chunkWindowFrustumCullTicksTotal, cullTickDelta - _chunkWindowFrustumCullTicks[slot]);
        _chunkWindowDrawCalls[slot] = drawDelta;
        _chunkWindowPoolsRendered[slot] = poolDelta;
        _chunkWindowPoolsCulled[slot] = culledDelta;
        _chunkWindowVisibleGroups[slot] = groupDelta;
        _chunkWindowFrustumCullTicks[slot] = cullTickDelta;
        Interlocked.Exchange(ref _chunkWindowSampleCount, Math.Min(sampleNumber, ChunkRenderWindowSize));
    }

    /// <summary>
    /// Accumulates frustum cull time across all pools in one frame.
    /// </summary>
    public static void RecordChunkFrustumCullTicks(long ticks)
    {
        if (ticks > 0)
        {
            Interlocked.Add(ref _chunkFrustumCullTicks, ticks);
        }
    }

    public static void ResetChunkRender()
    {
        Interlocked.Exchange(ref _chunkRenderFrames, 0);
        Interlocked.Exchange(ref _chunkDrawCalls, 0);
        Interlocked.Exchange(ref _chunkPoolsRendered, 0);
        Interlocked.Exchange(ref _chunkPoolsCulled, 0);
        Interlocked.Exchange(ref _chunkVisibleGroups, 0);
        Interlocked.Exchange(ref _chunkFrustumCullTicks, 0);
        Interlocked.Exchange(ref _chunkWindowSampleCount, 0);
        Interlocked.Exchange(ref _chunkWindowDrawCallsTotal, 0);
        Interlocked.Exchange(ref _chunkWindowPoolsRenderedTotal, 0);
        Interlocked.Exchange(ref _chunkWindowPoolsCulledTotal, 0);
        Interlocked.Exchange(ref _chunkWindowVisibleGroupsTotal, 0);
        Interlocked.Exchange(ref _chunkWindowFrustumCullTicksTotal, 0);
        Interlocked.Exchange(ref _chunkWindowLastDrawCalls, 0);
        Interlocked.Exchange(ref _chunkWindowLastPoolsRendered, 0);
        Interlocked.Exchange(ref _chunkWindowLastPoolsCulled, 0);
        Interlocked.Exchange(ref _chunkWindowLastVisibleGroups, 0);
        Interlocked.Exchange(ref _chunkWindowLastFrustumCullTicks, 0);
        Interlocked.Exchange(ref _chunkWindowNextSample, 0);
        Interlocked.Exchange(ref _chunkWindowBaselineReady, 0);
        Array.Clear(_chunkWindowDrawCalls);
        Array.Clear(_chunkWindowPoolsRendered);
        Array.Clear(_chunkWindowPoolsCulled);
        Array.Clear(_chunkWindowVisibleGroups);
        Array.Clear(_chunkWindowFrustumCullTicks);
        ResetChunkDrawSubmissionCounters();
        ResetSimdFrustumCounters();
    }

    public static void ResetChunkRenderFrame()
    {
        if (Volatile.Read(ref _chunkWindowBaselineReady) != 0)
        {
            RecordChunkWindowSample();
        }

        Interlocked.Exchange(ref _chunkRenderFrames, 0);
        Interlocked.Exchange(ref _chunkDrawCalls, 0);
        Interlocked.Exchange(ref _chunkPoolsRendered, 0);
        Interlocked.Exchange(ref _chunkPoolsCulled, 0);
        Interlocked.Exchange(ref _chunkVisibleGroups, 0);
        Interlocked.Exchange(ref _chunkFrustumCullTicks, 0);
        Interlocked.Exchange(ref _chunkWindowLastDrawCalls, 0);
        Interlocked.Exchange(ref _chunkWindowLastPoolsRendered, 0);
        Interlocked.Exchange(ref _chunkWindowLastPoolsCulled, 0);
        Interlocked.Exchange(ref _chunkWindowLastVisibleGroups, 0);
        Interlocked.Exchange(ref _chunkWindowLastFrustumCullTicks, 0);
        Interlocked.Exchange(ref _chunkWindowBaselineReady, 0);
    }

    // Chunk upload diagnostics (Phase 1 for rank 3 persistent mapped upload)
    private static long _chunkUploadFrames;
    private static long _chunkUploadBytes;
    private static long _chunkUploadCalls;
    private static long _chunkUploadTicks;

    /// <summary>
    /// Called per updateVAO invocation on the persistent path.
    /// </summary>
    public static void RecordChunkUpload(int bytes, long ticks)
    {
        Interlocked.Increment(ref _chunkUploadCalls);
        if (bytes > 0)
        {
            Interlocked.Add(ref _chunkUploadBytes, bytes);
        }
        if (ticks > 0)
        {
            Interlocked.Add(ref _chunkUploadTicks, ticks);
        }
    }

    /// <summary>
    /// Called once per frame from the upload limiter to mark frame boundaries.
    /// </summary>
    public static void RecordChunkUploadFrame()
    {
        Interlocked.Increment(ref _chunkUploadFrames);
    }

    public static void ResetChunkUpload()
    {
        Interlocked.Exchange(ref _chunkUploadFrames, 0);
        Interlocked.Exchange(ref _chunkUploadBytes, 0);
        Interlocked.Exchange(ref _chunkUploadCalls, 0);
        Interlocked.Exchange(ref _chunkUploadTicks, 0);
    }

    public static string GetChunkUploadSummary()
    {
        long frames = Interlocked.Read(ref _chunkRenderFrames); // reuse render frame counter as proxy
        long bytes = Interlocked.Read(ref _chunkUploadBytes);
        long calls = Interlocked.Read(ref _chunkUploadCalls);
        long ticks = Interlocked.Read(ref _chunkUploadTicks);
        double ms = ticks * 1000.0 / Stopwatch.Frequency;

        double bytesPerFrame = frames == 0 ? 0 : (double)bytes / frames;
        double callsPerFrame = frames == 0 ? 0 : (double)calls / frames;
        double msPerFrame = frames == 0 ? 0 : ms / frames;
        double mbTotal = bytes / (1024.0 * 1024.0);

        return $"Optimum chunk upload: frames={frames}, calls/frame={callsPerFrame:0.0}, KB/frame={bytesPerFrame / 1024:0.0}, uploadMs/frame={msPerFrame:0.###}, totalMB={mbTotal:0.0}, totalMs={ms:0.###}";
    }

    public static string GetChunkRenderSummary()
    {
        long frames = Interlocked.Read(ref _chunkRenderFrames);
        long draws = Interlocked.Read(ref _chunkDrawCalls);
        long pools = Interlocked.Read(ref _chunkPoolsRendered);
        long culled = Interlocked.Read(ref _chunkPoolsCulled);
        long groups = Interlocked.Read(ref _chunkVisibleGroups);
        long cullTicks = Interlocked.Read(ref _chunkFrustumCullTicks);
        long windowFrames = Interlocked.Read(ref _chunkWindowSampleCount);
        long windowDraws = Interlocked.Read(ref _chunkWindowDrawCallsTotal);
        long windowPools = Interlocked.Read(ref _chunkWindowPoolsRenderedTotal);
        long windowCulled = Interlocked.Read(ref _chunkWindowPoolsCulledTotal);
        long windowGroups = Interlocked.Read(ref _chunkWindowVisibleGroupsTotal);
        long windowCullTicks = Interlocked.Read(ref _chunkWindowFrustumCullTicksTotal);
        double cullMs = cullTicks * 1000.0 / Stopwatch.Frequency;
        double windowCullMs = windowCullTicks * 1000.0 / Stopwatch.Frequency;

        double drawsPerFrame = frames == 0 ? 0 : (double)draws / frames;
        double poolsPerFrame = frames == 0 ? 0 : (double)pools / frames;
        double culledPerFrame = frames == 0 ? 0 : (double)culled / frames;
        double groupsPerFrame = frames == 0 ? 0 : (double)groups / frames;
        double cullMsPerFrame = frames == 0 ? 0 : cullMs / frames;
        double windowDrawsPerFrame = windowFrames == 0 ? 0 : (double)windowDraws / windowFrames;
        double windowPoolsPerFrame = windowFrames == 0 ? 0 : (double)windowPools / windowFrames;
        double windowCulledPerFrame = windowFrames == 0 ? 0 : (double)windowCulled / windowFrames;
        double windowGroupsPerFrame = windowFrames == 0 ? 0 : (double)windowGroups / windowFrames;
        double windowCullMsPerFrame = windowFrames == 0 ? 0 : windowCullMs / windowFrames;

        long indDraws = Interlocked.Read(ref _chunkIndirectDrawCalls);
        long convDraws = Interlocked.Read(ref _chunkConventionalDrawCalls);
        long indTicks = Interlocked.Read(ref _chunkIndirectSubmissionTicks);
        long convTicks = Interlocked.Read(ref _chunkConventionalSubmissionTicks);
        double indMs = indTicks * 1000.0 / Stopwatch.Frequency;
        double convMs = convTicks * 1000.0 / Stopwatch.Frequency;
        double totalSubMs = indMs + convMs;
        double subMsPerFrame = frames == 0 ? 0 : totalSubMs / frames;
        double indDrawsPerFrame = frames == 0 ? 0 : (double)indDraws / frames;

        long simdTests = Interlocked.Read(ref _simdFrustumTests);
        long simdCulled = Interlocked.Read(ref _simdFrustumCulled);
        double simdTestsPerFrame = frames == 0 ? 0 : (double)simdTests / frames;
        double simdCulledPerFrame = frames == 0 ? 0 : (double)simdCulled / frames;

        string kometNote = OptimumConfig.KometDetected ? ", kometOverride=true" : "";
        return $"Optimum chunk render: frames={frames}, drawCalls/frame={drawsPerFrame:0.0}, poolsRendered/frame={poolsPerFrame:0.0}, poolsCulled/frame={culledPerFrame:0.0}, visibleGroups/frame={groupsPerFrame:0.0}, frustumCullMs/frame={cullMsPerFrame:0.###}, totalCullMs={cullMs:0.###}, submissionMs/frame={subMsPerFrame:0.###}, indirectDraws/frame={indDrawsPerFrame:0.0}, simdTests/frame={simdTestsPerFrame:0.0}, simdCulled/frame={simdCulledPerFrame:0.0}, windowFrames={windowFrames}, windowDrawCalls/frame={windowDrawsPerFrame:0.0}, windowPoolsRendered/frame={windowPoolsPerFrame:0.0}, windowPoolsCulled/frame={windowCulledPerFrame:0.0}, windowVisibleGroups/frame={windowGroupsPerFrame:0.0}, windowFrustumCullMs/frame={windowCullMsPerFrame:0.###}{kometNote}";
    }

    public static string GetCountersSummary()
    {
        var sb = new StringBuilder("Optimum counters (hit=ran full path, skip=fast-pathed):");
        foreach (var (name, counter) in Counters)
        {
            var (hits, skips) = counter.Snapshot();
            long total = hits + skips;
            double skipRate = total == 0 ? 0 : skips * 100.0 / total;
            sb.Append($"\n  {name}: hits={hits}, skips={skips}, skipRate={skipRate:0.0}%");
        }
        double entityLightBatchMs = Interlocked.Read(ref _entityLightBatchTicks) * 1000.0 / Stopwatch.Frequency;
        sb.Append($"\n  EntityLightBatchTotals: frames={Interlocked.Read(ref _entityLightBatchFrames)}, samples={Interlocked.Read(ref _entityLightSamples)}, prepared={Interlocked.Read(ref _entityLightPreparedSamples)}, chunkGroups={Interlocked.Read(ref _entityLightChunkGroups)}, failedChunkGroups={Interlocked.Read(ref _entityLightFailedChunkGroups)}, coordinateMismatches={Interlocked.Read(ref _entityLightCoordinateMismatches)}, chunkInvalidations={Interlocked.Read(ref _entityLightChunkInvalidations)}, lockBatches={Interlocked.Read(ref _entityLightLockBatches)}, maxBatchSize={Interlocked.Read(ref _entityLightMaxBatchSize)}, timedFrames={Interlocked.Read(ref _entityLightTimedFrames)}, sampledBatchMs={entityLightBatchMs:0.###}");
        sb.Append($"\n  EntityShaderStateCacheTotals: segments={Interlocked.Read(ref _entityShaderSegments)}, uses={Interlocked.Read(ref _entityShaderUses)}, uniformUploadsAvoided={Interlocked.Read(ref _entityShaderUniformUploadsAvoided)}, uboLookupsAvoided={Interlocked.Read(ref _entityShaderUboLookupsAvoided)}");
        sb.Append($"\n  {GetGameLaunchTaskSummary()}");
        sb.Append($"\n  {GetMainThreadTaskSummary()}");
        return sb.ToString();
    }

    // Tessellation pipeline instrumentation (Phase 2, Steps 9-10)
    private static long _tessChunksProcessed;
    private static long _tessTotalTicks;
    private static long _tessPeakQueueDepth;
    private static long _tessCurrentQueueDepth;
    private static long _tessReadyToUploadTicks; // wall-clock from "chunk data ready" to "mesh uploaded"
    private static long _tessReadyToUploadCount;
    private static long _tessRetryRequeueTotal;
    private static long _tessRetryRequeueWorst; // worst per-chunk requeue count
    private static long _tessBackpressureCount;
    private static long _tessHandoffCapacity;
    private static long _tessHandoffPeak;
    private static readonly Lock _tessWorkerGate = new();
    private static readonly List<int> _tessWorkerIds = new();

    /// <summary>Called after each chunk tessellation completes (success or retry).</summary>
    public static void RecordTessellation(long elapsedTicks, int queueDepth)
    {
        Interlocked.Increment(ref _tessChunksProcessed);
        Interlocked.Add(ref _tessTotalTicks, elapsedTicks);

        // Update peak (lock-free CAS loop)
        long current = Interlocked.Read(ref _tessPeakQueueDepth);
        while (queueDepth > current)
        {
            long prev = Interlocked.CompareExchange(ref _tessPeakQueueDepth, queueDepth, current);
            if (prev == current) break;
            current = prev;
        }
        Volatile.Write(ref _tessCurrentQueueDepth, queueDepth);
    }

    /// <summary>Called when a tessellated chunk is uploaded to the render thread.</summary>
    public static void RecordTessUpload(long readyToUploadTicks)
    {
        Interlocked.Increment(ref _tessReadyToUploadCount);
        Interlocked.Add(ref _tessReadyToUploadTicks, readyToUploadTicks);
        OptimumChunkStreamStats.RecordQueueAge(readyToUploadTicks);
        OptimumInflowPacer.Shared.RecordUploadAge(readyToUploadTicks);
    }

    /// <summary>Chunks tessellated since the last reset, for the tessellations-per-sent-chunk ratio.</summary>
    public static long TessChunksProcessed => Interlocked.Read(ref _tessChunksProcessed);

    /// <summary>Called on each RetryTesselationException requeue.</summary>
    public static void RecordTessRetry(int perChunkRetryCount)
    {
        Interlocked.Increment(ref _tessRetryRequeueTotal);

        // Update worst per-chunk (lock-free CAS loop)
        long current = Interlocked.Read(ref _tessRetryRequeueWorst);
        while (perChunkRetryCount > current)
        {
            long prev = Interlocked.CompareExchange(ref _tessRetryRequeueWorst, perChunkRetryCount, current);
            if (prev == current) break;
            current = prev;
        }
    }

    /// <summary>Called when a completed mesh returns to the dirty queue because the handoff is full.</summary>
    public static void RecordTessBackpressure()
    {
        Interlocked.Increment(ref _tessBackpressureCount);
    }

    /// <summary>Records the upload queue capacity in effect.</summary>
    public static void RecordTessHandoffCapacity(int capacity)
    {
        Interlocked.Exchange(ref _tessHandoffCapacity, capacity);
    }

    /// <summary>Records the number of meshes waiting for upload, keeping the peak.</summary>
    public static void RecordTessHandoffReserved(int reserved)
    {
        long current = Interlocked.Read(ref _tessHandoffPeak);
        while (reserved > current)
        {
            long prev = Interlocked.CompareExchange(ref _tessHandoffPeak, reserved, current);
            if (prev == current) break;
            current = prev;
        }
    }

    /// <summary>Called from OptimumTesselationWorkerRegistry.Register on first registration of a thread id.</summary>
    public static void RecordTessWorkerRegistered(int threadId)
    {
        lock (_tessWorkerGate)
        {
            if (!_tessWorkerIds.Contains(threadId))
            {
                _tessWorkerIds.Add(threadId);
            }
        }
    }

    /// <summary>Number of distinct registered tessellation worker threads.</summary>
    public static int TessWorkerCount
    {
        get { lock (_tessWorkerGate) { return _tessWorkerIds.Count; } }
    }

    /// <summary>Check if a chunk has exceeded the retry threshold (50) and should log a warning.</summary>
    public static bool ShouldWarnTessRetry(int perChunkRetryCount) => perChunkRetryCount == 50;

    public static void ResetTessellation()
    {
        Interlocked.Exchange(ref _tessChunksProcessed, 0);
        Interlocked.Exchange(ref _tessTotalTicks, 0);
        Interlocked.Exchange(ref _tessPeakQueueDepth, 0);
        Interlocked.Exchange(ref _tessCurrentQueueDepth, 0);
        Interlocked.Exchange(ref _tessReadyToUploadTicks, 0);
        Interlocked.Exchange(ref _tessReadyToUploadCount, 0);
        Interlocked.Exchange(ref _tessRetryRequeueTotal, 0);
        Interlocked.Exchange(ref _tessRetryRequeueWorst, 0);
        Interlocked.Exchange(ref _tessBackpressureCount, 0);
        Interlocked.Exchange(ref _tessHandoffPeak, 0);
        lock (_tessWorkerGate)
        {
            _tessWorkerIds.Clear();
        }
    }

    public static string GetTessellationSummary()
    {
        long chunks = Interlocked.Read(ref _tessChunksProcessed);
        long ticks = Interlocked.Read(ref _tessTotalTicks);
        long peak = Interlocked.Read(ref _tessPeakQueueDepth);
        long currentQ = Volatile.Read(ref _tessCurrentQueueDepth);
        long uploadCount = Interlocked.Read(ref _tessReadyToUploadCount);
        long uploadTicks = Interlocked.Read(ref _tessReadyToUploadTicks);
        long retries = Interlocked.Read(ref _tessRetryRequeueTotal);
        long worstRetry = Interlocked.Read(ref _tessRetryRequeueWorst);
        long backpressure = Interlocked.Read(ref _tessBackpressureCount);
        long handoffCapacity = Interlocked.Read(ref _tessHandoffCapacity);
        long handoffPeak = Interlocked.Read(ref _tessHandoffPeak);

        double totalMs = ticks * 1000.0 / Stopwatch.Frequency;
        double meanMs = chunks == 0 ? 0 : totalMs / chunks;
        double uploadMs = uploadCount == 0 ? 0 : uploadTicks * 1000.0 / Stopwatch.Frequency / uploadCount;

        string workerIds;
        int workerCount;
        lock (_tessWorkerGate)
        {
            workerCount = _tessWorkerIds.Count;
            workerIds = string.Join(",", _tessWorkerIds);
        }

        return $"Optimum tessellation: chunks={chunks}, meanMs/chunk={meanMs:0.###}, queuePeak={peak}, queueNow={currentQ}, ready-to-upload meanMs={uploadMs:0.###}, retries={retries}, worstPerChunk={worstRetry}, backpressure={backpressure}, workers={workerCount} [ids={workerIds}], handoffPeak={handoffPeak}/{handoffCapacity}";
    }

    // Worldgen per-pass timing diagnostics (Step 33)
    private const int WorldgenPassCount = 6; // None(0), Terrain(1), TerrainFeatures(2), Vegetation(3), NeighbourSunLightFlood(4), PreDone(5)
    private static readonly long[] _worldgenPassTicks = new long[WorldgenPassCount];
    private static readonly long[] _worldgenPassColumns = new long[WorldgenPassCount];
    internal static long _worldgenTotalColumns;

    public static void RecordWorldgenPassTiming(int pass, long elapsedTicks)
    {
        if ((uint)pass >= WorldgenPassCount) return;
        Interlocked.Add(ref _worldgenPassTicks[pass], elapsedTicks);
        Interlocked.Increment(ref _worldgenPassColumns[pass]);
        Interlocked.Increment(ref _worldgenTotalColumns);
    }

    public static void ResetWorldgenPassTiming()
    {
        Array.Clear(_worldgenPassTicks);
        Array.Clear(_worldgenPassColumns);
        Interlocked.Exchange(ref _worldgenTotalColumns, 0);
    }

    private static readonly string[] WorldgenPassNames = { "None", "Terrain", "TerrainFeatures", "Vegetation", "SunLightFlood", "PreDone" };

    public static string GetWorldgenPassTimingSummary()
    {
        long totalColumns = Interlocked.Read(ref _worldgenTotalColumns);
        var sb = new StringBuilder();
        sb.Append($"Optimum worldgen pass timing: totalColumns={totalColumns}");
        for (int i = 1; i < WorldgenPassCount; i++)
        {
            long ticks = Interlocked.Read(ref _worldgenPassTicks[i]);
            long cols = Interlocked.Read(ref _worldgenPassColumns[i]);
            double totalMs = ticks * 1000.0 / Stopwatch.Frequency;
            double meanMs = cols == 0 ? 0 : totalMs / cols;
            sb.Append($", {WorldgenPassNames[i]}={meanMs:0.###}ms/col({cols}cols,{totalMs:0.#}ms)");
        }
        return sb.ToString();
    }

    // Chunk visibility culler walk timing (issue #72): compares the raycast vs
    // BFS visibility walk in the running client. Records elapsed ticks per full
    // CullInvisibleChunks recompute (the walk only re-runs when the camera changes
    // chunk), tagged by which algorithm ran. Logs a summary every LogEvery walks so
    // a headless timed run captures the number without in-game chat input.
    private static long _cullWalkRaycastCount;
    private static long _cullWalkRaycastTicks;
    private static long _cullWalkRaycastVisible;
    private static long _cullWalkBfsCount;
    private static long _cullWalkBfsTicks;
    private static long _cullWalkBfsVisible;
    private static long _cullWalkSinceLog;
    public static volatile bool CullWalkLogEnabled;
    public const int CullWalkLogEvery = 20;

    /// <summary>
    /// Records one full visibility-walk recompute. bfs=true when runBfsVisibility
    /// ran, false for the vanilla raycast. visibleMarked is the number of chunks the
    /// walk left visible this pass (only counted when CullWalkLogEnabled, for the
    /// raycast-vs-BFS superset A/B). Returns true when a summary should be logged now.
    /// </summary>
    public static bool RecordChunkCullerWalk(bool bfs, long elapsedTicks, int visibleMarked)
    {
        if (bfs)
        {
            Interlocked.Increment(ref _cullWalkBfsCount);
            Interlocked.Add(ref _cullWalkBfsTicks, elapsedTicks);
            Interlocked.Add(ref _cullWalkBfsVisible, visibleMarked);
        }
        else
        {
            Interlocked.Increment(ref _cullWalkRaycastCount);
            Interlocked.Add(ref _cullWalkRaycastTicks, elapsedTicks);
            Interlocked.Add(ref _cullWalkRaycastVisible, visibleMarked);
        }
        if (!CullWalkLogEnabled) return false;
        return Interlocked.Increment(ref _cullWalkSinceLog) % CullWalkLogEvery == 0;
    }

    public static string GetChunkCullerWalkSummary()
    {
        long rc = Interlocked.Read(ref _cullWalkRaycastCount);
        long rt = Interlocked.Read(ref _cullWalkRaycastTicks);
        long rv = Interlocked.Read(ref _cullWalkRaycastVisible);
        long bc = Interlocked.Read(ref _cullWalkBfsCount);
        long bt = Interlocked.Read(ref _cullWalkBfsTicks);
        long bv = Interlocked.Read(ref _cullWalkBfsVisible);
        double rMs = rc == 0 ? 0 : rt * 1000.0 / Stopwatch.Frequency / rc;
        double bMs = bc == 0 ? 0 : bt * 1000.0 / Stopwatch.Frequency / bc;
        double rVis = rc == 0 ? 0 : (double)rv / rc;
        double bVis = bc == 0 ? 0 : (double)bv / bc;
        return $"Optimum chunk culler walk: raycast walks={rc}, meanMs={rMs:0.####}, meanVisible={rVis:0.0}; bfs walks={bc}, meanMs={bMs:0.####}, meanVisible={bVis:0.0}";
    }

    public static void ResetChunkCullerWalk()
    {
        Interlocked.Exchange(ref _cullWalkRaycastCount, 0);
        Interlocked.Exchange(ref _cullWalkRaycastTicks, 0);
        Interlocked.Exchange(ref _cullWalkRaycastVisible, 0);
        Interlocked.Exchange(ref _cullWalkBfsCount, 0);
        Interlocked.Exchange(ref _cullWalkBfsTicks, 0);
        Interlocked.Exchange(ref _cullWalkBfsVisible, 0);
        Interlocked.Exchange(ref _cullWalkSinceLog, 0);
    }

    // In-client frame-time sampler for the issue #72 FPS A/B. Gated by
    // CullWalkLogEnabled so it costs nothing on a normal frame. Collects raw
    // frame-time samples (ms) in a fixed ring; every FpsLogEvery frames it logs
    // mean/P50/P95/P99 and the derived FPS, then keeps sampling. Runs entirely on
    // the render thread (window_RenderFrame), so no locking is needed.
    private const int FpsRingSize = 4096;
    private static readonly double[] _fpsRing = new double[FpsRingSize];
    private static int _fpsCount;
    private static long _fpsTotalFrames;
    public const int FpsLogEvery = 600; // ~ every 600 frames

    /// <summary>
    /// Records one client frame's time in milliseconds. Returns true when an FPS
    /// summary should be logged now (caller logs GetFrameTimeSummary()).
    /// </summary>
    public static bool RecordFrameTime(double frameMs)
    {
        if (!CullWalkLogEnabled) return false;
        int idx = _fpsCount % FpsRingSize;
        _fpsRing[idx] = frameMs;
        _fpsCount++;
        _fpsTotalFrames++;
        return _fpsCount % FpsLogEvery == 0;
    }

    public static string GetFrameTimeSummary()
    {
        int n = System.Math.Min(_fpsCount, FpsRingSize);
        if (n == 0) return "Optimum frame time: no samples";
        var copy = new double[n];
        System.Array.Copy(_fpsRing, copy, n);
        System.Array.Sort(copy);
        double sum = 0;
        for (int i = 0; i < n; i++) sum += copy[i];
        double mean = sum / n;
        double p50 = copy[(int)(n * 0.50)];
        double p95 = copy[System.Math.Min(n - 1, (int)(n * 0.95))];
        double p99 = copy[System.Math.Min(n - 1, (int)(n * 0.99))];
        double meanFps = mean > 0 ? 1000.0 / mean : 0;
        double p95Fps = p95 > 0 ? 1000.0 / p95 : 0;
        return $"Optimum frame time: frames={_fpsTotalFrames}, samples={n}, meanMs={mean:0.###} ({meanFps:0.0} fps), p50Ms={p50:0.###}, p95Ms={p95:0.###} ({p95Fps:0.0} fps), p99Ms={p99:0.###}";
    }

    public static void ResetFrameTime()
    {
        _fpsCount = 0;
        _fpsTotalFrames = 0;
        System.Array.Clear(_fpsRing);
    }

    // Chunk deserialization parallelism diagnostics
    private static long _chunkDeserializeParallelColumns;
    private static long _chunkDeserializeParallelChunks;

    public static void RecordChunkDeserializeParallel(int chunksInColumn)
    {
        Interlocked.Increment(ref _chunkDeserializeParallelColumns);
        Interlocked.Add(ref _chunkDeserializeParallelChunks, chunksInColumn);
    }

    public static void ResetChunkDeserializeParallel()
    {
        Interlocked.Exchange(ref _chunkDeserializeParallelColumns, 0);
        Interlocked.Exchange(ref _chunkDeserializeParallelChunks, 0);
    }

    public static string GetChunkDeserializeParallelSummary()
    {
        long columns = Interlocked.Read(ref _chunkDeserializeParallelColumns);
        long chunks = Interlocked.Read(ref _chunkDeserializeParallelChunks);
        return $"Optimum chunk deserialize parallel: columns={columns}, chunks={chunks}";
    }

    /// <summary>
    /// Issue #85: Returns diagnostic summary of detected conflicting guest mods (e.g. Komet).
    /// </summary>
    public static string GetConflictingModsSummary()
    {
        return OptimumConfig.KometDetected
            ? $"Optimum conflicting mods: {OptimumCompatibilityGuard.GetKometStatusLine()}"
            : "Optimum conflicting mods: none detected";
    }

    /// <summary>
    /// Issue #85: Returns diagnostic summary of detected performance ecosystem mods.
    /// </summary>
    public static string GetPerformanceModsSummary()
    {
        return OptimumCompatibilityGuard.GetPerformanceModsSummary();
    }

    private static long _meshPoolsAllocated;
    private static long _meshPoolsReclaimed;
    private static long _meshPoolReclaimedBytes;

    public static long MeshPoolsAllocated => Interlocked.Read(ref _meshPoolsAllocated);
    public static long MeshPoolsReclaimed => Interlocked.Read(ref _meshPoolsReclaimed);
    public static long MeshPoolReclaimedBytes => Interlocked.Read(ref _meshPoolReclaimedBytes);

    public static void RecordMeshPoolAllocated()
    {
        Interlocked.Increment(ref _meshPoolsAllocated);
    }

    public static void RecordMeshPoolReclaimed(long estimatedBytes)
    {
        Interlocked.Increment(ref _meshPoolsReclaimed);
        if (estimatedBytes > 0)
        {
            Interlocked.Add(ref _meshPoolReclaimedBytes, estimatedBytes);
        }
    }

    public static void ResetMeshPoolReclaimCounters()
    {
        Interlocked.Exchange(ref _meshPoolsAllocated, 0);
        Interlocked.Exchange(ref _meshPoolsReclaimed, 0);
        Interlocked.Exchange(ref _meshPoolReclaimedBytes, 0);
    }

    public static string GetGlReclaimSummary()
    {
        return $"Optimum GL finalizer reclaim: vaos={OptimumGlReclaimQueue.ReclaimedVaoCount}, buffers={OptimumGlReclaimQueue.ReclaimedBufferCount}, textures={OptimumGlReclaimQueue.ReclaimedTextureCount}, pending={OptimumGlReclaimQueue.PendingTotalCount}, drains={OptimumGlReclaimQueue.DrainCount}, modBypass=(tex={OptimumGlReclaimQueue.LoadedTextureFinalizerPatchedByMod}, vao={OptimumGlReclaimQueue.VaoFinalizerPatchedByMod})";
    }

    public static string GetMeshPoolReclaimSummary()
    {
        long allocated = MeshPoolsAllocated;
        long reclaimed = MeshPoolsReclaimed;
        long reclaimedBytes = MeshPoolReclaimedBytes;
        double reclaimedMb = reclaimedBytes / (1024.0 * 1024.0);
        return $"Optimum mesh pool reclaim: enabled={OptimumConfig.MeshPoolReclaimEnabled}, allocated={allocated}, reclaimed={reclaimed}, reclaimedEstMB={reclaimedMb:0.0}";
    }

    private static long _chunkSortCalls;
    private static long _chunkSortPoolsOrdered;
    private static long _chunkSortSpansSorted;

    public static long ChunkSortCalls => Interlocked.Read(ref _chunkSortCalls);
    public static long ChunkSortPoolsOrdered => Interlocked.Read(ref _chunkSortPoolsOrdered);
    public static long ChunkSortSpansSorted => Interlocked.Read(ref _chunkSortSpansSorted);

    public static void RecordChunkDrawSort(int poolsOrdered, int spansSorted)
    {
        Interlocked.Increment(ref _chunkSortCalls);
        if (poolsOrdered > 0)
        {
            Interlocked.Add(ref _chunkSortPoolsOrdered, poolsOrdered);
        }
        if (spansSorted > 0)
        {
            Interlocked.Add(ref _chunkSortSpansSorted, spansSorted);
        }
    }

    public static void ResetChunkDrawSortCounters()
    {
        Interlocked.Exchange(ref _chunkSortCalls, 0);
        Interlocked.Exchange(ref _chunkSortPoolsOrdered, 0);
        Interlocked.Exchange(ref _chunkSortSpansSorted, 0);
    }

    public static string GetFrontToBackSortSummary()
    {
        return $"Optimum front-to-back chunk sort: enabled={OptimumConfig.FrontToBackChunkSortEnabled}, calls={ChunkSortCalls}, poolsOrdered={ChunkSortPoolsOrdered}, spansSorted={ChunkSortSpansSorted}";
    }

    private static long _chunkFaceBucketTrisKept;
    private static long _chunkFaceBucketTrisCulled;
    private static long _chunkFaceBucketSpansEmitted;

    public static long ChunkFaceBucketTrisKept => Interlocked.Read(ref _chunkFaceBucketTrisKept);
    public static long ChunkFaceBucketTrisCulled => Interlocked.Read(ref _chunkFaceBucketTrisCulled);
    public static long ChunkFaceBucketSpansEmitted => Interlocked.Read(ref _chunkFaceBucketSpansEmitted);

    public static void RecordChunkFaceBucketCull(long keptTris, long culledTris, int spansEmitted)
    {
        if (keptTris > 0)
        {
            Interlocked.Add(ref _chunkFaceBucketTrisKept, keptTris);
        }
        if (culledTris > 0)
        {
            Interlocked.Add(ref _chunkFaceBucketTrisCulled, culledTris);
        }
        if (spansEmitted > 0)
        {
            Interlocked.Add(ref _chunkFaceBucketSpansEmitted, spansEmitted);
        }
    }

    public static void ResetChunkFaceBucketCullCounters()
    {
        Interlocked.Exchange(ref _chunkFaceBucketTrisKept, 0);
        Interlocked.Exchange(ref _chunkFaceBucketTrisCulled, 0);
        Interlocked.Exchange(ref _chunkFaceBucketSpansEmitted, 0);
    }

    public static string GetChunkFaceBucketCullSummary()
    {
        long kept = ChunkFaceBucketTrisKept;
        long culled = ChunkFaceBucketTrisCulled;
        long total = kept + culled;
        double cullPct = total > 0 ? (culled * 100.0) / total : 0.0;
        return string.Create(
            System.Globalization.CultureInfo.InvariantCulture,
            $"Optimum chunk face bucket cull: enabled={OptimumConfig.ChunkFaceBucketCullEnabled}, keptTris={kept}, culledTris={culled}, cullPct={cullPct:0.0}%, spansEmitted={ChunkFaceBucketSpansEmitted}");
    }

    private static int _ssaoDepthPositionDropped;
    private static long _ssaoGPositionSavedBytes;

    public static bool SsaoDepthPositionDropped => Volatile.Read(ref _ssaoDepthPositionDropped) != 0;
    public static long SsaoGPositionSavedBytes => Interlocked.Read(ref _ssaoGPositionSavedBytes);

    public static void RecordPrimaryGPositionState(bool dropped, long savedBytes)
    {
        Volatile.Write(ref _ssaoDepthPositionDropped, dropped ? 1 : 0);
        Interlocked.Exchange(ref _ssaoGPositionSavedBytes, Math.Max(0L, savedBytes));
    }

    public static void ResetSsaoDepthPositionDiagnostics()
    {
        Volatile.Write(ref _ssaoDepthPositionDropped, 0);
        Interlocked.Exchange(ref _ssaoGPositionSavedBytes, 0);
    }

    public static string GetSsaoDepthPositionSummary()
    {
        double savedMb = SsaoGPositionSavedBytes / (1024.0 * 1024.0);
        return $"Optimum SSAO depth position: enabled={OptimumConfig.SsaoDepthPositionEnabled}, active={OptimumConfig.EffectiveSsaoDepthPosition}, gPositionDropped={SsaoDepthPositionDropped}, savedEstMB={savedMb:0.00}";
    }

    // Issue #887: ShadowFar reuse miss-reason breakdown (zero-alloc diagnostics).
    private static long _shadowFarMissLight;
    private static long _shadowFarMissEntity;
    private static long _shadowFarMissTerrain;
    private static long _shadowFarMissCamera;
    private static long _shadowFarMissExternal;
    private static long _shadowFarMissOther;

    public static long ShadowFarMissLight => Interlocked.Read(ref _shadowFarMissLight);
    public static long ShadowFarMissEntity => Interlocked.Read(ref _shadowFarMissEntity);
    public static long ShadowFarMissTerrain => Interlocked.Read(ref _shadowFarMissTerrain);
    public static long ShadowFarMissCamera => Interlocked.Read(ref _shadowFarMissCamera);
    public static long ShadowFarMissExternal => Interlocked.Read(ref _shadowFarMissExternal);
    public static long ShadowFarMissOther => Interlocked.Read(ref _shadowFarMissOther);

    public static void RecordShadowFarMiss(OptimumShadowFarMissReason reason)
    {
        switch (reason)
        {
            case OptimumShadowFarMissReason.None:
                return;
            case OptimumShadowFarMissReason.Light:
                Interlocked.Increment(ref _shadowFarMissLight);
                break;
            case OptimumShadowFarMissReason.Entity:
                Interlocked.Increment(ref _shadowFarMissEntity);
                break;
            case OptimumShadowFarMissReason.Terrain:
                Interlocked.Increment(ref _shadowFarMissTerrain);
                break;
            case OptimumShadowFarMissReason.Camera:
                Interlocked.Increment(ref _shadowFarMissCamera);
                break;
            case OptimumShadowFarMissReason.External:
                Interlocked.Increment(ref _shadowFarMissExternal);
                break;
            case OptimumShadowFarMissReason.Other:
            default:
                Interlocked.Increment(ref _shadowFarMissOther);
                break;
        }
    }

    public static void ResetShadowFarMissCounters()
    {
        Interlocked.Exchange(ref _shadowFarMissLight, 0);
        Interlocked.Exchange(ref _shadowFarMissEntity, 0);
        Interlocked.Exchange(ref _shadowFarMissTerrain, 0);
        Interlocked.Exchange(ref _shadowFarMissCamera, 0);
        Interlocked.Exchange(ref _shadowFarMissExternal, 0);
        Interlocked.Exchange(ref _shadowFarMissOther, 0);
    }

    public static string GetShadowFarReuseSummary()
    {
        (long hits, long skips) = ShadowFarReuse.Snapshot();
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Optimum ShadowFar reuse: enabled={OptimumConfig.ShadowFarReuseEnabled}, reused={hits}, rendered={skips}, misses(light={ShadowFarMissLight}, entity={ShadowFarMissEntity}, terrain={ShadowFarMissTerrain}, camera={ShadowFarMissCamera}, external={ShadowFarMissExternal}, other={ShadowFarMissOther})");
    }

    private static int _dynamicScaleKey = 100;
    private static int _dynamicUpscalerKind;
    private static int _dynamicCachedTiers;
    private static long _dynamicDownscales;
    private static long _dynamicUpscales;
    private static long _dynamicCacheHits;
    private static long _dynamicCacheAllocations;
    private static long _dynamicCacheEvictions;
    private static long _dynamicFsrFallbacks;
    private static long _dynamicSceneGpuMsBits;
    private static long _dynamicUpscaleGpuMsBits;

    private static long _inventoryMeshPreparedHits;
    private static long _inventoryMeshBatchPreps;
    private static long _inventoryMeshLookaheadPreps;
    private static long _inventoryMeshSyncFallbacks;

    public static long InventoryMeshPreparedHits => Interlocked.Read(ref _inventoryMeshPreparedHits);
    public static long InventoryMeshBatchPreps => Interlocked.Read(ref _inventoryMeshBatchPreps);
    public static long InventoryMeshLookaheadPreps => Interlocked.Read(ref _inventoryMeshLookaheadPreps);
    public static long InventoryMeshSyncFallbacks => Interlocked.Read(ref _inventoryMeshSyncFallbacks);

    public static void RecordInventoryMeshPreparedHit() => Interlocked.Increment(ref _inventoryMeshPreparedHits);
    public static void RecordInventoryMeshBatchPrep() => Interlocked.Increment(ref _inventoryMeshBatchPreps);
    public static void RecordInventoryMeshLookaheadPrep() => Interlocked.Increment(ref _inventoryMeshLookaheadPreps);
    public static void RecordInventoryMeshSyncFallback() => Interlocked.Increment(ref _inventoryMeshSyncFallbacks);

    public static void ResetInventoryMeshPrep()
    {
        Interlocked.Exchange(ref _inventoryMeshPreparedHits, 0);
        Interlocked.Exchange(ref _inventoryMeshBatchPreps, 0);
        Interlocked.Exchange(ref _inventoryMeshLookaheadPreps, 0);
        Interlocked.Exchange(ref _inventoryMeshSyncFallbacks, 0);
    }

    public static float DynamicRenderScaleCurrent => Volatile.Read(ref _dynamicScaleKey) / 100f;
    public static OptimumDynamicUpscalerKind DynamicRenderScaleActiveUpscaler =>
        (OptimumDynamicUpscalerKind)Volatile.Read(ref _dynamicUpscalerKind);
    public static int DynamicRenderScaleCachedTiers => Volatile.Read(ref _dynamicCachedTiers);
    public static long DynamicRenderScaleDownscales => Interlocked.Read(ref _dynamicDownscales);
    public static long DynamicRenderScaleUpscales => Interlocked.Read(ref _dynamicUpscales);
    public static long DynamicRenderScaleCacheHits => Interlocked.Read(ref _dynamicCacheHits);
    public static long DynamicRenderScaleCacheAllocations => Interlocked.Read(ref _dynamicCacheAllocations);
    public static long DynamicRenderScaleCacheEvictions => Interlocked.Read(ref _dynamicCacheEvictions);
    public static long DynamicRenderScaleFsrFallbacks => Interlocked.Read(ref _dynamicFsrFallbacks);
    public static double DynamicRenderScaleSceneGpuMs => BitConverter.Int64BitsToDouble(Interlocked.Read(ref _dynamicSceneGpuMsBits));
    public static double DynamicRenderScaleUpscaleGpuMs => BitConverter.Int64BitsToDouble(Interlocked.Read(ref _dynamicUpscaleGpuMsBits));

    public static void RecordDynamicRenderScaleState(
        float scale,
        OptimumDynamicUpscalerKind upscaler,
        int cachedTiers,
        double sceneGpuMs,
        double upscaleGpuMs)
    {
        Volatile.Write(ref _dynamicScaleKey, OptimumTierCache<object>.ToScaleKey(scale));
        Volatile.Write(ref _dynamicUpscalerKind, (int)upscaler);
        Volatile.Write(ref _dynamicCachedTiers, Math.Max(0, cachedTiers));
        Interlocked.Exchange(ref _dynamicSceneGpuMsBits, BitConverter.DoubleToInt64Bits(Math.Max(0.0, sceneGpuMs)));
        Interlocked.Exchange(ref _dynamicUpscaleGpuMsBits, BitConverter.DoubleToInt64Bits(Math.Max(0.0, upscaleGpuMs)));
    }

    public static void RecordDynamicRenderScaleStep(bool isDownscale)
    {
        if (isDownscale) Interlocked.Increment(ref _dynamicDownscales);
        else Interlocked.Increment(ref _dynamicUpscales);
    }

    public static void RecordDynamicRenderScaleCacheHit() => Interlocked.Increment(ref _dynamicCacheHits);
    public static void RecordDynamicRenderScaleCacheAlloc() => Interlocked.Increment(ref _dynamicCacheAllocations);
    public static void RecordDynamicRenderScaleCacheEvict() => Interlocked.Increment(ref _dynamicCacheEvictions);
    public static void RecordDynamicRenderScaleFsrFallback() => Interlocked.Increment(ref _dynamicFsrFallbacks);

    public static void ResetDynamicRenderScaleDiagnostics()
    {
        Volatile.Write(ref _dynamicScaleKey, 100);
        Volatile.Write(ref _dynamicUpscalerKind, 0);
        Volatile.Write(ref _dynamicCachedTiers, 0);
        Interlocked.Exchange(ref _dynamicDownscales, 0);
        Interlocked.Exchange(ref _dynamicUpscales, 0);
        Interlocked.Exchange(ref _dynamicCacheHits, 0);
        Interlocked.Exchange(ref _dynamicCacheAllocations, 0);
        Interlocked.Exchange(ref _dynamicCacheEvictions, 0);
        Interlocked.Exchange(ref _dynamicFsrFallbacks, 0);
        Interlocked.Exchange(ref _dynamicSceneGpuMsBits, 0);
        Interlocked.Exchange(ref _dynamicUpscaleGpuMsBits, 0);
    }

    public static string GetDynamicRenderScaleSummary()
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Optimum dynamic render scale: enabled={OptimumConfig.DynamicRenderScaleEnabled}, active={OptimumConfig.EffectiveDynamicRenderScale}, scale={DynamicRenderScaleCurrent:F2}, upscaler={DynamicRenderScaleActiveUpscaler}, sceneMs={DynamicRenderScaleSceneGpuMs:0.00}, upscaleMs={DynamicRenderScaleUpscaleGpuMs:0.00}, cachedTiers={DynamicRenderScaleCachedTiers}, cacheHits={DynamicRenderScaleCacheHits}, cacheAllocs={DynamicRenderScaleCacheAllocations}, cacheEvicts={DynamicRenderScaleCacheEvictions}, downscales={DynamicRenderScaleDownscales}, upscales={DynamicRenderScaleUpscales}, fsrFallbacks={DynamicRenderScaleFsrFallbacks}");
    }

    // Issue #640: Common NatFloat / Packet_NatFloat reuse diagnostics.
    private static long _commonNatFloatReused;
    private static long _commonNatFloatAllocated;
    private static long _commonPacketNatFloatReused;
    private static long _commonPacketNatFloatAllocated;

    public static long CommonNatFloatReused => Interlocked.Read(ref _commonNatFloatReused);
    public static long CommonNatFloatAllocated => Interlocked.Read(ref _commonNatFloatAllocated);
    public static long CommonPacketNatFloatReused => Interlocked.Read(ref _commonPacketNatFloatReused);
    public static long CommonPacketNatFloatAllocated => Interlocked.Read(ref _commonPacketNatFloatAllocated);

    public static void RecordCommonNatFloatReuse() => Interlocked.Increment(ref _commonNatFloatReused);
    public static void RecordCommonNatFloatAlloc() => Interlocked.Increment(ref _commonNatFloatAllocated);
    public static void RecordPacketNatFloatReuse() => Interlocked.Increment(ref _commonPacketNatFloatReused);
    public static void RecordPacketNatFloatAlloc() => Interlocked.Increment(ref _commonPacketNatFloatAllocated);

    public static void ResetCommonNatFloatCounters()
    {
        Interlocked.Exchange(ref _commonNatFloatReused, 0);
        Interlocked.Exchange(ref _commonNatFloatAllocated, 0);
        Interlocked.Exchange(ref _commonPacketNatFloatReused, 0);
        Interlocked.Exchange(ref _commonPacketNatFloatAllocated, 0);
    }

    public static string GetCommonNatFloatSummary()
    {
        long natReused = CommonNatFloatReused;
        long natAlloc = CommonNatFloatAllocated;
        long natTotal = natReused + natAlloc;
        double natPct = natTotal > 0 ? (natReused * 100.0) / natTotal : 0.0;

        long pktReused = CommonPacketNatFloatReused;
        long pktAlloc = CommonPacketNatFloatAllocated;
        long pktTotal = pktReused + pktAlloc;
        double pktPct = pktTotal > 0 ? (pktReused * 100.0) / pktTotal : 0.0;

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Optimum common NatFloat reuse: enabled={OptimumConfig.ReuseCommonNatFloatEnabled}, natReused={natReused}, natAllocated={natAlloc}, natReusePct={natPct:0.0}%, packetReused={pktReused}, packetAllocated={pktAlloc}, packetReusePct={pktPct:0.0}%");
    }

    // Issue #634: Open door / trapdoor / cabinet static mesh bake diagnostics.
    private static long _openDoorsBakedFromTransition;
    private static long _openDoorsBakedFromLoad;
    private static long _openDoorsReopenedAnimation;
    private static long _openDoorsDynamicOrSkipped;

    public static long OpenDoorsBakedFromTransition => Interlocked.Read(ref _openDoorsBakedFromTransition);
    public static long OpenDoorsBakedFromLoad => Interlocked.Read(ref _openDoorsBakedFromLoad);
    public static long OpenDoorsReopenedAnimation => Interlocked.Read(ref _openDoorsReopenedAnimation);
    public static long OpenDoorsDynamicOrSkipped => Interlocked.Read(ref _openDoorsDynamicOrSkipped);

    public static void RecordOpenDoorBakedFromTransition() => Interlocked.Increment(ref _openDoorsBakedFromTransition);
    public static void RecordOpenDoorBakedFromLoad() => Interlocked.Increment(ref _openDoorsBakedFromLoad);
    public static void RecordOpenDoorReopened() => Interlocked.Increment(ref _openDoorsReopenedAnimation);
    public static void RecordOpenDoorDynamicOrSkipped() => Interlocked.Increment(ref _openDoorsDynamicOrSkipped);

    public static void ResetOpenDoorBakeCounters()
    {
        Interlocked.Exchange(ref _openDoorsBakedFromTransition, 0);
        Interlocked.Exchange(ref _openDoorsBakedFromLoad, 0);
        Interlocked.Exchange(ref _openDoorsReopenedAnimation, 0);
        Interlocked.Exchange(ref _openDoorsDynamicOrSkipped, 0);
    }

    public static string GetOpenDoorBakeSummary()
    {
        long bakedTransition = OpenDoorsBakedFromTransition;
        long bakedLoad = OpenDoorsBakedFromLoad;
        long bakedTotal = bakedTransition + bakedLoad;
        long reopened = OpenDoorsReopenedAnimation;
        long skipped = OpenDoorsDynamicOrSkipped;

        return string.Create(
            CultureInfo.InvariantCulture,
            $"Optimum open-door bake: enabled={OptimumConfig.BakeOpenDoorsEnabled}, bakedTotal={bakedTotal} (transition={bakedTransition}, load={bakedLoad}), reopened={reopened}, dynamicOrSkipped={skipped}");
    }

    // Issue #645: BlockEntityFirepit idle server tick pause/wake diagnostics.
    private static long _firepitServerTicksPaused;
    private static long _firepitServerTicksWoken;
    private static long _firepitServerTicksDynamicOrSkipped;

    public static long FirepitServerTicksPaused => Interlocked.Read(ref _firepitServerTicksPaused);
    public static long FirepitServerTicksWoken => Interlocked.Read(ref _firepitServerTicksWoken);
    public static long FirepitServerTicksDynamicOrSkipped => Interlocked.Read(ref _firepitServerTicksDynamicOrSkipped);

    public static void RecordFirepitServerTickPaused() => Interlocked.Increment(ref _firepitServerTicksPaused);
    public static void RecordFirepitServerTickWoken() => Interlocked.Increment(ref _firepitServerTicksWoken);
    public static void RecordFirepitServerTickDynamicOrSkipped() => Interlocked.Increment(ref _firepitServerTicksDynamicOrSkipped);

    public static void ResetFirepitServerTickCounters()
    {
        Interlocked.Exchange(ref _firepitServerTicksPaused, 0);
        Interlocked.Exchange(ref _firepitServerTicksWoken, 0);
        Interlocked.Exchange(ref _firepitServerTicksDynamicOrSkipped, 0);
    }

    public static string GetFirepitServerTickSummary()
    {
        return string.Create(
            CultureInfo.InvariantCulture,
            $"Optimum firepit idle server tick: enabled={OptimumConfig.FirepitIdleServerTickEnabled}, paused={FirepitServerTicksPaused}, woken={FirepitServerTicksWoken}, dynamicOrSkipped={FirepitServerTicksDynamicOrSkipped}");
    }
}

/// <summary>
/// Issue #887: Classification of why a ShadowFar reuse check fell back to a fresh render.
/// </summary>
public enum OptimumShadowFarMissReason
{
    None = 0,
    Light = 1,
    Entity = 2,
    Terrain = 3,
    Camera = 4,
    External = 5,
    Other = 6
}

/// <summary>
/// Issue #75: Memory layout for an OpenGL 4.3 DrawElementsIndirectCommand struct (20 bytes).
/// Used by glMultiDrawElementsIndirect to dispatch chunk mesh batches.
/// </summary>
[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Pack = 1)]
public struct DrawElementsIndirectCommand
{
    public uint Count;
    public uint InstanceCount;
    public uint FirstIndex;
    public int BaseVertex;
    public uint BaseInstance;

    public const int SizeInBytes = 20;

    public DrawElementsIndirectCommand(uint count, uint instanceCount, uint firstIndex, int baseVertex, uint baseInstance)
    {
        Count = count;
        InstanceCount = instanceCount;
        FirstIndex = firstIndex;
        BaseVertex = baseVertex;
        BaseInstance = baseInstance;
    }
}

/// <summary>
/// Issue #75: Helper routines for GPU indirect rendering capability detection,
/// command translation, and safe fallback.
/// </summary>
public static class OptimumIndirectRendering
{
    public static int BuildCommands(
        int[] indicesStartsByte,
        int[] indicesSizes,
        int groupCount,
        DrawElementsIndirectCommand[] targetArray)
    {
        if (indicesStartsByte == null || indicesSizes == null || targetArray == null)
        {
            return 0;
        }

        int count = Math.Min(groupCount, Math.Min(indicesSizes.Length, targetArray.Length));
        for (int i = 0; i < count; i++)
        {
            uint firstIndex = (uint)(indicesStartsByte[i * 2] / 4);
            uint indexCount = (uint)Math.Max(0, indicesSizes[i]);
            targetArray[i] = new DrawElementsIndirectCommand(indexCount, 1u, firstIndex, 0, 0u);
        }

        return count;
    }

    public static bool ValidateCommand(in DrawElementsIndirectCommand cmd, int maxIndicesCount)
    {
        if (cmd.InstanceCount == 0 || cmd.Count == 0) return false;
        if (cmd.FirstIndex + cmd.Count > (uint)maxIndicesCount) return false;
        return true;
    }
}
