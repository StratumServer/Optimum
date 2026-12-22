using System;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;
using Optimum.Patcher;

namespace Optimum.Patcher;

public static class Program
{
    public static int Main(string[] args) => Run(args);

    public static int Run(string[] args) => Run(args, out _);

    public static int Run(string[] args, out string? patchedSha256)
    {
        AssemblyWriter.ClearLastWrittenSha256();
        try
        {
            int exitCode = RunCore(args);
            patchedSha256 = exitCode == 0 ? AssemblyWriter.ConsumeLastWrittenSha256() : null;
            return exitCode;
        }
        finally
        {
            AssemblyWriter.ClearLastWrittenSha256();
        }
    }

    private static int RunCore(string[] args)
    {
        // Verification mode for check-vanilla-compat.sh: report decompiler
        // type-misbinding artifacts (same-named cast target bound to the wrong
        // namespace, the EventHelper System.Func/API Func class of bug).
        if (args.Length == 3 && args[0] == "--compare-casts")
        {
            if (!File.Exists(args[1])) { Console.Error.WriteLine($"Not found: {args[1]}"); return 1; }
            if (!File.Exists(args[2])) { Console.Error.WriteLine($"Not found: {args[2]}"); return 1; }
            var divergences = CastComparer.Compare(args[1], args[2]);
            foreach (var d in divergences)
                Console.Error.WriteLine($"  CAST DIVERGENCE: {d}");
            Console.WriteLine($"{divergences.Count} cast divergence(s) between {Path.GetFileName(args[1])} and {Path.GetFileName(args[2])}");
            return divergences.Count == 0 ? 0 : 1;
        }

if (args.Length == 4 && args[0] == "--api")
{
    return ApiPatcher.Patch(args[1], args[2], args[3]) ? 0 : 1;
}

if (args.Length == 5 && args[0] == "--mod")
{
    return ModPatcher.Patch(args[1], args[2], args[3], args[4]) ? 0 : 1;
}

if (args.Length < 3)
{
    Console.Error.WriteLine("Usage: Optimum.Patcher <vanilla.dll> <compiled.dll> <output.dll>");
    Console.Error.WriteLine("       Optimum.Patcher --compare-casts <vanilla.dll> <compiled.dll>");
    Console.Error.WriteLine("       Optimum.Patcher --api <vanilla.dll> <contracts.dll> <output.dll>");
    Console.Error.WriteLine("       Optimum.Patcher --mod <name> <vanilla.dll> <donor.dll> <output.dll>");
    return 1;
}

string vanillaPath = args[0];
string compiledPath = args[1];
string outputPath = args[2];

if (!File.Exists(vanillaPath)) { Console.Error.WriteLine($"Not found: {vanillaPath}"); return 1; }
if (!File.Exists(compiledPath)) { Console.Error.WriteLine($"Not found: {compiledPath}"); return 1; }

Console.WriteLine($"Patching {Path.GetFileName(vanillaPath)}...");

// --- Phase 2a: Types to inject ---
var typesToInject = new List<string>
{
    "Optimum.Internal.OptimumBuildInfo",
    "Optimum.OptimumUpdateChecker",
    "Optimum.OptimumUpdateUi",
    "Optimum.Update.OverlayManifest",
    "Optimum.Update.OverlayFile",
    "Optimum.Update.OverlayStager",
    "Optimum.Update.StageProgress",
    "Optimum.Update.StageResult",
    "Optimum.Update.UpdateCheckResult",
    "Optimum.Update.UpdateFailure",
    "Optimum.Update.OptimumUpdater",
    "Optimum.Update.UpdatePhase",
    "Optimum.Update.InstallLayout",
    "Optimum.Update.UpdateResult",
    "Optimum.Update.UpdateLock",
    "Optimum.EntityLightBatchBuffer",
    "Optimum.OptimumOptiTimeGuard",
    "Optimum.PhysicsListReuseGuard",
    "Optimum.OptimumNatFloatPacketCache",
    "Optimum.OptimumHarmonyPatchState",
    "Vintagestory.Client.NoObf.OptimumGreedyMeshEmitter",
    "Vintagestory.Client.NoObf.OptimumGuiGpuProbeBackend",
    "Vintagestory.Client.NoObf.OptimumGuiSvgRecorder",
    // Issue #603: lambda-free closure helper for ClientMain.PlaySoundAtInternal
    "Vintagestory.Client.NoObf.OptimumPendingPlaySound",
    // Issue #611: lambda-free main-thread marshal request for lazy inventory meshes
    "Vintagestory.Client.NoObf.OptimumLazyInventoryMeshRequest",
    // Issue #651: bounded parallel + background lookahead inventory mesh preparation
    "Vintagestory.Client.NoObf.OptimumPreparedInventoryMesh",
    "Vintagestory.Client.NoObf.OptimumInventoryPrepTarget",
    "Vintagestory.Client.NoObf.OptimumInventoryParallelBatchState",
    "Vintagestory.Client.NoObf.OptimumInventoryParallelWorkerTask",
    "Vintagestory.Client.NoObf.OptimumInventoryLookaheadTask",
    "Vintagestory.Client.NoObf.OptimumInventoryMeshPreparer",
    // Issue #612: lambda-free main-thread tasks & worker wrapper for multi-worker meshing
    "Vintagestory.Client.NoObf.OptimumMainThreadTextureUploadTask",
    "Vintagestory.Client.NoObf.OptimumMainThreadMipmapTask",
    "Vintagestory.Client.NoObf.OptimumMainThreadDictUpdateTask",
    "Vintagestory.Client.NoObf.OptimumComposeTask",
    "Vintagestory.Client.NoObf.OptimumRefreshScheduleTask",
    "Vintagestory.Client.NoObf.OptimumTessWorkerSystem",
    // Server-side worldgen scheduler + chunk read pool (see
    // docs/implementation-plans/server-worldgen-chunk-pool-cecil-wiring-plan-2026-08-11.md):
    // parallel SQLite read pool used by ChunkServerThread/ServerSystemSupplyChunks.
    "Vintagestory.Server.OptimumChunkReadPool",
    // Issue #646: secondary hash index for O(1) ban and whitelist lookups in PlayerDataManager.
    "Vintagestory.Server.OptimumPlayerEntryIndex",
    // Issue #648: batched SQLite maintenance queries and protobuf chunk header scanner for /db prune and /db backuppartial.
    "Vintagestory.Server.OptimumDbMaintenance",
};

// --- Phase 2b: Members to inject into existing types ---
var membersToInject = new Dictionary<string, List<string>>
{
    ["Vintagestory.Client.NoObf.RenderAPIGame"] = new()
    {
        "optimumPreparedLight",
    },
    ["Vintagestory.Common.WorldMap"] = new()
    {
        "OptimumFillLightRGBSVec4f",
        "OptimumFillLightRGBSVec4fPatched",
    },
    ["Vintagestory.Client.NoObf.SystemClientTickingBlocks"] = new()
    {
        "optimumBlockRescanPending",
        "optimumLastScanStartMs",
    },
    ["Vintagestory.Client.NoObf.ClientSettings"] = new()
    {
        "OptimumEntityShadowCull",
        "OptimumShadowCullDistance",
        "OptimumDynamicLightScale",
        "OptimumBackgroundFpsLimit",
        "OptimumPreciseFramePacing",
        "OptimumRepulsionGate",
        "OptimumRepulsionDistance",
        "OptimumAnimBlockLod",
        "OptimumShadowFarVegetation",
        "OptimumWeatherWindThrottle",
        "OptimumParticleDistanceGate",
        "OptimumChiselLod",
        "OptimumChiselLodDistance",
        "OptimumDynamicLightCache",
        "OptimumRenderScale",
        "OptimumFsrSharpness",
    },
    ["Vintagestory.Client.NoObf.SystemRenderPlayerEffects"] = new()
    {
        "GetOptimumLightRadius",
        "HasLight",
    },
    ["Vintagestory.Client.NoObf.SystemRenderEntities"] = new()
    {
        "_cachedShadowCullDistance",
        "_cachedShadowCullDistanceSq",
        "ShadowCullDistanceSq",
        "OptimumEntityLightBatchSize",
        "OptimumEntityLightMinimumSamples",
        "optimumEntityLightBatchBuffer",
        "optimumEntityLightPreviousSampleCount",
        "optimumEntityLightBreaker",
        "optimumEntityShaderCacheBreaker",
        "renderedEntities",
        "shadowRenderedEntities",
        "optimumRenderedEntitiesBuilt",
        "optimumRenderedEntitiesFallbackLogged",
        "EnsureOptimumRenderedEntities",
        "PublishOptimumEntityLightSample",
        "PrepareOptimumEntityLights",
        "BeginOptimumEntityShaderSegment",
        "EndOptimumEntityShaderSegment",
    },
    ["Vintagestory.Client.NoObf.ClientChunk"] = new()
    {
        "OptimumReadLightBatch",
        "optimumTessState",
        "optimumFullDirtySeq",
        "optimumEdgeDirtySeq",
        "optimumUploadedFullSeq",
        "optimumUploadedEdgeSeq",
        "OptimumRecordDirty",
        "OptimumTryBeginWorkerTesselation",
        "OptimumFinishWorkerTesselation",
        "optimumShadowHideGen",
    },
    // Issue #72 / #817: flat-grid BFS visibility walk and ShadowFar visibility digest state reused per pass by CullInvisibleChunks.
    ["Vintagestory.Client.NoObf.ChunkCuller"] = new()
    {
        "bfsGrid",
        "bfsChunkGrid",
        "bfsLastRecalcMs",
        "bfsRecalcPending",
        "bfsLastLogMs",
        "shadowFarTargetBuf",
        "shadowFarCamX",
        "shadowFarCamZ",
        "shadowFarCurrentDim",
        "shadowFarRange",
        "shadowFarDigest",
        "shadowFarCount",
    },
    // Issue #566: nearest-first time-budgeted traversability queue state on SystemChunkVisibilityCalc.
    ["Vintagestory.Client.NoObf.SystemChunkVisibilityCalc"] = new()
    {
        "incomingTrav",
        "drainedIncoming",
        "travWorkHeap",
        "travPopBatch",
        "travTrackedCount",
        "ConnectFacesToMask",
    },
    // Issue #74: reusable ItemRenderInfo scratch + fill/reset helpers so the GUI
    // item render path avoids a per-slot allocation without touching the public API.
    ["Vintagestory.Client.NoObf.InventoryItemRenderer"] = new()
    {
        "optimumGuiRenderInfoScratch",
        "FillItemStackRenderInfo",
        "ResetItemRenderInfo",
    },
    ["Vintagestory.Client.NoObf.ClientPlatformWindows"] = new()
    {
        "_optimumSettingsInitialized",
        "EnsureOptimumDefaults",
        "_optimumTimerResolutionRaised",
        "OptimumTimeBeginPeriod",
        "OptimumTimeEndPeriod",
        "EnsureOptimumTimerResolution",
        "OptimumOnProcessExit",
        "_optimumFocusLostStopwatch",
        "optimumFsrDisabled",
        "DisableOptimumFsr",
        "_optimumSingleIndirectBufferId",
        "_optimumSingleIndirectBufferCapacity",
        "_optimumSharedIndirectCommands",
        "reclaimVaoScratch",
        "reclaimBufferScratch",
        "reclaimTextureScratch",
        "DrainFinalizerReclaimQueues",
        "FlushFinalizerReclaimQueuesOnShutdown",
        "DrainFinalizerReclaimQueuesCore",
        "optimumDynamicController",
        "optimumTierCache",
        "optimumGpuTimerRing",
        "optimumStartQueries",
        "optimumPreUpscaleQueries",
        "optimumEndQueries",
        "optimumTimestampBits",
        "optimumPendingExitLock",
        "optimumPendingExitReason",
        "optimumPendingExitMode",
        "optimumPendingExitTaken",
        "optimumPendingExitTimer",
        "TakeOptimumPendingExit",
        "OptimumPendingExitTimedOut",
        "optimumTimestampChecked",
        "optimumFrameQueryOpen",
        "optimumFrameQuerySlot",
        "optimumLastPrimaryTexId",
        "optimumLastPrimaryLinear",
        "optimumDynamicBaselineScale",
        "optimumDynamicBaselineWidth",
        "optimumDynamicBaselineHeight",
        "optimumDrainScratch",
        "optimumFinalLastProgram",
        "optimumFinalLastProgramId",
        "optimumFinalDisableFxaaLoc",
        "optimumSsaoLastProgram",
        "optimumSsaoLastProgramId",
        "optimumClearWhite",
        "optimumClearBlack",
        "optimumLastFsrEasuProgram",
        "optimumLastFsrEasuProgramId",
        "optimumLastFsrInputWidth",
        "optimumLastFsrInputHeight",
        "optimumLastFsrRcasProgram",
        "optimumLastFsrRcasProgramId",
        "optimumLastFsrOutputWidth",
        "optimumLastFsrOutputHeight",
        "optimumLastFsrSharpness",
        "OptimumPopulateScaledFrameBuffers",
        "OptimumEnsureFsrFramebuffer",
        "OptimumResetDynamicStateAfterRebuild",
        "OptimumDisposeScaledTierFrameBuffers",
        "OptimumDisposeFallbackTiersBeforeRebuild",
        "OptimumDisposeDynamicQueryObjects",
        "OptimumEnsureDynamicQueryObjects",
        "OptimumDrainDynamicQueries",
        "OptimumSyncPrimaryFilter",
        "OptimumActivateScaleTier",
        "OptimumUpdateDynamicResolution",
        "OptimumEmitDynamicQueryTimestamp",
    },
    ["Vintagestory.Client.NoObf.ShaderPrograms"] = new()
    {
        "FsrEasu",
        "FsrRcas",
    },
    ["Vintagestory.Client.NoObf.ShaderRegistry"] = new()
    {
        "EnsureShaderCapacity",
        "RegisterOptimumShaderProgram",
        "VerifyOptimumSsaoDepthContracts",
        "HasOptimumSsaoDepthContract",
        "DowngradeOptimumSsaoDepthPrefixes",
    },
    ["Vintagestory.Client.NoObf.SystemRenderOITLayers"] = new()
    {
        "optimumOitDisabled",
        "optimumOitFailureLogged",
        "RestoreVanillaTransparentState",
        "DisableOptimumOit",
        "optimumOitCachedFbs",
        "optimumOitCachedRevealIds",
        "optimumOitCachedAccumIds",
        "optimumOitCachedWidths",
        "optimumOitCachedHeights",
        "optimumOitCacheCount",
        "OptimumEnsureOitCacheAllocated",
        "OptimumRemoveOitCacheAt",
        "OptimumCleanupDisposedOitEntries",
        "OptimumEvictOitEntryForFb",
        "OptimumTryActivateCachedOit",
        "OptimumStoreCachedOit",
        "OptimumFreeAllOitResources",
    },
    ["Vintagestory.Client.NoObf.SystemRenderOITLayers/BeforeOIT"] = new()
    {
        "optimumSavedShader",
        "optimumNeedsRebuild",
        "OptimumPrepareOitFrame",
        "OptimumRecoverOitFailure",
    },
    // Settings tab: inject the field, callbacks, and hook helper
    ["Vintagestory.Client.NoObf.GuiCompositeSettings"] = new()
    {
        "oButtonBounds",
        "optimumContentBounds",
        "optimumRowY",
        "optimumColumn",
        "optimumCol0Y",
        "optimumCol1Y",
        "optimumControls",
        "OnOptimumScrollChanged",
        "GetOptimumLabelFeature",
        "AddOptimumLabelRow",
        "AddOptimumSwitchRow",
        "AddOptimumSliderRow",
        "AddOptimumDropdownRow",
        "AddOptimumCompatibilityText",
        "AddOptimumCompatibilityStatus",
        "DisableOptimumFeatureControl",
        "OnOptimumOptions",
        "_AddOptimumTab",
        "onOptimumUserFeedbackClicked",
        "onOptimumProfilerClicked",
        "onOptimumBackgroundFpsChanged",
        "onOptimumSmoothChunkStreamingChanged",
        "onOptimumFramePacingChanged",
        "onOptimumShadowCullChanged",
        "onOptimumShadowDistChanged",
        "onOptimumRepulsionChanged",
        "onOptimumRepulsionDistChanged",
        "onOptimumDynLightChanged",
        "onOptimumAnimBlockLodChanged",
        "onOptimumShadowFarVegChanged",
        "onOptimumWeatherWindChanged",
        "onOptimumParticleDistChanged",
        "onOptimumChiselLodChanged",
        "onOptimumChiselLodDistChanged",
        "onOptimumOcclusionScaleChanged",
        "onOptimumDynLightCacheChanged",
        "onOptimumEntityLightBatchChanged",
        "onOptimumEntityShaderCacheChanged",
        "onOptimumRenderScaleChanged",
        "onOptimumFsrSharpnessChanged",
        "onOptimumGuiRenderBackendChanged",
        "onOptimumGodRaysCapChanged",
#if OPTIMUM_GREEDY_MESH
        "GetOptimumGreedyMeshPresetIndex",
        "onOptimumGreedyMeshPresetChanged",
        "onOptimumGreedyMeshChanged",
        "onOptimumGreedySpanChanged",
        "onOptimumGreedyLightTolChanged",
        "onOptimumGreedyFarDistChanged",
#endif
    },
    // GuiManager: reusable scratch buffers replacing per-call .ToList() snapshots
    ["Vintagestory.Client.NoObf.GuiManager"] = new()
    {
        "_scratchBlockTexturesLoaded",
        "_scratchLevelFinalize",
        "_scratchOwnPlayerData",
        "_scratchFinalizeFrame",
        "_scratchKeyDownOpened",
        "_scratchKeyUp",
        "_scratchKeyPress",
        "_scratchMouseDown",
        "_scratchMouseUp",
        "_scratchMouseMove",
    },
    // HudDebugScreen (#572): frame size the graph mesh was built for
    ["Vintagestory.Client.NoObf.HudDebugScreen"] = new()
    {
        "frameSlicesWidth",
        "frameSlicesHeight",
    },
    // DrawWorldInteractionUtil (#571): what the help showed last, and the scratch lists used to compare it
    ["Vintagestory.Client.NoObf.DrawWorldInteractionUtil"] = new()
    {
        "lines",
        "lineStacks",
        "parts",
        "shownParts",
        "values",
        "shownValues",
        "describeLines",
        "describeHotKey",
        "sameAsShown",
    },
    // AmbientManager: reusable scratch buffers replacing per-frame array/BlockPos allocations
    ["Vintagestory.Client.NoObf.AmbientManager"] = new()
    {
        "_updateAmbientFogColorScratch",
        "_updateAmbientAmbientColorScratch",
        "_waterColorHsvScratch",
        "_waterColorRgbScratch",
        "_daylightBlockPosScratch",
        "_colorGradingBlockPosScratch",
    },
    // SystemRenderSkyColor: reusable scratch vectors replacing per-frame Vec3f allocations
    ["Vintagestory.Client.NoObf.SystemRenderSkyColor"] = new()
    {
        "_scratchViewVector",
        "_scratchPlayerPos",
    },
    // Issue #386: reusable particle spawn properties on the main thread
    ["Vintagestory.Client.NoObf.ParticleManager"] = new()
    {
        "reusableSpawnProps",
    },
    // ChunkRenderer: scratch chunk-origin vector and pool-location lists reused per chunk upload
    ["Vintagestory.Client.NoObf.ChunkRenderer"] = new()
    {
        "chunkOriginScratch",
        "centerPoolLocationsScratch",
        "edgePoolLocationsScratch",
        "optimumTextureLodBias",
        "ApplyOptimumTextureLodBias",
        "ApplyOptimumCustomSamplerLodBias",
        "ApplyOptimumProgramSamplerLodBias",
        "optimumTerrainShadowGen",
        "optimumShadowFarVisEpoch",
        "optimumLastShadowFarVisEpoch",
        "optimumLastShadowFarVisDigest",
        "optimumLastShadowFarVisCount",
        "optimumLastShadowFarVisRangeStamp",
        "SwapVisibleBuffersWithShadowFarDigest",
        "InvalidateOptimumShadowFarVisibility",
    },
    // ChunkTesselatorManager: skip RecalcPriority+Sort when the player hasn't moved
    // (_lastSortPlayerPos/_lastSortYaw), plus the multi-tesselator worker pool and
    // upload-handoff backpressure fields the wiring plan ships alongside them.
    ["Vintagestory.Client.NoObf.ChunkTesselatorManager"] = new()
    {
        "_lastSortPlayerPos",
        "_lastSortCameraPos",
        "_lastSortYaw",
        "_lastSortPitch",
        "_lastSortCameraMode",
        "_lastSortCameraFov",
        "_lastSortCameraZNear",
        "_lastSortCameraZFar",
        "_lastSortScreenWidth",
        "_lastSortScreenHeight",
        "_prioritySortFrustumRefreshPending",
        "queueNeedsSort",
        "tesselators",
        "uploadSpaceSignal",
        "uploadCapacity",
        "workerBacklogLimit",
        "optimumUploadWindowChunks",
        "optimumUploadWindowSeconds",
        "optimumSmoothedUploadRate",
        "PrimaryTesselator",
        "_optimumRecalcPriority",
        "OptimumRecalcPriority",
        "prioritySortTimestamp",
        "priorityAgeUnitsPerTick",
        "OptimumFrameUploadDone",
        "optimumVisibilitySampleCapacity",
        "optimumVisibilityBounds",
        "optimumVisibilityQueueAgeTicks",
        "optimumVisibilityClassifications",
        "optimumVisibilitySampleCount",
        "optimumVisibilityAttempted",
        "optimumVisibilityCapacityDropped",
        "optimumVisibilityCaptureTicks",
        "optimumVisibilityRendererRegistered",
        "optimumVisibilityRenderer",
        "optimumVisibilityFailureLogged",
        "optimumHasPreviousUploadFrame",
        "optimumPreviousFrameUploaded",
        "optimumVisibilityFrameDeltaSeconds",
        "optimumVisibilityFrameHasPrevious",
        "optimumVisibilityFramePreviousUploaded",
        "optimumVisibilityFramePending",
        "OptimumEnsureVisibilityRenderer",
        "OptimumUnregisterVisibilityRenderer",
        "OptimumCaptureVisibilitySample",
        "OptimumIsValidVisibilityBounds",
        "OptimumLogVisibilityFailure",
        "OnOptimumAfterFrustum",
        "OptimumRecordVisibilityFrame",
        "OptimumFlushPendingVisibilityFrame",
        "OnOptimumLeaveWorld",
        "tlChunkPos",
        "optimumAtlasEpoch",
        "optimumAtlasTextureIds",
        "optimumShapeReloadEpoch",
        "get_WorkerCount",
        "CreateWorkerTesselator",
        "CreateWorkerSystem",
        "WakeWorkersForShutdown",
        "DrainUploadQueues",
        "OnLightlevelsReceived",
        "OnRuntimeAtlasAdded",
        "optimumLightlevelsReceived",
        "optimumBlockTexturesLoaded",
        "optimumSecondaryWorkersInitialized",
        "optimumWorkersReady",
        "optimumFallbackToPrimaryWorker",
        "optimumPrimaryBlockTesselatorSnapshot",
        "tlCachedSlotManager",
        "tlCachedWorkerSlot",
        "get_OptimumFallbackToPrimaryWorker",
        "OptimumEnsureSecondaryWorkersInitialized",
        "OptimumValidateWorkerBlockTesselators",
        "OptimumCheckPrimaryBlockTesselatorsDrift",
        "OptimumEnablePrimaryWorkerFallback",
        "OptimumGetCurrentWorkerSlot",
    },
    // ChunkTesselator: chisel LOD pool routing helpers and fields
    ["Vintagestory.Client.NoObf.ChunkTesselator"] = new()
    {
        "currentOptimumChiselModeldataByRenderPassByLodLevel",
        "centerOptimumChiselModeldataByRenderPassByLodLevel",
        "edgeOptimumChiselModeldataByRenderPassByLodLevel",
        "MergeTesselatedChunkParts",
        "populateOptimumChiselTesselatedChunkPart",
        "OptimumCloneChunkMesh",
        "optimumManager",
        "optimumWorkerAtlasEpoch",
        "optimumWorkerShapeEpoch",
        "optimumMeshProfileActive",
        "OptimumSnapshotBlockTesselators",
        "OptimumHasMatchingBlockTesselatorTypes",
        "OptimumFindChangedBlockTesselatorSlot",
        "OptimumGetBlockTesselatorTypeName",
    },
    ["Vintagestory.Client.NoObf.SurfaceLayerTesselator"] = new()
    {
        "tmpPos",
    },
    ["Vintagestory.Client.NoObf.BleedingJsonTesselator"] = new()
    {
        "tmpPos",
    },
    // TesselatedChunkPart: carry chisel LOD distance choice into pool locations + mirrored edge LOD upload
    ["Vintagestory.Client.NoObf.TesselatedChunkPart"] = new()
    {
        "optimumUseChiselLodDistance",
        "AddToPools",
        "UploadLodSlot",
    },
    // ICoreClientAPI.IsTesselationThread implementations (patches/VintagestoryApi/Client/API/
    // ICoreClientAPI.cs.patch adds the interface member; every implementer needs a body or the
    // type fails to load at runtime - this is what crashed the server at GameReady, T-TypeLoad
    // on ClientCoreAPI, caught by scripts/tests/run-server-smoke.sh). ClientCoreAPI forwards to
    // ClientMain, which needs the field its body reads. Now that ClientMain::Start (below) is
    // transplanted and registers the tesselation worker thread, this returns true on that
    // thread instead of always false - flips VSSurvivalMod/Systems/Cooking/MealMeshCache.cs's
    // guard from "build the meal mesh inline" to "defer to the main thread", the intended fix.
    ["Vintagestory.Client.NoObf.ClientCoreAPI"] = new()
    {
        "IsTesselationThread",
    },
    ["Vintagestory.Client.Gui.MainMenuAPI"] = new()
    {
        "IsTesselationThread",
    },
    ["Vintagestory.Client.NoObf.ClientMain"] = new()
    {
        "tesselationWorkers",
        "IsTesselationThread",
        "RegisterTesselationThread",
        "GetTesselationWorkerSlot",
        "ChunkTesselatorManager",
        "InvokeStartPlaying",
        "AssignCachedTexture",
        "optimumShadowMapSystem",
    },
    // Issue #608 / #817: ShadowFar map caching and camera-delta reprojection
    ["Vintagestory.Client.NoObf.SystemRenderShadowMap"] = new()
    {
        "optimumUndergroundShadowSuppressed",
        "optimumShadowBlockPosScratch",
        "optimumShadowFarReuse",
        "optimumShadowBoxWidth",
        "optimumShadowBoxHeight",
        "optimumExternalProbeValid",
        "optimumExternalProbeActive",
        "optimumExternalProbeDigest",
        "optimumExternalProbeCount",
        "optimumExternalProbeMaxRange",
        "InvalidateOptimumShadowFar",
        "ResetOptimumShadowFarSession",
        "TryReuseOptimumShadowFar",
        "OptimumIsExternalShadowRendererActive",
        "OptimumReadTerrainShadowGen",
        "OptimumShouldTrackShadowEntity",
        "OptimumCommitShadowFarSnapshot",
    },
    // Issue #603: audio lifecycle synchronization, PCM retention cleanup, and intro music disposal
    ["Vintagestory.Client.NoObf.AudioMetaData"] = new()
    {
        "decodeLock",
        "activeOwnerCount",
        "unloadRequested",
        "bufferLock",
        "sharedBufferId",
        "sharedBufferEpoch",
        "sharedBufferBytes",
        "sharedBufferUsers",
        "lastUnreferencedMs",
        "cachedDurationSeconds",
        "sharedBuffersLock",
        "activeSharedBuffers",
        "GetDecodeLock",
        "EnsurePcmLoaded",
        "AcquireOwner",
        "ReleaseOwner",
        "AcquirePcmSnapshot",
        "ReleaseManagedPcm",
        "GetBufferLock",
        "GetSharedBuffersLock",
        "GetActiveSharedBuffers",
        "EnsureDurationMetadataKnown",
        "ShouldSkipSlowPredecode",
        "HasValidSharedBuffer",
        "AcquireSharedBuffer",
        "ReleaseSharedBuffer",
        "EvictIdleSharedBuffers",
        "DisposeAllSharedBuffers",
    },
    ["Vintagestory.Client.AudioOpenAl"] = new()
    {
        "ContextGeneration",
    },
    ["Vintagestory.Client.NoObf.SystemSoundEngine"] = new()
    {
        "idleEvictTickCounter",
    },
    ["Vintagestory.Client.LoadedSoundNative"] = new()
    {
        "ownsSampleRef",
        "ownerReleased",
        "sourceLock",
        "bufferEpoch",
        "awaitingAsyncLoad",
        "explicitStopOrPause",
        "GetSourceLock",
        "ReleaseSampleOwner",
    },
    ["Vintagestory.Client.ScreenManager"] = new()
    {
        "soundAudioDataLock",
        "GetSoundAudioDataLock",
        "TryGetAudioData",
        "GetOrAddAudioData",
        "CopySoundAudioDataToAsyncTemp",
        "SnapshotSoundAudioData",
        "StopAndDisposeIntroMusic",
        "FadeAndDisposeIntroMusicWorker",
        "DisposeSoundWhenStoppedWorker",
    },
    // Issue #920: clear or unwind leaked GUI scissor stack entries at frame/dialog boundaries
    ["Vintagestory.Client.RenderAPIBase"] = new()
    {
        "ClearScissorStack",
        "RestoreScissorDepth",
    },
    // Issue #605: VAO shared index buffer ownership guard
    ["Vintagestory.Client.NoObf.VAO"] = new()
    {
        "sharedIndexBuffer",
    },
    // Issue #611: lazy inventory block and item mesh resolution on ShapeTesselatorManager
    ["Vintagestory.Client.NoObf.ShapeTesselatorManager"] = new()
    {
        "lazyReloadedShapes",
        "EnsureUnknownItemModelRef",
        "HasValidNonZeroTextureId",
        "EnsureUnknownBlockModelRef",
        "HasItemRenderVariant",
        "GetInventoryItemMeshRef",
        "EnsureBlockInventoryMeshRefOnMainThread",
        "EnsureItemInventoryMeshRefOnMainThread",
        "ResetLazyItemInventoryMeshes",
        "TryFindShapeInDict",
        "EnsureCompositeShapeLoaded",
        "EnsureLoadedForLazy",
        "ReUnloadTemporaryShapes",
        "defaultBlockMeshLock",
        "GetDefaultBlockMeshLock",
        "inventoryMeshPreparer",
        "EnsureInventoryMeshPreparer",
        "PrepareSlotGridWindow",
        "BeginInitialInventoryMeshPrefetch",
        "OptimumTesselateBlockForInventory",
        "PopulateLazyBlockColormapFlags",
        "BlockCompositeShapeUsesColormap",
        "ShapeAssetUsesColormap",
        "ShapeElementsUseColormap",
    },

    // Load-bearing dependency, wire before ServerSystemSupplyChunks: dispatchClaim's
    // field initializer only runs once .ctor is a transplant target (see targets below).
    ["Vintagestory.Server.ChunkColumnLoadRequest"] = new()
    {
        "dispatchClaim",
        "TryClaimDispatch",
        "ReleaseDispatch",
    },
    // Load-bearing dependency, wire before ServerSystemSupplyChunks/ServerSystemLoadAndSaveGame:
    // both reference chunkthread.optimumReadPool.
    ["Vintagestory.Server.ChunkServerThread"] = new()
    {
        "optimumReadPool",
        "optimumWorldgenFootprints",
        "TryAcquireOptimumWorldgenFootprint",
    },
    ["Vintagestory.Server.ServerSystemSupplyChunks"] = new()
    {
        "optimumWorldgenPassCaps",
        "optimumWorldgenPassInFlight",
        "optimumGeneratorTypeLocks",
        "optimumGeneratorMethodLocks",
        "optimumGeneratorLockRegistry",
        "optimumNextStage",
        "optimumWorldgenFaulted",
        "optimumWorldgenAuditReady",
        "optimumWorldgenWorkersStarted",
        "optimumWorldgenDispatchesInFlight",
        "optimumLightConflictLock",
        "optimumAdaptiveController",
        "optimumAdaptiveRadiusController",
        "optimumPostSpawnRaised",
        "optimumSafetyChecked",
        "optimumIdleQueue",
        "optimumWorkerIndex",
        "CheckWorldgenConcurrencySafety",
        "OptimumInitializeWorldgenWorkers",
        "IsWorldgenHandlerAllowedForParallelPass",
        "IsWorldgenHandlerDirectlySafe",
        "GetWorldgenGeneratorLock",
        "RunWorldgenGenerator",
        "RunWorldgenGeneratorsUnlocked",
        "TryClaimWorldgenPass",
        "ReleaseWorldgenPass",
        "OptimumWorldgenWorkersActive",
        "OptimumWorldgenWorkersDrained",
    },
    ["Vintagestory.Server.ServerSystemLoadAndSaveGame"] = new()
    {
        "optimumSaveBatch",
        "TryStartOptimumChunkReadPool",
        "DisposeOptimumChunkReadPool",
        "Dispose",
    },
    ["Vintagestory.Server.ServerSystemBlockSimulation"] = new()
    {
        "optimumTickSliceIndex",
    },
    ["Vintagestory.Server.ServerSystemUnloadChunks"] = new()
    {
        "optimumUnloadCandidateSet",
        "optimumOutOfRangeList",
        "optimumInRangeSet",
        "optimumUnloadGenRequests",
        "optimumUnloadGenChunks",
        "optimumUnloadGenMapChunks",
        "optimumUnloadGenLeases",
    },
    ["Vintagestory.Server.ServerSystemCompressChunks"] = new()
    {
        "optimumPlayerChunkPositions",
    },
    ["Vintagestory.Server.ServerSystemNotifyPing"] = new()
    {
        "optimumPingTimeouts",
    },
    ["Vintagestory.Server.ServerSystemRelight"] = new()
    {
        "optimumLightingDirtyChunks",
    },
    ["Vintagestory.Server.ServerChunk"] = new()
    {
        "optimumToBytesStream",
        "GetBlockEntitiesPacketsPooled",
    },
    ["Vintagestory.Server.ServerMapChunk"] = new()
    {
        "optimumToBytesStream",
    },
    ["Vintagestory.Server.ServerMapRegion"] = new()
    {
        "optimumToBytesStream",
    },
    ["Vintagestory.Server.PlayerDataManager"] = new()
    {
        "optimumBanIndex",
        "optimumWhitelistIndex",
        "GetIndexForList",
        "GetModerationEntry",
    },
    // Issue #132: client ray selection reuses its predicates and walks entity
    // chunks directly instead of building a candidate List<Entity>/Entity[].
    ["Vintagestory.Common.GameMain"] = new()
    {
        "optimumRayTraceEntityFilter",
        "optimumRayTraceEntityMatcher",
        "optimumRayTraceHitPosTmp",
        "MatchesOptimumRayTraceEntity",
        "FindNearestRayIntersectingEntity",
    },
    ["Vintagestory.Client.NoObf.SystemMouseInWorldInteractions"] = new()
    {
        "optimumSelectionBlockFilter",
        "optimumSelectionEntityFilter",
        "optimumRenderMetaBlocks",
        "IsOptimumSelectionBlockSelectable",
        "IsOptimumSelectionEntitySelectable",
    },
    ["Vintagestory.Common.GameDatabase"] = new()
    {
        "GetChunk",
    },
    ["Vintagestory.Common.EventManager"] = new()
    {
        "singleDelayedCallbackBlockKeys",
        "optimumCachedClimateDelegate",
        "optimumCachedClimateInvocations",
        "optimumCachedWindDelegate",
        "optimumCachedWindInvocations",
    },
    // Issue #469: deduplicate consecutive JToken.Parse calls via DeepClone in BlockTypeNet and ItemTypeNet
    ["Vintagestory.Common.BlockTypeNet"] = new()
    {
        "lastAttributesJson",
        "lastParsedAttributesToken",
        "ClearAttributesCache",
        "ParseAttributes",
    },
    ["Vintagestory.Common.ItemTypeNet"] = new()
    {
        "lastAttributesJson",
        "lastParsedAttributesToken",
        "ClearAttributesCache",
        "ParseAttributes",
    },
    // Issue #671: defer crafting grid recipe searches during a single client mouse-move dispatch
    ["Vintagestory.Common.InventoryCraftingGrid"] = new()
    {
        "t_mouseMoveBatchDepth",
        "t_pendingGrid",
        "t_pendingOverflow",
        "BeginMouseMoveBatch",
        "EndMouseMoveBatch",
        "FlushAllPendingRecipeSearches",
        "ScheduleOrFindMatchingRecipe",
        "EnqueuePendingRecipeSearch",
        "FlushPendingRecipeSearch",
        "ClearPendingRecipeSearch",
    },
    // ServerPackets.cs.patch: 14th file of cecil-owned.list's server section,
    // discovered during the wiring plan's triage but not audited there. Verified
    // separately: zero <>c references in either target method (the class-level
    // <>c is from an unrelated, untouched method), so no Gap A/B risk. Both new
    // fields are [ThreadStatic] - exercises the Gap A fix (CustomAttributes
    // copy) from the same pass.
    ["Vintagestory.Server.ServerPackets"] = new()
    {
        "t_bulkEntityAttributes",
        "t_bulkEntityAttributesWrapper",
        "t_bulkEntityDebugAttributes",
        "t_bulkEntityDebugAttributesWrapper",
        "t_reusableBlockEntityTree",
        "WriteBlockEntityData",
    },
    ["Packet_BlockEntity"] = new()
    {
        "optimumSharedBuffer",
        "optimumSharedOffset",
        "optimumSharedLength",
        "optimumSlab",
        "HasOptimumData",
        "SetOptimumSlice",
        "ClearOptimumSlice",
        "ReleaseAndClearOptimumSlice",
        "ReleaseAndClearOptimumSlices",
        "TryGetOptimumDataSpan",
    },
    ["Vintagestory.Server.ServerSystemSendChunks"] = new()
    {
        "ReleaseCachedPacketSlabs",
    },
    ["Vintagestory.Client.NoObf.ClientSystemEntities"] = new()
    {
        "UpdateBlockEntityFromPacket",
    },
    // HandlePlayerIdentification/CreatePacketIdentification (a version-string bump
    // each) and Launch() (needs PlayerAntiAbuseMonitor, itself gated on ServerConfig's
    // still-unshipped .ctor, see the wiring plan doc) are deliberately not wired.
    ["Vintagestory.Server.ServerMain"] = new()
    {
        "optimumCachedOnlinePlayers",
        "optimumCachedOnlinePlayersTick",
        "optimumCachedAllPlayers",
        "optimumCachedAllPlayersTick",
        "OptimumShouldSkipClient",
        "OptimumRetainBlockEntityPacketSlabs",
        "OptimumReleaseBlockEntityPacketSlabs",
        "buildServerAssetsLock",
        "serverAssetsPacketBuilt",
        "InvalidateServerAssets",
    },
    // Issue #466 & #637: cache compressed BoxedPacket_ServerAssets payload and release uncompressed source
    ["Vintagestory.Server.BoxedPacket_ServerAssets"] = new()
    {
        "compressedBuffer",
        "compressedLengthSent",
        "compressionLock",
        "isCompressedCached",
        "HasPayload",
        "CacheCompressedAndRelease",
        "ReleaseUncompressedSource",
        "DecompressForUncompressedSend",
        "Invalidate",
    },
    // Issue #612: multi-worker chunk meshing thread-safety members
    ["Vintagestory.Common.BlockChunkDataLayer"] = new()
    {
        "optimumThreadBlocksByPaletteIndex",
    },
    ["Vintagestory.Client.NoObf.CrossTesselator"] = new()
    {
        "optimumStartRot",
        "optimumEndRot",
    },
    ["Vintagestory.Client.NoObf.TCTCache"] = new()
    {
        "optimumDecorZOffsetActive",
    },
    ["Vintagestory.Client.NoObf.TesselatedChunk"] = new()
    {
        "fullSeq",
        "edgeSeq",
        "DisposeCenterParts",
        "DisposeEdgeParts",
    },
    ["Vintagestory.Client.NoObf.JsonTesselator"] = new()
    {
        "optimumMeshShadowCache",
        "PrepareWorkerSourceMeshShadow",
    },
    ["Vintagestory.Client.NoObf.TextureAtlasManager"] = new()
    {
        "atlasSyncLock",
        "optimumGenMipmapsQueued",
        "GetAtlasSyncLock",
        "SnapshotAtlasTextureIds",
        "LoadDefaultCompositeBitmap",
        "EnqueueFollowupMipmapTask",
        "FinishMipmapGeneration",
        "CommitOffthreadTextureName",
    },
    ["Vintagestory.Client.NoObf.BlendedTextureManager"] = new()
    {
        "cacheSyncLock",
        "optimumRefreshQueued",
        "GetCacheLock",
        "CompareBlendPriority",
        "RegisterRefreshTickOnMainThread",
        "OnRefreshTick",
    },
    ["Vintagestory.Client.NoObf.TerrainIlluminator"] = new()
    {
        "relightSyncLock",
        "GetRelightSyncLock",
    },
    ["Vintagestory.Client.NoObf.UnloadableShape"] = new()
    {
        "optimumPinCount",
        "optimumShapeLock",
        "GetShapeLock",
        "AcquirePin",
        "ReleasePin",
        "AcquirePinAndEnsureLoaded",
        "LoadLocked",
    },
    ["Vintagestory.Client.NoObf.ShapeTesselator"] = new()
    {
        "TryResolveShapeForTesselation",
    },
    // Issue #649: TCP/UDP buffer reuse and [ThreadStatic] OggDecoder state reuse
    ["Vintagestory.Common.TCPNetworkConnection"] = new()
    {
        "receivedBuffer",
        "receivedHead",
        "receivedTail",
        "receivedCount",
        "onReceiveCompletedCallback",
        "BeginNextReceive",
        "OnReceiveTaskCompleted",
        "HandleReceiveException",
        "ProcessReceivedChunk",
        "EnqueueReceivedBytes",
        "DequeueReceivedBytes",
    },
    ["Vintagestory.Common.ChunkIlluminator"] = new()
    {
        "optimumVisitedNodeIndex",
        "optimumVisitedKeys",
        "optimumVisitedPool",
        "optimumVisitedCount",
        "optimumBfsQueue",
        "optimumSunStack",
        "optimumSunStack2",
        "optimumNeighborChunks",
        "optimumSunPos",
        "optimumUseFastCollect",
        "optimumHarmonyPatchMask",
        "OptimumRefreshHarmonyPatchState",
        "OptimumSunlightFloodFast",
        "OptimumSunLightFloodNeighbourChunksFast",
        "OptimumCollectLightValuesFast",
        "OptimumGetOrAddVisitedNode",
        "OptimumRecalcBlockLightAtPos",
        "OptimumPushPackedSunPos",
        "OptimumSpreadSunLightInColumnPacked",
    },
    ["Vintagestory.Server.Network.TcpNetConnection"] = new()
    {
        "receivedBytes",
        "onReceiveCompletedCallback",
        "receiveLoopTcs",
        "BeginNextReceive",
        "OnReceiveTaskCompleted",
        "ProcessReceivedChunk",
        "SendPooledPayload",
    },
    ["Vintagestory.Server.Network.UdpNetServer"] = new()
    {
        "readDrainList",
        "readBatchCache",
        "lastReturnedBatch",
        "udpSendBuffer",
        "udpSendStream",
    },
    ["Vintagestory.Client.NoObf.OggDecoder"] = new()
    {
        "threadSyncState",
        "threadStreamState",
        "threadOggPage",
        "threadPacket",
        "threadComment",
        "threadBlock",
        "threadPcmOut",
        "threadPcmIndex",
    },
};

// --- Phase 2c: existing vanilla fields to retype in place (object -> Lock) ---
// Worker-pool wiring plan Step 8: the object-to-Lock retype capability
// (MemberInjector.RetypeFields/ILPatcher.RetargetFieldInitializers/
// RetypedFieldReaderVerifier) unlocks the 3 dirtyChunks*Lock fields and the
// MainThreadTasksLock field. Retyping them requires transplanting every reader
// whose donor body emits Lock.EnterScope() instead of Monitor.Enter/Exit.
// ChunkTesselatorManager::OnSeperateThreadGameTick is already a worker-pool
// target and needs no extra listing.
var fieldsToRetype = new Dictionary<string, List<string>>
{
    ["Vintagestory.Client.NoObf.TextureAtlasManager"] = new()
    {
        "atlasCreationQueued",
    },
    ["Vintagestory.Client.NoObf.ClientMain"] = new()
    {
        "dirtyChunksLock",
        "dirtyChunksPriorityLock",
        "dirtyChunksLastLock",
        "MainThreadTasksLock",
    },
};

// --- Phase 1: Method bodies to transplant ---
var targets = new List<MethodTarget>
{
    // Entity render distance cull + shadow cull (reads injected ClientSettings.Optimum* props)
    // Issue #519: transplant constructor so injected renderedEntities and shadowRenderedEntities are initialized
    new("Vintagestory.Client.NoObf.SystemRenderEntities", ".ctor", 1),
    new("Vintagestory.Client.NoObf.SystemRenderEntities", "OnRenderOpaque3D", 1),
    new("Vintagestory.Client.NoObf.SystemRenderEntities", "OnBeforeRender", 1),
    // Entity shadow cull: the actual distance gate lives here, not OnBeforeRender.
    // Found missing from this list while wiring diagnostics counters (2026-07-03);
    // ShadowCullDistanceSq was injected but nothing ever called it.
    new("Vintagestory.Client.NoObf.SystemRenderEntities", "OnRenderFrameShadows", 1),
    // Issue #385: visible and shadow entity list iteration in 3D/2D passes and lifecycle cleanup
    new("Vintagestory.Client.NoObf.SystemRenderEntities", "OnRenderAfterOIT", 1),
    new("Vintagestory.Client.NoObf.SystemRenderEntities", "OnRenderFrame2D", 1),
    new("Vintagestory.Client.NoObf.SystemRenderEntities", "Dispose", 1),
    // Issue #286: snap shadow projection translation to texel grid to prevent edge shimmering
    new("Vintagestory.Client.NoObf.SystemRenderShadowMap", "PrepareForShadowRendering", 3),
    // Issue #285: skip solar shadow cascades when deep underground with hysteresis
    new("Vintagestory.Client.NoObf.SystemRenderShadowMap", "OnRenderBefore", 1),
    // Issue #608: ShadowFar reuse with camera-delta reprojection
    new("Vintagestory.Client.NoObf.SystemRenderShadowMap", "OnRenderShadowFar", 1),
    // HudEntityNameTags: IsRendered reuse (vanilla fields only)
    new("Vintagestory.Client.NoObf.HudEntityNameTags", "OnRenderGUI", 1),
    // Issue #572: rebuild the debug graph mesh when the frame size changes instead of on a 2 s timer.
    // The vanilla EveryOtherSecond stays in the assembly, unreferenced.
    new("Vintagestory.Client.NoObf.HudDebugScreen", ".ctor", 1),
    new("Vintagestory.Client.NoObf.HudDebugScreen", "updateFrameSlicesMesh", 0),
    new("Vintagestory.Client.NoObf.HudDebugScreen", "GenFrameSlicesMesh", 0),
    // Issue #571: recompose the interaction help only when what it would draw changes. The constructor initializes the
    // injected lists; ComposeBlockWorldInteractionHelp keeps the vanilla lambda bodies and captured names.
    new("Vintagestory.Client.NoObf.DrawWorldInteractionUtil", ".ctor", 3),
    new("Vintagestory.Client.NoObf.DrawWorldInteractionUtil", "ComposeBlockWorldInteractionHelp", 1),
    new("Vintagestory.Client.NoObf.DrawWorldInteractionUtil", "Dispose", 0),
    // ChunkRenderer: shadow far vegetation skip (reads injected OptimumShadowFarVegetation)
    new("Vintagestory.Client.NoObf.ChunkRenderer", "RenderShadow", 1),
    // ChunkRenderer: opaque early-Z pass sort and chunk face bucket culling
    new("Vintagestory.Client.NoObf.ChunkRenderer", "RenderOpaque", 1),
    // FSR mip bias: refresh block atlas texture state after scale or atlas changes.
    new("Vintagestory.Client.NoObf.ChunkRenderer", "OnBeforeRenderOpaque", 1),
    new("Vintagestory.Client.NoObf.ChunkRenderer", "RuntimeAddBlockTextureAtlas", 1),
    // Issue #608: invalidate ShadowFar cache when terrain pools or visibility change
    new("Vintagestory.Client.NoObf.ChunkRenderer", "SwapVisibleBuffers", 0),
    new("Vintagestory.Client.NoObf.ChunkRenderer", "RemoveDataPoolLocations", 1),
    // ClientMain: mouse wheel fix (vanilla fields only)
    new("Vintagestory.Client.NoObf.ClientMain", "OnMouseWheel", 1),
    // Issue #132: cache selection filters and avoid per-frame closure allocations.
    new("Vintagestory.Client.NoObf.SystemMouseInWorldInteractions", "UpdateCurrentSelection", 0),
    // Issue #132: direct entity chunk traversal avoids candidate List/Entity[] allocations.
    new("Vintagestory.Common.GameMain", "RayTraceForSelection", 6,
        new[]
        {
            "Vintagestory.API.MathTools.IWorldIntersectionSupplier",
            "Vintagestory.API.MathTools.Ray",
            "Vintagestory.API.Common.BlockSelection&",
            "Vintagestory.API.Common.EntitySelection&",
            "Vintagestory.API.MathTools.BlockFilter",
            "Vintagestory.API.MathTools.EntityFilter",
        }),
    // Issue #275 & #671: O(1) candidate deduplication and mouse-move drag recipe search batching
    new("Vintagestory.Common.InventoryCraftingGrid", "BeginMouseMoveBatch", 0),
    new("Vintagestory.Common.InventoryCraftingGrid", "EndMouseMoveBatch", 0),
    new("Vintagestory.Common.InventoryCraftingGrid", "FlushAllPendingRecipeSearches", 0),
    new("Vintagestory.Common.InventoryCraftingGrid", "ScheduleOrFindMatchingRecipe", 0),
    new("Vintagestory.Common.InventoryCraftingGrid", "EnqueuePendingRecipeSearch", 0),
    new("Vintagestory.Common.InventoryCraftingGrid", "FlushPendingRecipeSearch", 0),
    new("Vintagestory.Common.InventoryCraftingGrid", "ClearPendingRecipeSearch", 0),
    new("Vintagestory.Common.InventoryCraftingGrid", "ActivateSlot", 3),
    new("Vintagestory.Common.InventoryCraftingGrid", "OnItemSlotModified", 1),
    new("Vintagestory.Common.InventoryCraftingGrid", "TryMoveItemStack", 4),
    new("Vintagestory.Common.InventoryCraftingGrid", "FindMatchingRecipe", 0),
    new("Vintagestory.Common.InventoryCraftingGrid", "ConsumeIngredients", 1),
    // ClientMain: single-pass OpenedGuis scan instead of two LINQ calls (vanilla fields only)
    new("Vintagestory.Client.NoObf.ClientMain", "UpdateFreeMouse", 0),
    // ClientSystemStartup: atlas pipeline per-stage timing instrumentation.
    new("Vintagestory.Client.NoObf.ClientSystemStartup", "FinaliseTextureAtlas", 3),
    new("Vintagestory.Client.NoObf.ClientSystemStartup", "FinaliseTextureAtlas_StageB", 2),
    new("Vintagestory.Client.NoObf.ClientSystemStartup", "FinaliseTextureAtlas_StageC", 3),
    new("Vintagestory.Client.NoObf.ClientSystemStartup", "PopulateBlocks", 3),
    new("Vintagestory.Client.NoObf.ClientSystemStartup", "PopulateItems", 2),
    // ClientMain: frame-budgeted in-world MainThreadTasks, coalesced GameLaunchTasks
    // with lock synchronization, and slowest launch-task Code attribution.
    new("Vintagestory.Client.NoObf.ClientMain", "ExecuteMainThreadTasks", 1),
    new("Vintagestory.Client.NoObf.ClientMain", "requeueTasks", 0),
    new("Vintagestory.Client.NoObf.ClientMain", "EnqueueMainThreadTask", 2),
    new("Vintagestory.Client.NoObf.ClientMain", "EnqueueGameLaunchTask", 2),
    // ClientMain::Start: transplanted together with the rest of the tesselation
    // worker pool below - constructs ChunkTesselatorManager, assigns
    // TerrainChunkTesselator from it (Option B, a real field again), and registers
    // the tesselation worker thread. See
    // docs/implementation-plans/chunk-tesselator-worker-pool-wiring-plan-2026-08-10.md.
    new("Vintagestory.Client.NoObf.ClientMain", "Start", 0),
    new("Vintagestory.Client.NoObf.ClientMain", "MainRenderLoop", 1),
    // SystemRenderPlayerEffects: dynamic light radius (lambda-free rewrite)
    new("Vintagestory.Client.NoObf.SystemRenderPlayerEffects", "onBeforeRender", 1),
    // ClientPlatformWindows: persistent mapped VBO and index uploads. ParameterTypes
    // disambiguates the five updateVAO overloads so the bulk-copy bodies reach the
    // shipped vanilla DLL instead of remaining only in the donor assembly.
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "updateVAO", 6,
        new[] { "System.Single[]", "System.Int32", "System.Int32", "System.Int32", "System.IntPtr", "System.Boolean" }),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "updateVAO", 6,
        new[] { "System.Int32[]", "System.Int32", "System.Int32", "System.Int32", "System.IntPtr", "System.Boolean" }),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "updateVAO", 6,
        new[] { "System.Int16[]", "System.Int32", "System.Int32", "System.Int32", "System.IntPtr", "System.Boolean" }),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "updateVAO", 6,
        new[] { "System.UInt16[]", "System.Int32", "System.Int32", "System.Int32", "System.IntPtr", "System.Boolean" }),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "updateVAO", 6,
        new[] { "System.Byte[]", "System.Int32", "System.Int32", "System.Int32", "System.IntPtr", "System.Boolean" }),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "updateIndices", 5,
        new[] { "System.Int32[]", "System.Int32", "System.Int32", "Vintagestory.Client.NoObf.VAO", "System.Boolean" }),
    // ClientPlatformWindows: frame pacing + background FPS (inline in window_RenderFrame, no lambdas)
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "window_RenderFrame", 1),
    // Release the shared Skia context before GLFW destroys the window.
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "window_Closing", 1),
    // GUI composition profiling: upload paths must ship in the patched game assembly.
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "LoadCairoTexture", 2),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "LoadOrUpdateCairoTexture", 3),
    // FSR and dynamic resolution: allocate the native intermediate, swap cached FBO tiers, and replace the final bilinear blit.
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "SetupDefaultFrameBuffers", 0),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "RebuildFrameBuffers", 0),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "DisposeFrameBuffers", 1),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "BlitPrimaryToDefault", 0),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "DisableOptimumFsr", 1),
    // R4: pass the configured god-rays sample limit to the post-process shader.
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "RenderPostprocessingEffects", 1),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "RenderFinalComposition", 0),
    // Issue #609: skip dropped gPosition attachment on clear, blend, and fbdeb preview.
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "ClearFrameBuffer", 1,
        new[] { "Vintagestory.API.Client.EnumFrameBuffer" }),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "GlToggleBlend", 2,
        new[] { "System.Boolean", "Vintagestory.API.Client.EnumBlendMode" }),
    new("Vintagestory.Client.NoObf.SystemRenderFrameBufferDebug", "OnRenderFrame2DOverlay", 1),
    // Issue #75 Tier 1: GPU indirect draw submission (glMultiDrawElementsIndirect)
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "RenderMesh", 5,
        new[] { "Vintagestory.API.Client.MeshRef", "System.Int32[]", "System.Int32[]", "System.Int32", "System.Boolean" }),
    // Issue #74: item-render profiler summary hook at the final render stage, and
    // the reused-scratch per-slot item render path.
    new("Vintagestory.Client.NoObf.ClientEventManager", "TriggerRenderStage", 2,
        new[] { "Vintagestory.API.Client.EnumRenderStage", "System.Single" }),
    // Issue #74 item-render profiler & #611 lazy inventory mesh lookup on public GetItemStackRenderInfo path.
    new("Vintagestory.Client.NoObf.InventoryItemRenderer", "RenderItemstackToGui", 10,
        new[] { "Vintagestory.API.Common.ItemSlot", "System.Double", "System.Double", "System.Double", "System.Single", "System.Int32", "System.Single", "System.Boolean", "System.Boolean", "System.Boolean" }),
    new("Vintagestory.Client.NoObf.InventoryItemRenderer", "GetItemStackRenderInfo", 4),
    // GuiCompositeMainMenuLeft: Optimum link in main menu (no lambdas)
    new("Vintagestory.Client.GuiCompositeMainMenuLeft", "Compose", 0),
    // The Optimum update links are handled before the vanilla link handling (no lambdas, no closures).
    new("Vintagestory.Client.GuiCompositeMainMenuLeft", "didClickLink", 1),
    // A GUI scale change drops the cached GUI patterns so they are rebuilt at the new scale.
    new("Vintagestory.Client.GuiCompositeMainMenuLeft", "OnGuiScaleChanged", 1),
    // E3: particle spawn distance gate, before the per-particle revive loop
    new("Vintagestory.Client.NoObf.ParticlePoolQuads", "SpawnParticles", 1),
    // Issue #386: vectorize off-thread buffer interpolation and pad velocities
    new("Vintagestory.Client.NoObf.ParticlePoolQuads", "ProcessParticlesFromOffThread", 2,
        new[] { "System.Single", "Vintagestory.API.MathTools.Vec3d" }),
    new("Vintagestory.Client.NoObf.ParticlePoolQuads", "OnNewFrameOffThread", 2,
        new[] { "System.Single", "Vintagestory.API.MathTools.Vec3d" }),
    // Issue #386: reuse pre-allocated spawn properties on the main thread
    new("Vintagestory.Client.NoObf.ParticleManager", "SpawnParticles", 10,
        new[] { "System.Single", "System.Int32", "Vintagestory.API.MathTools.Vec3d", "Vintagestory.API.MathTools.Vec3d", "Vintagestory.API.MathTools.Vec3f", "Vintagestory.API.MathTools.Vec3f", "System.Single", "System.Single", "System.Single", "Vintagestory.API.Common.EnumParticleModel" }),
    // GuiManager: reusable scratch buffers instead of .ToList() snapshots.
    // RequestFocus is NOT here: its other two FindIndex lambdas (unrelated
    // to this fix) stay in the compiled body regardless, so it can't be
    // transplanted without a larger, separate lambda-removal pass, and it
    // only runs on focus-change events, not a hot path.
    new("Vintagestory.Client.NoObf.GuiManager", "OnBlockTexturesLoaded", 0),
    new("Vintagestory.Client.NoObf.GuiManager", "OnLevelFinalize", 0),
    new("Vintagestory.Client.NoObf.GuiManager", "OnOwnPlayerDataReceived", 0),
    // Issue #920: unwind leaked GUI scissor entries per dialog in OnRenderFrameGUI
    new("Vintagestory.Client.NoObf.GuiManager", "OnRenderFrameGUI", 1),
    new("Vintagestory.Client.NoObf.GuiManager", "OnFinalizeFrame", 1),
    new("Vintagestory.Client.NoObf.GuiManager", "OnKeyDown", 1),
    new("Vintagestory.Client.NoObf.GuiManager", "OnKeyUp", 1),
    new("Vintagestory.Client.NoObf.GuiManager", "OnKeyPress", 1),
    // Issue #479: unwrap IAsset in Asset.Equals so two Asset instances with the same AssetLocation compare equal
    new("Vintagestory.Common.Asset", "Equals", 1),
    new("Vintagestory.Client.NoObf.GuiManager", "OnMouseDown", 1),
    new("Vintagestory.Client.NoObf.GuiManager", "OnMouseUp", 1),
    new("Vintagestory.Client.NoObf.GuiManager", "OnMouseMove", 1),
    // Issue #477: await singleplayer server shutdown on window close
    new("Vintagestory.Client.GuiScreenRunningGame", "OnWindowClosed", 0),
    // Refresh mod compatibility state when mods are reloaded
    new("Vintagestory.Client.GuiScreenMods", "OnReloadMods", 0),
    // R3: scale the occlusion-culling engagement threshold by view distance
    new("Vintagestory.Client.NoObf.ChunkCuller", "CullInvisibleChunks", 0),
    // Issue #72: flat-grid BFS visibility walk + its helpers, transplanted alongside
    // CullInvisibleChunks (which calls them when the toggle is on).
    new("Vintagestory.Client.NoObf.ChunkCuller", "bfsPrepareGrid", 0),
    new("Vintagestory.Client.NoObf.ChunkCuller", "bfsResetAndFill", 2),
    new("Vintagestory.Client.NoObf.ChunkCuller", "runFlatBfsVisibility", 2),
    new("Vintagestory.Client.NoObf.ChunkCuller", "traverseRayAndMarkVisible", 4),
    new("Vintagestory.Client.NoObf.ChunkCuller", "countVisibleMarked", 0),
    // Issue #566: nearest-first time-budgeted traversability queue and atomic mask publish.
    new("Vintagestory.Client.NoObf.SystemChunkVisibilityCalc", "OnChunkLoaded", 1),
    new("Vintagestory.Client.NoObf.SystemChunkVisibilityCalc", "OnUpdateLighting", 4),
    new("Vintagestory.Client.NoObf.SystemChunkVisibilityCalc", "OnSeperateThreadGameTick", 1),
    new("Vintagestory.Client.NoObf.SystemChunkVisibilityCalc", "RegenTraversabilityGraph", 1),
    new("Vintagestory.Client.NoObf.SystemChunkVisibilityCalc", "ConnectFacesToMask", 2),
    // AmbientManager: reusable scratch buffers instead of per-frame array/BlockPos allocations.
    // All four run every frame from the UpdateAmbient renderer registration.
    new("Vintagestory.Client.NoObf.AmbientManager", "UpdateAmbient", 1),
    new("Vintagestory.Client.NoObf.AmbientManager", "setWaterColors", 0),
    new("Vintagestory.Client.NoObf.AmbientManager", "UpdateDaylight", 1),
    new("Vintagestory.Client.NoObf.AmbientManager", "updateColorGradingValues", 1),
    // SystemRenderSkyColor: reusable scratch vectors instead of per-frame Vec3f allocations
    new("Vintagestory.Client.NoObf.SystemRenderSkyColor", "OnRenderFrame3D", 1),
    // SystemSoundEngine: audio listener update threshold + periodic refresh
    new("Vintagestory.Client.NoObf.SystemSoundEngine", "OnRenderFrame", 2),
    // Issue #604: share OpenAL buffers across instances, async lazy-decode long SFX, and idle eviction
    new("Vintagestory.Client.NoObf.SystemSoundEngine", "OnGameTick500ms", 1),
    new("Vintagestory.Client.NoObf.SystemSoundEngine", "Dispose", 1),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "CreateAudio", 3),
    new("Vintagestory.Client.ScreenManager", "LoadSoundsSlow", 1),
    new("Vintagestory.Client.AudioOpenAl", "Dispose", 1),
    new("Vintagestory.Client.AudioOpenAl", "initContext", 1),
    new("Vintagestory.Client.LoadedSoundNative", "get_IsPlaying", 0),
    new("Vintagestory.Client.LoadedSoundNative", "get_IsPaused", 0),
    new("Vintagestory.Client.LoadedSoundNative", "get_IsReady", 0),
    new("Vintagestory.Client.LoadedSoundNative", "get_HasStopped", 0),
    new("Vintagestory.Client.LoadedSoundNative", "get_PlaybackPosition", 0),
    new("Vintagestory.Client.LoadedSoundNative", "set_PlaybackPosition", 1),
    new("Vintagestory.Client.LoadedSoundNative", "SetReverb", 1),
    new("Vintagestory.Client.LoadedSoundNative", "DisposeReverb", 0),
    new("Vintagestory.Client.LoadedSoundNative", "SetLowPassfiltering", 1),
    new("Vintagestory.Client.LoadedSoundNative", "DisposeLowPassfilter", 0),
    new("Vintagestory.Client.LoadedSoundNative", "disposeSoundSource", 0),
    new("Vintagestory.Client.LoadedSoundNative", "SetPosition", 3),
    new("Vintagestory.Client.LoadedSoundNative", "SetPosition", 1),
    new("Vintagestory.Client.LoadedSoundNative", "SetPitch", 1),
    new("Vintagestory.Client.LoadedSoundNative", "SetPitchOffset", 1),
    new("Vintagestory.Client.LoadedSoundNative", "SetVolume", 0),
    new("Vintagestory.Client.LoadedSoundNative", "SetVolume", 1),
    new("Vintagestory.Client.LoadedSoundNative", "Start", 0),
    new("Vintagestory.Client.LoadedSoundNative", "Stop", 0),
    new("Vintagestory.Client.LoadedSoundNative", "Pause", 0),
    new("Vintagestory.Client.LoadedSoundNative", "SetLooping", 1),
    // Issue #603: release music PCM after OpenAL buffering, synchronize audio asset cache, pre-size seekable Ogg PCM buffers, and dispose intro music
    new("Vintagestory.Client.NoObf.OggDecoder", "OggToWav", 2),
    new("Vintagestory.Client.NoObf.AudioMetaData", "DoLoad", 0),
    new("Vintagestory.Client.NoObf.AudioMetaData", "Load", 0),
    new("Vintagestory.Client.NoObf.AudioMetaData", "AddOnLoaded", 1),
    new("Vintagestory.Client.NoObf.AudioMetaData", "Unload", 0),
    new("Vintagestory.Client.LoadedSoundNative", ".ctor", 3),
    new("Vintagestory.Client.LoadedSoundNative", ".ctor", 2),
    new("Vintagestory.Client.LoadedSoundNative", "createSoundSource", 0),
    new("Vintagestory.Client.LoadedSoundNative", "Dispose", 0),
    new("Vintagestory.Client.LoadedSoundNative", "Finalize", 0),
    new("Vintagestory.Client.ScreenManager", "CatalogSounds", 1),
    new("Vintagestory.Client.ScreenManager", "LoadMusicTrack", 1),
    new("Vintagestory.Client.ScreenManager", "LoadSound", 1),
    new("Vintagestory.Client.ScreenManager", "PlaySound", 1,
        new[] { "Vintagestory.API.Common.AssetLocation" }),
    new("Vintagestory.Client.ScreenManager", "Render", 1),
    new("Vintagestory.Client.GuiScreenRunningGame", "RenderToPrimary", 1),
    new("Vintagestory.Client.GuiScreenRunningGame", "handOverRenderingToRunningGame", 0),
    new("Vintagestory.Client.NoObf.ClientMain", "PlaySoundAtInternal", 8),
    new("Vintagestory.Client.NoObf.ClientMain", "LoadSound", 1),
    new("Vintagestory.Client.NoObf.ClientSystemStartup", "StartSlowLoadingSoundsWhenReady", 0),
    new("Vintagestory.Client.NoObf.ClientSystemDebugCommands", "OnCmdSoundsummary", 1),
    // Issue #577: scanning chunk blocks is read-only; preserve compressed chunk buffers.
    new("Vintagestory.Client.NoObf.SystemClientTickingBlocks", "OnSeperateThreadGameTick", 1),
    // Issue #833: block changes no longer restart a running ambient and particle block scan
    new("Vintagestory.Client.NoObf.SystemClientTickingBlocks", "OnBlockChanged", 2),
    // RenderAPIBase: skip disposed meshrefs instead of rendering freed GL handles (#8881/#8950/#8982-class crash)
    new("Vintagestory.Client.RenderAPIBase", "RenderMultiTextureMesh", 3),
    // Issue #920: guard PopScissor against empty stack after frame-start scissor reset
    new("Vintagestory.Client.RenderAPIBase", "PopScissor", 0),
    // Issue #605: finalizer GL reclamation queues, GC.SuppressFinalize, and shared-ID aliasing fixes
    new("Vintagestory.Client.NoObf.VAO", "Dispose", 0),
    new("Vintagestory.Client.NoObf.VAO", "Finalize", 0),
    new("Vintagestory.Client.RenderAPIBase", "LoadTexture", 5),
    new("Vintagestory.Client.NoObf.ClientMain", "GetOrLoadCachedTexture", 2),
    new("Vintagestory.Client.NoObf.ClientMain", "GetOrLoadCachedTexture", 3),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "AllocateEmptySSBOMesh", 12),
    new("Vintagestory.Client.NoObf.ClientPlatformWindows", "WindowExit", 2),
    // Issue #480: bounds-check atlasNumber in TextureAtlasManager.RegenMipMaps
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "RegenMipMaps", 1),
    // Chunk tesselator worker pool: .ctor constructs the tesselators and the upload space
    // signal (Option B - TerrainChunkTesselator stays a real field, assigned
    // from ClientMain::Start above), OnBlockTexturesLoaded/OnSeperateThreadGameTick/
    // TesselateChunk are the pool's three other vanilla-reader sites, and OnBeforeFrame
    // (C1: skip RecalcPriority+Sort when the player hasn't moved) signals uploadSpaceSignal,
    // now safe because the constructor that assigns it is transplanted here too.
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", ".ctor", 1),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "OptimumEnsureVisibilityRenderer", 0),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "OptimumUnregisterVisibilityRenderer", 0),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "OptimumCaptureVisibilitySample", 2),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "OptimumIsValidVisibilityBounds", 1),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "OptimumLogVisibilityFailure", 1),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "OnOptimumAfterFrustum", 1),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "OptimumRecordVisibilityFrame", 2),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "OptimumFlushPendingVisibilityFrame", 1),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "OnOptimumLeaveWorld", 0),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "OnBlockTexturesLoaded", 0),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "OnBeforeFrame", 1),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "OnSeperateThreadGameTick", 1),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "TesselateChunk", 6),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "ContainsRetryTesselationException", 1),
    new("Vintagestory.Client.NoObf.ChunkTesselatorManager", "Dispose", 1),
    new("Vintagestory.Client.NoObf.ClientMain", "DestroyGameSession", 2),
    new("Vintagestory.Client.NoObf.ClientMain", "SetChunkColumnVisible", 3),
    new("Vintagestory.Client.NoObf.ClientChunk", "SetVisibility", 1),
    new("Vintagestory.Client.NoObf.ClientSystemStartup", "HandleWorldMetaData", 1),
    // Issue #482: pass SelectiveElements and QuantityElements in CreateMesh
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "PrepareToLoadShapes", 0),
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "CreateMesh", 4),
    // Issue #467: restore multi-threaded TargetSet partitioning in LoadBlockShapes
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "LoadBlockShapes", 1),
    // Issue #611: lazy inventory block and item tessellation/upload
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "TesselateBlocksAndItems", 0),
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "TesselateBlocksForInventory_ASync", 1),
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "TesselateItems_Pre", 1),
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "TesselateItems", 3),
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "GetDefaultBlockMeshRef", 1),
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "GetDefaultItemMeshRef", 1),
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "GetDefaultBlockMesh", 1),
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "TesselateBlock", 2),
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "GetCachedShape", 1),
    // Issue #651: shape-pinning LoadDone, cleanup Dispose, initial prefetch on asset/client join,
    // and skipping duplicate GuiDialogInventory re-filter
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "LoadDone", 0),
    new("Vintagestory.Client.NoObf.ShapeTesselatorManager", "Dispose", 0),
    new("Vintagestory.Client.NoObf.ClientSystemStartup", "WaitForBlockTesselation", 0),
    new("Vintagestory.Client.NoObf.ClientSystemStartup", "OnAllAssetsLoadedAndClientJoined", 0),
    new("Vintagestory.Client.NoObf.GuiDialogInventory", "update", 0),
    new("Vintagestory.Client.NoObf.GuiDialogInventory", "OnTabClicked", 2),
    // Texture atlas overflow recovery, decode worker scaling, and multi-worker synchronization.
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "RuntimeCreateNewAtlas", 1),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "PopulateTextureAtlassesFromTextures", 0),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "get_Count", 0),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "get_Item", 1,
        new[] { "Vintagestory.API.Common.AssetLocationAndSource" }),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "get_Item", 1,
        new[] { "Vintagestory.API.Common.AssetLocation" }),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "GetOrAddTextureLocation", 1),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "ContainsKey", 1),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "GetOrInsertTexture", 5,
        new[] { "Vintagestory.API.Common.AssetLocationAndSource", "System.Int32&", "Vintagestory.API.Client.TextureAtlasPosition&", "Vintagestory.API.Client.CreateTextureDelegate", "System.Single" }),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "InsertTextureCached", 5,
        new[] { "Vintagestory.API.Common.AssetLocation", "Vintagestory.API.Common.IBitmap", "System.Int32&", "Vintagestory.API.Client.TextureAtlasPosition&", "System.Single" }),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "RuntimeUploadTextureToPos", 3),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "runtimeUpdateTexture", 3),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "InsertTexture", 3,
        new[] { "Vintagestory.API.Common.BitmapRef", "Vintagestory.API.Common.AssetLocationAndSource", "System.Int32&" }),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "AllocateTextureSpace", 5),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "FreeTextureSpace", 1,
        new[] { "System.Int32" }),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "FreeTextureSpace", 1,
        new[] { "Vintagestory.API.Common.AssetLocationAndSource" }),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "GetRandomColor", 1),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "GetRandomColor", 2,
        new[] { "System.Int32", "System.Int32" }),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "GetRandomColor", 2,
        new[] { "Vintagestory.API.Client.TextureAtlasPosition", "System.Int32" }),
    new("Vintagestory.Client.NoObf.TextureAtlasManager", "GetAverageColor", 1),
    new("Vintagestory.Client.NoObf.BlockTextureAtlasManager", "RuntimeCreateNewAtlas", 1),
    new("Vintagestory.Client.NoObf.BlendedTextureManager", "get_CacheCount", 0),
    new("Vintagestory.Client.NoObf.BlendedTextureManager", "IsBlendedTexture", 1),
    new("Vintagestory.Client.NoObf.BlendedTextureManager", "TryGetCached", 2),
    new("Vintagestory.Client.NoObf.BlendedTextureManager", "ClearCache", 0),
    new("Vintagestory.Client.NoObf.BlendedTextureManager", "GetOrCreateBlendedTexture", 6),
    new("Vintagestory.Client.NoObf.BlendedTextureManager", "CollectActiveOverlayBlends", 3),
    new("Vintagestory.Client.NoObf.BlendedTextureManager", "ScheduleChunkRefresh", 0),
    new("Vintagestory.Client.NoObf.BlendedTextureManager", "RefreshAllChunks", 0),
    new("Vintagestory.Client.NoObf.TerrainIlluminator", "SunRelightChunk", 2,
        new[] { "Vintagestory.Client.NoObf.ClientChunk", "Vintagestory.Common.Database.ChunkPos" }),
    new("Vintagestory.Client.NoObf.TerrainIlluminator", "GetChunk", 3),
    new("Vintagestory.Client.NoObf.UnloadableShape", "Unload", 0),
    new("Vintagestory.Client.NoObf.UnloadableShape", "Load", 2),
    new("Vintagestory.Client.NoObf.UnloadableShape", "ResolveTextures", 1),
    new("Vintagestory.Client.NoObf.ShapeTesselator", "TesselateShape", 10,
        new[] { "System.String", "Vintagestory.API.Common.AssetLocation", "Vintagestory.API.Common.CompositeShape", "Vintagestory.API.Client.MeshData&", "Vintagestory.API.Client.ITexPositionSource", "System.Int32", "System.Byte", "System.Byte", "System.Nullable`1<System.Int32>", "System.String[]" }),
    new("Vintagestory.Client.NoObf.CrossTesselator", "DrawCross", 2),
    new("Vintagestory.Client.NoObf.SystemRenderInsideBlock", "OnRenderFrame3D", 1),
    new("Vintagestory.Client.NoObf.SystemRenderTerrain", "RedrawAllBlocks", 0),
    new("Vintagestory.Client.NoObf.JsonTesselator", "Tesselate", 1),
    new("Vintagestory.Client.NoObf.JsonTesselator", "doMesh", 3),
    new("Vintagestory.Common.BlockChunkDataLayer", "getBlockOne", 1),
    new("Vintagestory.Common.BlockChunkDataLayer", "getBlockTwo", 1),
    new("Vintagestory.Common.BlockChunkDataLayer", "getBlockThree", 1),
    new("Vintagestory.Common.BlockChunkDataLayer", "getBlockFour", 1),
    new("Vintagestory.Common.BlockChunkDataLayer", "getBlockFive", 1),
    new("Vintagestory.Common.BlockChunkDataLayer", "getBlockGeneralCase", 1),
    new("Vintagestory.Common.BlockChunkDataLayer", "Dispose", 0),
    // Pooled breadth-first search instead of a Queue, a HashSet and a Vec3i per visited cell.
    new("Vintagestory.Common.BlockAccessorBase", "GetDistanceToRainFall", 3),
    new("Vintagestory.Client.NoObf.ClientChunkData", "BuildFastBlockAccessArray", 1),
    new("Vintagestory.Client.NoObf.ClientWorldMap", "LoadOrCreateLerpedClimateMapOffthread", 2),
    // Issue #833: register the relaxed block accessor's non-allocating light read with the bridge
    new("Vintagestory.Client.NoObf.ClientWorldMap", ".ctor", 1),
    // Step 8's collateral: the complete non-ctor, non-ChunkTesselatorManager reader
    // set of the 3 dirtyChunks*Lock fields retyped above (fieldsToRetype) - verified
    // by an IL scan of the real vanilla module (no other reader exists). Left
    // untransplanted, these would keep using Monitor.Enter/Exit on a field that
    // OnSeperateThreadGameTick now locks with Lock.EnterScope() - two locking
    // primitives on the same field object provide no mutual exclusion against
    // each other, silently (see RetypedFieldReaderVerifier's doc comment).
    new("Vintagestory.Client.NoObf.ClientWorldMap", "SetChunkDirty", 4),
    new("Vintagestory.Client.NoObf.ClientWorldMap", "MarkChunkDirty", 8),
    new("Vintagestory.Client.NoObf.SystemRenderTerrain", "OnPlayerLeaveChunk", 2),
    // C3+C5: reused chunk-origin vector and pool-location lists per chunk upload
    new("Vintagestory.Client.NoObf.ChunkRenderer", "AddTesselatedChunk", 2),
    new("Vintagestory.Client.NoObf.TesselatedChunk", "AddCenterToPools", 5),
    new("Vintagestory.Client.NoObf.TesselatedChunk", "AddEdgeToPools", 5),
    new("Vintagestory.Client.NoObf.TesselatedChunk", "MergeIfEqual", 1),
    new("Vintagestory.Client.NoObf.TesselatedChunk", "CompareTo", 1),
    // Chisel LOD: route microblock meshes into separate LOD pools and propagate distance flags
    new("Vintagestory.Client.NoObf.ChunkTesselator", "UpdateForAtlasses", 1),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "NowProcessChunk", 5),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "populateTesselatedChunkPart", 2),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "BuildBlockPolygons", 3),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "BuildBlockPolygons_EdgeOnly", 3),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "BuildDecorPolygons", 5),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "TesselateBlock", 6),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "GetMeshPoolForPass", 3),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "OnSmoothShadowsChanged", 1),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "Start", 0),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "RuntimeCreateNewBlockTextureAtlas", 1),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "ReloadTextures", 0),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "OnReloadShapes", 0),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "BeginProcessChunk", 5),
    new("Vintagestory.Client.NoObf.ChunkTesselator", "BuildExtendedChunkData", 6),
    new("Vintagestory.Client.NoObf.SurfaceLayerTesselator", "Tesselate", 1),
    new("Vintagestory.Client.NoObf.BleedingJsonTesselator", "Tesselate", 1),
    new("Vintagestory.Client.NoObf.BleedingJsonTesselator", "DoMeshWithBleeding", 3),
    new("Vintagestory.Client.NoObf.TesselatedChunkPart", "AddToPools", 6),
    new("Vintagestory.Client.NoObf.TesselatedChunkPart", "AddModelAndStoreLocation", 8),
    // Eco Machina anchors its tapered-tree transpiler on this method's local slots.
    new("Vintagestory.Client.NoObf.ChunkTesselator", "CalculateVisibleFaces", 4),
    // Greedy mesh V0.1: stamps #define GREEDYMESH 0/1 into every shader's
    // prefix code from OptimumConfig.GreedyMeshEnabled (same mechanism as
    // vanilla's USESSBO stamp in this same method), so the chunkopaque
    // tile-decode compiles out entirely when the feature is off. Also sets
    // OptimumConfig.GreedyMeshShadersCompiledOn so the emitter never emits
    // sentinel bits a live shader can't decode.
    new("Vintagestory.Client.NoObf.ShaderRegistry", "RegisterShaderProgram", 2,
        new[] { "System.String", "Vintagestory.Client.NoObf.ShaderProgram" }),
    new("Vintagestory.Client.NoObf.ShaderRegistry", "registerDefaultShaderCodePrefixes", 2),
    new("Vintagestory.Client.NoObf.ShaderRegistry", "registerDefaultShaderProgramsPre", 0),
    new("Vintagestory.Client.NoObf.ShaderRegistry", "loadRegisteredShaderPrograms", 0),
    // OIT: skip disposed shaders and restore render state after a failed OIT frame.
    new("Vintagestory.Client.NoObf.SystemRenderOITLayers/BeforeOIT", "OnRenderFrame", 2),
    new("Vintagestory.Client.NoObf.SystemRenderOITLayers/BeforeOIT", "freeResources", 0),
    new("Vintagestory.Client.NoObf.SystemRenderOITLayers/BeforeOIT", "Dispose", 0),
    new("Vintagestory.Client.NoObf.SystemRenderOITLayers/BeforeOIT", "rebuild", 0),
    new("Vintagestory.Client.NoObf.SystemRenderOITLayers/AfterOIT", "OnRenderFrame", 2),
    // datapath.cfg support: entry shims (ClientLinux/ClientWindows/ClientMac) all
    // funnel into this Main, so the arg injection lives here (lambda-free)
    new("Vintagestory.Client.ClientProgram", "Main", 1),
    new("Vintagestory.Client.ClientProgram", "Start", 2),
    // Guard against re-entrant AssemblyResolve calls while AssemblyResolver..cctor
    // initializes GamePaths and triggers the VintagestoryAPI module initializer.
    new("Vintagestory.Common.AssemblyResolver", "AssemblyResolve", 2),
    // Mod-crash containment: a mod exception in GetHeldItemInfo during the
    // background search-cache build otherwise kills the client (SmithingPlus
    // shutdown race, unhandled on the TyronThreadPool thread).
    new("Vintagestory.Common.CreativeTab", "CreateSearchCache", 1),
    new("Vintagestory.Common.EventManager", "TriggerOnGetClimate", 4),
    new("Vintagestory.Common.EventManager", "TriggerOnGetWindSpeed", 2),
    new("Vintagestory.Common.EventManager", "TriggerGameTick", 2),
    new("Vintagestory.Common.EventManager", "TriggerGameTickDebug", 2),
    new("Vintagestory.Common.Compression", "CompressAndCombine", 3),
    new("Vintagestory.Common.Compression", "DecompressCombined", 4),
    new("Vintagestory.Common.Compression", "DecompressToInts", 2),
    // ChunkIlluminator: packed relative keys, pooled LightSourcesAtBlock, and reusable BFS/sun stacks
    new("Vintagestory.Common.ChunkIlluminator", "InitForWorld", 5),
    new("Vintagestory.Common.ChunkIlluminator", "SunlightFlood", 4),
    new("Vintagestory.Common.ChunkIlluminator", "SunLightFloodNeighbourChunks", 5),
    new("Vintagestory.Common.ChunkIlluminator", "UpdateLightAt", 5),
    new("Vintagestory.Common.ChunkIlluminator", "SpreadDarkness", 5),
    new("Vintagestory.Common.ChunkIlluminator", "CollectLightValuesForLightSource", 7),
    new("Vintagestory.Common.LoadBalancer", "CreateDedicatedWorkerThread", 3),
    // Issue #481: guard dot-prefixed folders, empty modinfo.json, and sided mod loading
    new("Vintagestory.Common.ModLoader", "CollectMods", 0),
    new("Vintagestory.Common.ModLoader", "instantiateMods", 1),
    new("Vintagestory.Common.ModLoader", "RunModPhase", 1),
    new("Vintagestory.Common.ModContainer", "LoadModInfo", 2),
    // Issue #469: deduplicate consecutive JToken.Parse calls via DeepClone fast path
    new("Vintagestory.Common.BlockTypeNet", "ReadBlockTypePacket", 3),
    new("Vintagestory.Common.ItemTypeNet", "ReadItemTypePacket", 3),
    // Issue #640: reuse common NatFloat and Packet_NatFloat instances during asset serialization
    new("Vintagestory.Common.CollectibleNet", "ToPacket", 1,
        new[] { "Vintagestory.API.MathTools.NatFloat" }),
    new("Vintagestory.Common.CollectibleNet", "FromPacket", 1,
        new[] { "Packet_NatFloat" }),
    // Issue #635: skip JSON LineInfo retention when Aggressive RAM mode is on and DeveloperMode is off
    new("Vintagestory.Client.NoObf.ClientSettings", "set_OptimizeRamMode", 1),
    new("Vintagestory.Client.NoObf.ClientSettings", "set_DeveloperMode", 1),
    // Issue #833: settings getters read every frame lowered a camelCase key; shader Use() boxed its UBO enumerator
    new("Vintagestory.Client.NoObf.ClientSettings", "get_ViewDistance", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_LodBias", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_SSAOQuality", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_ShadowMapQuality", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_GodRayQuality", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_VsyncMode", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_AmbientBloomLevel", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_GammaLevel", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_ExtraGammaLevel", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_BrightnessLevel", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_RenderMetaBlocks", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_SelectedBlockOutline", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_FieldOfView", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_GUIScale", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_ExtendedDebugInfo", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_AutoChat", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_AutoChatOpenSelected", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_MaxFPS", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_ChunkVerticesUploadRateLimiter", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_DynamicColorGrading", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_SepiaLevel", 0),
    new("Vintagestory.Client.NoObf.ClientSettings", "get_ExtraContrastLevel", 0),
    new("Vintagestory.Client.NoObf.ShaderProgramBase", "Use", 0),
    new("Vintagestory.Client.NoObf.ShaderProgramBase", "BindTexture2D", 3),
    new("Vintagestory.Client.NoObf.ShaderProgramBase", "BindTextureCube", 3),
    // Issue #833: PreparedStandardShader fills one light vector instead of allocating one per call
    new("Vintagestory.Client.NoObf.RenderAPIGame", "PreparedStandardShader", 4),
    new("Vintagestory.Common.EntityTypeNet", "FromPacket", 2),
    // Issue #529: fallback to command name on missing description to prevent mod initialization crashes
    new("Vintagestory.Common.ChatCommandImpl", "ValidateRecursive", 0),
    // SvgLoader: ship the eligible GPU SVG recorder routes and reload SVG asset
    // data when a mod holds a stale IAsset ref after texture unload.
    new("Vintagestory.Client.NoObf.SvgLoader", "DrawSvg", 7),
    new("Vintagestory.Client.NoObf.SvgLoader", "DrawSvg", 8),
    new("Vintagestory.Client.NoObf.SvgLoader", "LoadSvg", 6),
    new("Vintagestory.Client.NoObf.SvgLoader", "rasterizeSvg", 6),
    new("Vintagestory.Client.NoObf.SvgLoader", "DrawSvg", 7),
    new("Vintagestory.Client.NoObf.SvgLoader", "DrawSvg", 8),
    new("Vintagestory.Client.NoObf.SvgLoader", "LoadSvg", 6),

    // --- Server-side worldgen scheduler + chunk read pool ---
    // See docs/implementation-plans/server-worldgen-chunk-pool-cecil-wiring-plan-2026-08-11.md
    // for the full IL-level audit behind every target below (nested-type-set
    // diffs, exact param counts, why the skipped methods are skipped).
    new("Vintagestory.Server.ChunkColumnLoadRequest", ".ctor", 6),
    new("Vintagestory.Server.ChunkServerThread", ".ctor", 3),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "GetUpdateInterval", 0),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "OnBeginGameReady", 1),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "OnSeparateThreadTick", 0),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "tryLoadOrGenerateChunkColumnsInQueue", 0),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "loadOrGenerateChunkColumn_OnChunkThread", 2),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "loadChunkAreaBlocking", 6),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "GenerateChunkColumns_OnSeparateThread", 2),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "runGenerators", 2),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "GetOrCreateMapChunk", 2),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "TryLoadChunkColumn", 1),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "InitWorldgenAndSpawnChunks", 0),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "CreateAdditionalWorldGenThread", 3),
    new("Vintagestory.Server.ServerSystemSupplyChunks", "GeneratorThreadLoop", 2),
    // OptimumGeneratorThreadEntry is dead code (CreateAdditionalWorldGenThread
    // uses its own inline lambda instead) - deliberately not a target.
    new("Vintagestory.Server.ServerSystemLoadAndSaveGame", "OnBeginConfiguration", 0),
    new("Vintagestory.Server.ServerSystemLoadAndSaveGame", "SaveAllDirtyMapRegions", 1),
    new("Vintagestory.Server.ServerSystemLoadAndSaveGame", "SaveAllDirtyMapChunks", 1),
    new("Vintagestory.Server.ServerSystemLoadAndSaveGame", "SaveAllDirtyLoadedChunks", 2),
    new("Vintagestory.Server.ServerSystemLoadAndSaveGame", "SaveAllDirtyGeneratingChunks", 1),
    // OnSeperateThreadShutDown is deliberately not a target: its pre-existing
    // body references the class's shared <>c (SaveGameWorld's cached delegate).
    // DisposeOptimumChunkReadPool is injected and called by an IL hook immediately
    // before the vanilla GameDatabase.Dispose call instead.
    new("Vintagestory.Server.ServerSystemSendChunks", "sendAndEnqueueChunks", 1),
    new("Vintagestory.Server.ServerSystemSendChunks", "OnServerTick", 1),
    new("Vintagestory.Server.ServerSystemBlockSimulation", "GetUpdateInterval", 0),
    new("Vintagestory.Server.ServerSystemBlockSimulation", "OnSeparateThreadTick", 0),
    new("Vintagestory.Server.ServerSystemBlockSimulation", "SendDirtyBlockEntities", 0),
    new("Vintagestory.Server.ServerSystemBlockSimulation", "BlockEntityToPacket", 2),
    new("Vintagestory.Server.ServerSystemUnloadChunks", "UnloadGeneratingChunkColumns", 1),
    new("Vintagestory.Server.ServerSystemUnloadChunks", "FindUnloadableChunkColumnCandidates", 0),
    new("Vintagestory.Server.ServerSystemUnloadChunks", "SendOutOfRangeChunkUnloads", 1),
    new("Vintagestory.Server.PhysicsManager", "ServerTick", 1),
    new("Vintagestory.Server.PhysicsManager", "BuildClientList", 1),
    new("Vintagestory.Server.PhysicsManager", "BuildPositionPacket", 4),
    new("Vintagestory.Server.PhysicsManager", "SendPositionsAndAnimations", 4),
    new("Vintagestory.Server.BlockAccessorWorldGen", "AddEntity", 1),
    new("Vintagestory.Server.ServerSystemCompressChunks", "FindFreeableMemory", 0),
    new("Vintagestory.Server.ServerSystemNotifyPing", "PingTimerTick", 0),
    new("Vintagestory.Server.ServerSystemInventory", "SendDirtySlots", 1),
    new("Vintagestory.Server.ServerSystemRelight", "ProcessLightingTask", 2),
    new("Vintagestory.Server.ServerMain", "get_AllOnlinePlayers", 0),
    new("Vintagestory.Server.ServerMain", "get_AllPlayers", 0),
    // Two BroadcastArbitraryPacket overloads share a name and param count -
    // ParameterTypes disambiguates which one each target binds to.
    new("Vintagestory.Server.ServerMain", "BroadcastArbitraryPacket", 2,
        new[] { "System.Byte[]", "Vintagestory.API.Server.IServerPlayer[]" }),
    new("Vintagestory.Server.ServerMain", "BroadcastArbitraryPacket", 2,
        new[] { "Packet_Server", "Vintagestory.API.Server.IServerPlayer[]" }),
    new("Vintagestory.Server.ServerMain", "BroadcastArbitraryUdpPacket", 2),
    new("Vintagestory.Server.ServerPackets", "GetBulkEntityAttributesPacket", 2),
    new("Vintagestory.Server.ServerPackets", "GetBulkEntityDebugAttributesPacket", 1),
    new("Vintagestory.Server.ServerPackets", "getBlockEntityData", 3),
    new("Vintagestory.Server.ServerPackets", "GetEntityDespawnPacket", 1),
    new("Vintagestory.Server.ServerEventManager", "TriggerGameWorldBeingSaved", 0),
    new("Vintagestory.Server.PlayerDataManager", "OnCheckRequireSave", 1),
    new("Vintagestory.Server.PlayerDataManager", "Load", 0),
    new("Vintagestory.Server.PlayerDataManager", "BanPlayer", 5),
    new("Vintagestory.Server.PlayerDataManager", "UnbanPlayer", 3),
    new("Vintagestory.Server.PlayerDataManager", "UnWhitelistPlayer", 2),
    new("Vintagestory.Server.PlayerDataManager", "WhitelistPlayer", 5),
    new("Vintagestory.Server.PlayerDataManager", "GetPlayerBan", 2),
    new("Vintagestory.Server.PlayerDataManager", "GetPlayerWhitelist", 2),
    new("Vintagestory.Server.PlayerDataManager", "GetPlayerEntry", 3),
    // Issue #466 & #637: cache compressed BoxedPacket_ServerAssets payload and release uncompressed source
    new("Vintagestory.Server.Network.TcpNetConnection", "PreparePacketForSending", 3),
    new("Vintagestory.Common.DummyNetConnection", "PreparePacketForSending", 3),
    new("Vintagestory.Server.ServerMain", "SendServerAssets", 1),
    new("Vintagestory.Server.ServerMain", "StartBuildServerAssetsPacket", 0),
    new("Vintagestory.Server.ServerMain", "WaitOnBuildServerAssetsPacket", 0),
    new("Vintagestory.Server.ServerMain", "BuildServerAssetsPacket", 0),
    new("Vintagestory.Server.ServerMain", "Dispose", 0),
    new("Vintagestory.Server.ServerMain", "SendBlockEntity", 2),
    new("Vintagestory.Server.ServerMain", "SendPacketFast", 2),
    new("Vintagestory.Server.ServerMain", "SendPacket", 2,
        new[] { "Vintagestory.API.Server.IServerPlayer", "Packet_Server" }),
    new("Vintagestory.Server.ServerMain", "Serialize_", 1),
    new("Vintagestory.Server.ServerSystemBlockSimulation", "SendBlockEntitiesPacket", 3),
    new("Vintagestory.Server.ServerChunk", "ToBytes", 0),
    new("Vintagestory.Server.ServerChunk", "ToBytes", 1),
    new("Vintagestory.Server.ServerChunk", "ToPacket", 4),
    new("Vintagestory.Server.ServerChunk", "GetEntitiesPackets", 0),
    new("Vintagestory.Server.ServerChunk", "GetBlockEntitiesPackets", 0),
    new("Vintagestory.Server.ServerChunk", "AfterDeserialization", 1),
    new("Vintagestory.Server.ServerChunk", "FastSerializeBlockEntities", 4),
    new("Vintagestory.Common.DummyNetConnection", "SendServerPacketDirectly", 1),
    new("Packet_BlockEntitySerializer", "Deserialize", 2),
    new("Packet_BlockEntitySerializer", "Serialize", 2),
    new("Packet_BlockEntitySerializer", "GetSize", 1),
    new("Vintagestory.Client.NoObf.ClientChunk", "PreLoadBlockEntitiesFromPacket", 3),
    new("Vintagestory.Client.NoObf.ClientChunk", "AddOrUpdateBlockEntityFromPacket", 2),
    new("Vintagestory.Client.NoObf.ClientSystemEntities", "createBlockEntityFromPacket", 2),
    new("Vintagestory.Client.NoObf.ClientSystemEntities", "UpdateBlockEntityData", 4),
    // Issue #648: optimize /db prune and /db backuppartial SQLite queries and chunk header scanning
    new("Vintagestory.Server.ServerSystemSupplyChunkCommands", "prune", 5),
    new("Vintagestory.Common.Database.SQLiteDbConnectionv2", "BackupPartial", 4),
    new("Vintagestory.Common.Database.SQLiteDbConnectionv2", "DeleteChunks", 2),
    new("Vintagestory.Common.Database.SQLiteDbConnectionv2", "SetMapRegions", 1),
    new("Vintagestory.Server.ServerMapChunk", "ToBytes", 0),
    new("Vintagestory.Server.ServerMapRegion", "ToBytes", 0),
    // Issue #649: reduce per-packet buffer churn in TCP/UDP networking and per-file allocations in OggDecoder/LoadSoundsInitial
    new("Vintagestory.Common.TCPNetworkConnection", "OnBytesReceived", 1),
    new("Vintagestory.Common.TCPNetworkConnection", "Receive", 3),
    new("Vintagestory.Server.Network.TcpNetConnection", "ReceiveData", 0),
    new("Vintagestory.Server.Network.TcpNetConnection", "Send", 2),
    new("Vintagestory.Server.Network.TcpNetConnection", "HiPerformanceSend", 3),
    new("Vintagestory.Server.Network.UdpNetServer", "ReadMessage", 0),
    new("Vintagestory.Server.Network.UdpNetServer", "SendToClient", 2),
    new("Vintagestory.Client.ScreenManager", "LoadSoundsInitial", 0),
};

int total = ILPatcher.PatchWithInjection(
    vanillaPath, compiledPath, outputPath,
    typesToInject, membersToInject, targets,
    // IL hooks: insert call AFTER EndIf in ComposerHeader to add the Extra tab button
    new List<HookTarget>
    {
        new(
            "Vintagestory.Client.NoObf.GuiCompositeSettings",
            "ComposerHeader",
            2,
            "_AddOptimumTab",
            "EndIf",
            TargetDeclaringType: "Vintagestory.API.Client.GuiComposer",
            TargetParameterTypes: [],
            TargetReturnType: "Vintagestory.API.Client.GuiComposer",
            TargetHasThis: true,
            TargetExplicitThis: false,
            TargetCallingConvention: MethodCallingConvention.Default,
            TargetGenericArity: 0),
        // The shutdown method cannot be transplanted because its pre-existing
        // body references the shared <>c nested type. Clear and dispose the
        // read-only SQLite pool immediately before the vanilla database closes.
        new(
            "Vintagestory.Server.ServerSystemLoadAndSaveGame",
            "OnSeperateThreadShutDown",
            0,
            "DisposeOptimumChunkReadPool",
            "Dispose",
            TargetDeclaringType: "Vintagestory.Common.GameDatabase",
            TargetParameterTypes: [],
            TargetReturnType: "System.Void",
            TargetHasThis: true,
            TargetExplicitThis: false,
            TargetCallingConvention: MethodCallingConvention.Default,
            TargetGenericArity: 0,
            InsertBeforeTarget: true),
    },
    fieldsToRetype: fieldsToRetype,
    verifyStaticFieldInitializers: true,
    allowedStaticFieldInitializers: LibStaticInitializerAllowList.Names);

        Console.WriteLine($"\nDone.");
        return total > 0 ? 0 : 1;
    }
}
