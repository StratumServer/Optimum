using System;
using System.Collections.Generic;
using System.IO;

namespace Optimum.Patcher;

public static class ModPatcher
{
    public static bool Patch(
        string modName,
        string vanillaPath,
        string compiledPath,
        string outputPath)
    {
        var manifest = modName.ToLowerInvariant() switch
        {
            "vsessentials" => EssentialsManifest(),
            "vssurvivalmod" => SurvivalManifest(),
            "vscreativemod" => CreativeManifest(),
            _ => throw new ArgumentException($"Unknown mod patch manifest: {modName}", nameof(modName)),
        };

        var validationErrors = new List<string>();
        int total = ILPatcher.PatchWithInjection(
            vanillaPath,
            compiledPath,
            outputPath,
            manifest.Types,
            manifest.Members,
            manifest.Methods,
            interfacesToInject: manifest.Interfaces,
            requireAllTargets: true,
            validationErrors: validationErrors,
            verifyStaticFieldInitializers: true);

        if (total < 0)
        {
            throw new InvalidOperationException(FormatValidationFailure(modName, validationErrors));
        }

        if (total == 0)
        {
            throw new InvalidOperationException($"{modName} patch produced no changes.");
        }
        return true;
    }

    internal const int MaxReportedValidationErrors = 20;

    internal static string FormatValidationFailure(string modName, IReadOnlyList<string> validationErrors)
    {
        var message = new System.Text.StringBuilder(
            $"{modName} patch failed output validation. The patcher rejected the generated assembly.");
        int shown = Math.Min(validationErrors.Count, MaxReportedValidationErrors);
        for (int i = 0; i < shown; i++)
        {
            message.Append("\n  ").Append(validationErrors[i]);
        }
        if (validationErrors.Count > shown)
        {
            message.Append($"\n  (+{validationErrors.Count - shown} more)");
        }
        return message.ToString();
    }

    private static Manifest EssentialsManifest()
    {
        return new Manifest(
            Types:
            [
                "Vintagestory.GameContent.OptimumStatusModSystem",
                "Vintagestory.Essentials.OptimumColumnProbeResult",
                "Vintagestory.GameContent.SelectionBoxRayBounds",
                "Vintagestory.ServerMods.OptimumGenTerraTempData",
                "Vintagestory.ServerMods.OptimumGenTerraWorkspace",
                "Vintagestory.ServerMods.OptimumRockStrataWorkspace",
                "Vintagestory.ServerMods.OptimumBlockLayerWorkspace",
            ],
            Members: new()
            {
                ["Vintagestory.GameContent.EntityBehaviorCollectEntities"] =
                [
                    "partitionUtil",
                ],
                ["Vintagestory.Essentials.AStar"] =
                [
                    "scratchNode",
                    "columnProbeCache",
                    "ResolveColumnProbe",
                    "GetColumnProbeKey",
                ],
                ["Vintagestory.GameContent.EntityShapeRenderer"] =
                [
                    "optimumShaderCompatibleByType",
                    "optimumShaderStateCompatible",
                    "optimumActiveLightBatchId",
                    "optimumBaseLightBatchId",
                    "optimumBaseLightX",
                    "optimumBaseLightY",
                    "optimumBaseLightZ",
                    "optimumBaseLightChunk",
                    "optimumBaseLightRed",
                    "optimumBaseLightGreen",
                    "optimumBaseLightBlue",
                    "optimumBaseLightSun",
                    "optimumUpperLightBatchId",
                    "optimumUpperLightX",
                    "optimumUpperLightY",
                    "optimumUpperLightZ",
                    "optimumUpperLightChunk",
                    "optimumUpperLightRed",
                    "optimumUpperLightGreen",
                    "optimumUpperLightBlue",
                    "optimumUpperLightSun",
                    "OptimumLightSampleCount",
                    "OptimumShaderStateCompatible",
                    "IsOptimumShaderStateCompatible",
                    "GetOptimumLightSampleCoordinates",
                    "SetOptimumLightSample",
                    "ActivateOptimumLightBatch",
                    "ClearOptimumLightSamples",
                    "TryUseOptimumLightSamples",
                ],
                ["Vintagestory.GameContent.EntityItemRenderer"] =
                [
                    "optimumLightRgbs",
                ],
                ["Vintagestory.GameContent.ModSystemRenderFallingBlocksFast"] =
                [
                    "optimumLightRgbs",
                ],
                ["Vintagestory.GameContent.ClothSystem"] =
                [
                    "optimumLightRgbs",
                    "optimumLightPos",
                    "optimumRopeScale",
                ],
                ["Vintagestory.GameContent.WeatherSimulationParticles"] =
                [
                    "optimumLastHeightmapCenterX",
                    "optimumLastHeightmapCenterZ",
                    "optimumHeightmapCenterValid",
                    "optimumHeightmapGeneration",
                    "optimumCachedHeightmapGeneration",
                    "OnBlockChanged",
                    "ResetHeightMapCache",
                    "Dispose",
                ],
                ["Vintagestory.GameContent.WeatherSimulationSound"] =
                [
                    "optimumLastRoomSearchMs",
                ],
                ["Vintagestory.GameContent.WeatherSystemClient"] =
                [
                    "optimumWindAccum",
                    "optimumTargetWindX",
                    "optimumTargetWindY",
                    "optimumTargetWindZ",
                    "optimumTargetSurfaceWindX",
                    "optimumTargetSurfaceWindY",
                    "optimumTargetSurfaceWindZ",
                    "optimumHasWind",
                ],
                ["Vintagestory.GameContent.EntityBehaviorRepulseAgents"] =
                [
                    "maxRepulseDistSq",
                    "UpdateMaxRepulseDistSq",
                ],
                ["Vintagestory.GameContent.ChunkMapLayer"] =
                [
                    "pageCache",
                    "terrainSampler",
                    "pageTextureArray",
                    "pageRenderer",
                    "loadQueue",
                    "renderedPages",
                    "renderViewPos",
                    "renderWorldPos",
                    "RenderWithPageArray",
                    "DisposeMapPageCacheResources",
                ],
                ["Vintagestory.ServerMods.TreeGen"] =
                [
                    "vineScratchPos",
                    "positionStack",
                    "forestFloorOutline",
                    "lastMossBlockKey",
                    "lastMossIsWood",
                    "lastDesiredBlockKey",
                    "lastDesiredBlock",
                    "lastCurrentBlockKey",
                    "lastCurrentBlock",
                ],
                ["Vintagestory.ServerMods.ForestFloorSystem"] =
                [
                    "floorPosThreadSafe",
                    "patchPosThreadSafe",
                ],
                ["Vintagestory.Essentials.PathNodeSet"] =
                [
                    "heap",
                    "sequences",
                    "nodeMap",
                    "sequenceCounter",
                    "ToKey",
                    "HasHigherPriority",
                    "Swap",
                    "SiftUp",
                    "SiftDown",
                    "UpdateNodePriority",
                ],
                ["Vintagestory.ServerMods.NoObf.RegistryObjectType"] =
                [
                    "optimumAlreadyResolved",
                    "t_dynamicTokens",
                    "GetOrCreateDynamicSet",
                    "MarkDynamicTokens",
                    "BuildDynamicSet",
                    "Resolve",
                ],
                ["Vintagestory.ServerMods.NoObf.ModRegistryObjectTypeLoader"] =
                [
                    "reusableDynamicNodes",
                ],
                ["Vintagestory.ServerMods.NoObf.TreeGenBranch"] =
                [
                    "CopyBranchFieldsFrom",
                    "ShouldSkip",
                ],
                ["Vintagestory.GameContent.CloudRenderer"] =
                [
                    "MaxCloudViewDistance",
                    "MaxCloudDistance",
                    "lastViewDistance",
                    "reusableTileOffset",
                    "reusableCloudTilePos",
                ],
                ["FluffyClouds.CloudRendererMap"] =
                [
                    "reusableTileOffset",
                    "reusableCloudTilePos",
                ],
                ["Vintagestory.GameContent.WeatherSystemBase"] =
                [
                    "GetWeatherSimLock",
                    "OnMapRegionUnloaded",
                ],
                ["Vintagestory.ServerMods.GenTerra"] =
                [
                    "optimumWorkspaces",
                    "optimumTempDataThreadLocal",
                    "optimumLandformLock",
                    "optimumLandformMapLock",
                    "GetOptimumWorkspace",
                    "GetOptimumTempDataThreadLocal",
                ],
                ["Vintagestory.ServerMods.GenRockStrataNew"] =
                [
                    "optimumWorkspaces",
                    "optimumProvinceMapLock",
                    "GetOptimumWorkspace",
                ],
                ["Vintagestory.ServerMods.GenPartial"] =
                [
                    "chunkRandThreadLocal",
                    "optimumUseThreadLocalChunkRandOnly",
                ],
                ["Vintagestory.ServerMods.GenCaves"] =
                [
                    "caveRandThreadLocal",
                ],
                ["Vintagestory.ServerMods.GenBlockLayers"] =
                [
                    "optimumWorkspaces",
                    "GetOptimumWorkspace",
                ],
                ["Vintagestory.GameContent.EntityPartitionChunk"] =
                [
                    "Clear",
                ],
                ["Vintagestory.GameContent.EntityPartitioning"] =
                [
                    "chunkPool",
                    "PartitionSingleEntity",
                    "FindNearestEntityInternal",
                ],
            },
            Interfaces: new()
            {
                ["Vintagestory.GameContent.EntityShapeRenderer"] =
                [
                    "Vintagestory.API.Client.IOptimumEntityLightSampler",
                    "Vintagestory.API.Client.IOptimumEntityShaderRenderer",
                ],
            },
            Methods:
            [
                new("Vintagestory.GameContent.ModSystemRenderFallingBlocksFast", "genMesh", 1),
                new("Vintagestory.GameContent.ModSystemRenderFallingBlocksFast", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.ClothSystem", "UpdateMesh", 2),
                new("Vintagestory.Essentials.PathNodeSet", ".ctor", 0),
                new("Vintagestory.Essentials.PathNodeSet", "Clear", 0),
                new("Vintagestory.Essentials.PathNodeSet", "Add", 1),
                new("Vintagestory.Essentials.PathNodeSet", "RemoveNearest", 0),
                new("Vintagestory.Essentials.PathNodeSet", "Remove", 1),
                new("Vintagestory.Essentials.PathNodeSet", "TryFindValue", 1),
                new("Vintagestory.Essentials.PathNodeSet", "GetEnumerator", 0),
                new("Vintagestory.GameContent.BlockEntityParticleEmitter", "OnGameTick", 1),
                new("Vintagestory.GameContent.EntityBehaviorCollectEntities", "OnGameTick", 1),
                new("Vintagestory.GameContent.EntityBehaviorRepulseAgents", "AfterInitialized", 1),
                new("Vintagestory.GameContent.EntityBehaviorRepulseAgents", "OnGameTick", 1),
                new("Vintagestory.GameContent.EntityBehaviorRepulseAgents", "UpdateColSelBoxes", 0),
                new("Vintagestory.Essentials.AStar", "FindPathOrEscapePath", 9),
                new("Vintagestory.Essentials.AStar", "traversable", 6),
                new("Vintagestory.Essentials.PathfindingAsync", "OnMainThreadTick", 1),
                new("Vintagestory.Essentials.PathfindingAsync", "ProcessQueue", 2),
                new(
                    "Vintagestory.Essentials.PathNode",
                    "Equals",
                    1,
                    ParameterTypes: ["Vintagestory.Essentials.PathNode"]),
                new("Vintagestory.GameContent.EntityItemRenderer", "DoRender3DOpaque", 2),
                new("Vintagestory.GameContent.EntityShapeRenderer", ".ctor", 2),
                new("Vintagestory.GameContent.EntityShapeRenderer", "BeforeRender", 1),
                new("Vintagestory.GameContent.EntityShapeRenderer", "DoRender3DOpaqueBatched", 2),
                new("Vintagestory.GameContent.EntityShapeRenderer", "RenderItem", 5),
                new("Vintagestory.GameContent.WeatherSimulationParticles", "Initialize", 0),
                new("Vintagestory.GameContent.WeatherSimulationParticles", "asyncParticleSpawn", 2),
                new("Vintagestory.GameContent.WeatherSimulationParticles", "SpawnRainParticles", 6),
                new("Vintagestory.GameContent.WeatherSimulationSound", "updateSounds", 1),
                new("Vintagestory.GameContent.WeatherSystemClient", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.WeatherSystemClient", "OnAssetsPacket", 1),
                new("Vintagestory.GameContent.WeatherSystemClient", "Dispose", 0),
                new("Vintagestory.GameContent.WeatherSystemBase", "Start", 1),
                new("Vintagestory.GameContent.WeatherSystemServer", "OnSaveGameSaving", 0),
                new("Vintagestory.GameContent.EntityBehaviorSelectionBoxes", "setupWireframe", 0),
                new("Vintagestory.GameContent.EntityBehaviorSelectionBoxes", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.EntityBehaviorSelectionBoxes", "Render", 3),
                new("Vintagestory.GameContent.EntityBehaviorSelectionBoxes", "getHitIndex", 1),
                new("Vintagestory.GameContent.EntityBehaviorTexturedClothing", "reloadSkin", 0),
                new("Vintagestory.GameContent.CloudRenderer", "OnViewDistanceChanged", 1),
                new("Vintagestory.GameContent.CloudRenderer", "InitCloudTiles", 1),
                new("Vintagestory.GameContent.CloudRenderer", "UpdateCloudTilesOffThread", 1),
                new("FluffyClouds.CloudRendererMap", "UpdateCloudTilesOffThread", 1),
                new("Vintagestory.GameContent.ChunkMapLayer", ".ctor", 2),
                new("Vintagestory.GameContent.ChunkMapLayer", "Event_OnChunkDirty", 3),
                new("Vintagestory.GameContent.ChunkMapLayer", "OnMapOpenedClient", 0),
                new("Vintagestory.GameContent.ChunkMapLayer", "OnMapClosedClient", 0),
                new("Vintagestory.GameContent.ChunkMapLayer", "Dispose", 0),
                new("Vintagestory.GameContent.ChunkMapLayer", "OnShutDown", 0),
                new("Vintagestory.GameContent.ChunkMapLayer", "OnOffThreadTick", 1),
                new("Vintagestory.GameContent.ChunkMapLayer", "OnTick", 1),
                new("Vintagestory.GameContent.ChunkMapLayer", "Render", 2),
                new("Vintagestory.GameContent.ChunkMapLayer", "loadFromChunkPixels", 2),
                new("Vintagestory.GameContent.ChunkMapLayer", "OnViewChangedClient", 2),
                new("Vintagestory.ServerMods.TreeGen", "GrowTree", 4),
                new("Vintagestory.ServerMods.TreeGen", "growBranch", 13),
                new("Vintagestory.ServerMods.TreeGen", "PlaceBlockEtc", 5),
                new("Vintagestory.ServerMods.TreeGen", "getPlaceResumeState", 3),
                new("Vintagestory.ServerMods.ForestFloorSystem", "ClearOutline", 0),
                new("Vintagestory.ServerMods.ForestFloorSystem", "CreateForestFloor", 5),
                new("Vintagestory.ServerMods.ForestFloorSystem", "GenPatches", 5),
                new("Vintagestory.ServerMods.GenTerra", "initWorldGen", 0),
                new("Vintagestory.ServerMods.GenTerra", "OnChunkColumnGen", 1),
                new("Vintagestory.ServerMods.GenTerra", "generate", 4),
                new("Vintagestory.ServerMods.GenTerra", "GetOrLoadLerpedLandformMap", 3),
                new("Vintagestory.ServerMods.GenTerra", "GetInterpolatedOctaves", 3),
                new("Vintagestory.ServerMods.GenRockStrataNew", "initWorldGen", 0),
                new("Vintagestory.ServerMods.GenRockStrataNew", "preLoad", 3),
                new("Vintagestory.ServerMods.GenRockStrataNew", "genBlockColumn", 5),
                new("Vintagestory.ServerMods.GenRockStrataNew", "GetOrLoadLerpedProvinceMap", 3),
                new("Vintagestory.ServerMods.GenPartial", "initWorldGen", 0),
                new("Vintagestory.ServerMods.GenPartial", "GenChunkColumn", 1),
                new("Vintagestory.ServerMods.GenCaves", "initWorldGen", 0),
                new("Vintagestory.ServerMods.GenCaves", "CmdCaveGenTest", 1),
                new("Vintagestory.ServerMods.GenCaves", "GeneratePartial", 5),
                new("Vintagestory.ServerMods.GenCaves", "CarveTunnel", 16),
                new("Vintagestory.ServerMods.GenCaves", "CarveShaft", 13),
                new("Vintagestory.ServerMods.GenCaves", "SetBlocks", 11),
                new("Vintagestory.ServerMods.GenBlockLayers", "InitWorldGen", 0),
                new("Vintagestory.ServerMods.GenBlockLayers", "OnChunkColumnGeneration", 1),
                new("Vintagestory.ServerMods.GenBlockLayers", "PutLayers", 11),
                new("Vintagestory.ServerMods.GenBlockLayers", "PlaceTallGrass", 9),
                new("Vintagestory.ServerMods.GenBlockLayers", "LoadBlockLayers", 9),
                new("Vintagestory.ServerMods.NoObf.BlockPatch", "Generate", 7),
                new("Vintagestory.ServerMods.LerpedWeightedIndex2DMap", "WeightsAt", 3),
                new("Vintagestory.ServerMods.NoObf.RegistryObjectType", "solveByType", 3),
                new(
                    "Vintagestory.ServerMods.NoObf.RegistryObjectType",
                    "WildCardMatch",
                    1,
                    ParameterTypes: ["Vintagestory.API.Common.AssetLocation"]),
                new(
                    "Vintagestory.ServerMods.NoObf.RegistryObjectType",
                    "WildCardMatch",
                    2,
                    ParameterTypes: ["Vintagestory.API.Common.AssetLocation", "Vintagestory.API.Common.AssetLocation"]),
                new("Vintagestory.ServerMods.NoObf.RegistryObjectType", "loadInherits", 4),
                new("Vintagestory.ServerMods.NoObf.ModRegistryObjectTypeLoader", "GatherVariantsAndPopulate", 2),
                new("Vintagestory.ServerMods.NoObf.ModJsonPatchLoader", "ApplyPatches", 1),
                new("Vintagestory.ServerMods.NoObf.ModJsonPatchLoader", "ProcessSinglePatch", 9),
                new("Vintagestory.ServerMods.NoObf.ModJsonPatchLoader", "ApplyPatch", 6),
                new("Vintagestory.ServerMods.NoObf.TreeGenBranch", "InheritFrom", 2),
                new("Vintagestory.ServerMods.NoObf.TreeGenTrunk", "InheritFrom", 2),
                new("Vintagestory.GameContent.AiTaskManager", "ExecuteTask", 2),
                new("Vintagestory.GameContent.AiTaskManager", "ShouldExecuteTask", 1),
                new("Vintagestory.GameContent.AiTaskSeekFoodAndEat", "AfterInitialize", 0),
                new("Vintagestory.GameContent.AiTaskSeekFoodAndEat", "ShouldExecute", 0),
                new("Vintagestory.GameContent.AiTaskSeekFoodAndEatR", "AfterInitialize", 0),
                new("Vintagestory.GameContent.AiTaskSeekFoodAndEatR", "ShouldExecute", 0),
                new("Vintagestory.GameContent.EntityPartitioning", "PartitionEntities", 1),
                new("Vintagestory.GameContent.EntityPartitioning", "RePartitionPlayer", 1),
                new("Vintagestory.GameContent.EntityPartitioning", "GetNearestInteractableEntity", 3),
                new("Vintagestory.GameContent.EntityPartitioning", "GetNearestEntity", 4),
            ]);
    }

    private static Manifest SurvivalManifest()
    {
        return new Manifest(
            Types:
            [
                "Vintagestory.GameContent.CrucibleInFirepitRenderer",
                "Vintagestory.GameContent.GearRenderer",
                "Vintagestory.GameContent.OptimumOutfitShapeCache",
                "Vintagestory.GameContent.OptimumOutfitAnimatorCache",
                "Vintagestory.GameContent.OptimumOutfitTexturePrewarmerModSystem",
                "Vintagestory.GameContent.OptimumAnvilInteractionCallbacks",
                "Vintagestory.GameContent.OptimumShelfInteractionCallbacks",
                "Vintagestory.GameContent.OptimumHandbookCategoryCache",
                "Vintagestory.GameContent.OptimumHandbookGridRecipeCache",
                "Vintagestory.GameContent.OptimumHandbookDetailOpener",
            ],
            Members: new()
            {
                ["Vintagestory.GameContent.BlockEntityContainer"] =
                [
                    "optimumNonEmptyStacks",
                    "optimumNonEmptyDepth",
                ],
                ["Vintagestory.GameContent.ProPickWorkSpace"] =
                [
                    "optimumReusableChunks",
                    "optimumReusableChunksHeight",
                ],
                ["Vintagestory.GameContent.ItemProspectingPick"] =
                [
                    "optimumNodeQuantityFound",
                    "optimumNodeResultsSorted",
                    "CompareNodeResults",
                ],
                ["Vintagestory.GameContent.BlockCookingContainer"] =
                [
                    "optimumCookingStacks",
                    "optimumCookingStacksDepth",
                ],
                ["Vintagestory.GameContent.Mechanics.MechanicalPowerMod"] =
                [
                    "optimumTickNetworks",
                ],
                ["Vintagestory.GameContent.BlockSmeltingContainer"] =
                [
                    "GetRendererWhenInFirepit",
                    "GetDesiredFirepitModel",
                ],
                ["Vintagestory.GameContent.BlockEntityFirepit"] =
                [
                    "CanUseColdPotStaticMesh",
                    "GetPotStaticMesh",
                    "rendererRegistered",
                    "burnTickListenerId",
                    "syncTickListenerId",
                    "EnsureRenderer",
                    "SyncClientRendererAndTickState",
                    "ClearIdleRenderer",
                    "DisposeIdleRenderer",
                    "SupportsIdleServerTickPause",
                    "IsServerIdleAtRest",
                    "SyncServerTickState",
                    "WakeIdleServerTicks",
                ],
                ["Vintagestory.GameContent.FirepitContentsRenderer"] =
                [
                    "HasActiveContent",
                    "optimumLightRgbs",
                ],
                ["Vintagestory.GameContent.AnvilPartRenderer"] =
                [
                    "optimumLightRgbs",
                ],
                ["Vintagestory.GameContent.AnvilWorkItemRenderer"] =
                [
                    "optimumLightRgbs",
                ],
                ["Vintagestory.GameContent.ForgeContentsRenderer"] =
                [
                    "optimumLightRgbs",
                ],
                ["Vintagestory.GameContent.IngotMoldRenderer"] =
                [
                    "optimumLightRgbs",
                ],
                ["Vintagestory.GameContent.ToolMoldRenderer"] =
                [
                    "optimumLightRgbs",
                ],
                ["Vintagestory.GameContent.BlockEntitySignRenderer"] =
                [
                    "optimumLightRgbs",
                ],
                ["Vintagestory.GameContent.FruitpressContentsRenderer"] =
                [
                    "optimumLightRgbs",
                ],
                ["Vintagestory.GameContent.ResonatorRenderer"] =
                [
                    "optimumLightRgbs",
                ],
                ["Vintagestory.GameContent.EntityDressedHumanoid"] =
                [
                    "optimumAnimatorCacheKey",
                ],
                ["Vintagestory.GameContent.BEBehaviorMicroblockSnowCover"] =
                [
                    "TrySnowableSurfaceGrowX",
                    "TrySnowableSurfaceGrowZ",
                ],
                ["Vintagestory.GameContent.EntityBehaviorBodyTemperature"] =
                [
                    "ShiverAnimationNames",
                ],
                ["Vintagestory.GameContent.BlockSlabSnowRemove"] =
                [
                    "optimumSnowMeshLock",
                    "GetSnowMeshLock",
                ],
                ["Vintagestory.GameContent.BlockCrop"] =
                [
                    "optimumFarmlandMeshLock",
                    "GetFarmlandMeshLock",
                ],
                ["Vintagestory.GameContent.BlockLiquidContainerTopOpened"] =
                [
                    "optimumContainerMeshLock",
                    "GetContainerMeshLock",
                ],
                ["Vintagestory.GameContent.BlockBarrel"] =
                [
                    "optimumBarrelMeshLock",
                    "GetBarrelMeshLock",
                ],
                ["Vintagestory.GameContent.BlockBerryBush"] =
                [
                    "optimumPrunedMeshLock",
                    "GetPrunedMeshLock",
                ],
                ["Vintagestory.GameContent.BlockSmoothTextureTransition"] =
                [
                    "optimumCoatingMeshLock",
                    "GetCoatingMeshLock",
                ],
                ["Vintagestory.GameContent.BlockBamboo"] =
                [
                    "optimumWindDir",
                    "optimumWindModeByFlagCount",
                    "GetWindModeByFlagCount",
                ],
                ["Vintagestory.GameContent.BlockEntityGroundStorage"] =
                [
                    "finishGroundStorageMeshUpload",
                ],
                ["Vintagestory.GameContent.GroundStorageRenderer"] =
                [
                    "optimumLayoutOffsets",
                    "optimumLayoutOffsetsLayout",
                    "GetLayoutOffsets",
                    "optimumLightRgbs",
                ],
                ["Vintagestory.GameContent.BlockEntityAnvil"] =
                [
                    "optimumRotatedMesh",
                ],
                ["Vintagestory.GameContent.BlockEntityBucket"] =
                [
                    "optimumRotatedMesh",
                ],
                ["Vintagestory.GameContent.BELantern"] =
                [
                    "optimumRotatedMesh",
                ],
                ["Vintagestory.GameContent.BlockEntityGenericTypedContainer"] =
                [
                    "optimumRotatedMesh",
                ],
                ["Vintagestory.GameContent.BlockEntityWateringCan"] =
                [
                    "optimumRotatedMesh",
                ],
                ["Vintagestory.GameContent.BlockEntitySignPost"] =
                [
                    "optimumRotatedMeshes",
                ],
                ["Vintagestory.GameContent.BlockEntityQuern"] =
                [
                    "optimumRotatedMesh",
                ],
                ["Vintagestory.GameContent.BlockEntityPlantContainer"] =
                [
                    "optimumRotatedMesh",
                    "optimumPotRotation",
                    "optimumContentRotation",
                ],
                ["Vintagestory.GameContent.BlockShapeFromAttributes"] =
                [
                    "optimumRotatedMeshes",
                ],
                ["Vintagestory.GameContent.BlockVines"] =
                [
                    "optimumWindLock",
                    "optimumTmpPos",
                    "GetWindLock",
                ],
                ["Vintagestory.GameContent.BlockBehaviorDoor"] =
                [
                    "animatableOpenedOrigMesh",
                ],
                ["Vintagestory.GameContent.BlockBehaviorTrapDoor"] =
                [
                    "animatableOpenedOrigMesh",
                ],
                ["Vintagestory.GameContent.BEBehaviorDoor"] =
                [
                    "optimumBakeState",
                    "GetOrCreateOptimumBakeState",
                    "CreateOptimumOpenedMeta",
                    "IsOptimumDoorOpened",
                    "ExecuteOptimumFallbackRestore",
                    "BuildOptimumOpenedMesh",
                ],
                ["Vintagestory.GameContent.BEBehaviorTrapDoor"] =
                [
                    "optimumBakeState",
                    "GetOrCreateOptimumBakeState",
                    "CreateOptimumOpenedMeta",
                    "IsOptimumDoorOpened",
                    "ExecuteOptimumFallbackRestore",
                    "BuildOptimumOpenedMesh",
                ],
                ["Vintagestory.GameContent.BEBehaviorCabinetDoors"] =
                [
                    "optimumBakeState",
                    "optimumSkipEnsureAnimUpdate",
                    "GetOrCreateOptimumBakeState",
                    "CreateOptimumOpenedMeta",
                    "IsOptimumDoorOpened",
                    "ExecuteOptimumFallbackRestore",
                    "BuildOptimumOpenedMesh",
                ],
                ["Vintagestory.GameContent.BlockEntityOven"] =
                [
                    "optimumHasVisualState",
                    "optimumLastContentMode",
                    "optimumLastRotationDeg",
                    "optimumLastSlotMeshKeys",
                    "optimumLastSlotHeightMuls",
                    "UpdateOptimumVisualState",
                ],
                ["Vintagestory.GameContent.BlockEntityFruitPress"] =
                [
                    "optimumCachedBucketStack",
                    "optimumCachedBucketContentSize",
                    "optimumCachedBucketMeshKey",
                ],
                ["Vintagestory.GameContent.Mechanics.BEHelveHammer"] =
                [
                    "OptimumIsHammerMoving",
                ],
                ["Vintagestory.GameContent.HelveHammerRenderer"] =
                [
                    "TryInspectShadowFarState",
                ],
                ["Vintagestory.GameContent.BlockAnvil"] =
                [
                    "optimumInteractionCacheKey",
                    "PrewarmAnvilInteractions",
                    "BuildInteractions",
                ],
                ["Vintagestory.GameContent.CollectibleBehaviorHandbookTextAndExtraInfo"] =
                [
                    "getOrCreateHandbookCategoryCache",
                    "getOrCreateGridRecipesByOutput",
                    "addGridRecipeCandidate",
                ],
                ["Vintagestory.GameContent.GuiElementFlatList"] =
                [
                    "visibleIndices",
                    "lastElementsRef",
                    "lastElementsCount",
                    "EnsureVisibleIndices",
                ],
                ["Vintagestory.GameContent.BlockEntityBarrel"] =
                [
                    "optimumRecipeChecked",
                    "MarkDirty",
                ],
            },
            Interfaces: new()
            {
                ["Vintagestory.GameContent.BlockSmeltingContainer"] =
                [
                    "Vintagestory.GameContent.IInFirepitRendererSupplier",
                ],
                ["Vintagestory.GameContent.HelveHammerRenderer"] =
                [
                    "Vintagestory.API.Config.IOptimumShadowFarActivityProbe",
                ],
            },
            Methods:
            [
                new("Vintagestory.GameContent.BlockEntityMicroBlock", "OnTesselation", 2),
                new("Vintagestory.GameContent.BlockEntityContainer", "GetNonEmptyContentStacks", 1),
                new("Vintagestory.GameContent.ProPickWorkSpace", "GetRockColumn", 2),
                new("Vintagestory.GameContent.ItemProspectingPick", "ProbeBlockNodeMode", 5),
                new("Vintagestory.GameContent.BlockCookingContainer", "GetCookingStacks", 2),
                new("Vintagestory.GameContent.Mechanics.MechanicalPowerMod", "OnServerGameTick", 1),
                new("Vintagestory.GameContent.EntityDressedHumanoid", "OnTesselation", 2),
                new("Vintagestory.GameContent.EntityDressedHumanoid", "OnTesselation", 3, Optional: true),
                new("Vintagestory.GameContent.GearRenderer", "Init", 0),
                new("Vintagestory.GameContent.GearRenderer", "LoadShader", 0),
                new("Vintagestory.GameContent.GearRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.GearRenderer", "updateSuperMechState", 2),
                new("Vintagestory.GameContent.ModSystemSurvivalHandbook", "onCreatePagesAsync", 0),
                new("Vintagestory.GameContent.BlockEntityAnvil", "OnTesselation", 2),
                new("Vintagestory.GameContent.BlockEntityBucket", "OnTesselation", 2),
                new("Vintagestory.GameContent.BELantern", "OnTesselation", 2),
                new("Vintagestory.GameContent.BlockEntityGenericTypedContainer", "OnTesselation", 2),
                new("Vintagestory.GameContent.BlockEntityWateringCan", "OnTesselation", 2),
                new("Vintagestory.GameContent.BlockEntitySignPost", "OnTesselation", 2),
                new("Vintagestory.GameContent.BlockEntityQuern", "OnTesselation", 2),
                new("Vintagestory.GameContent.BlockEntityPlantContainer", "OnTesselation", 2),
                new("Vintagestory.GameContent.BlockEntityPlantContainer", "genMeshes", 0),
                new("Vintagestory.GameContent.BEBehaviorShapeFromAttributes", "createMesh", 2),
                new("Vintagestory.GameContent.BEBehaviorClutterBookshelf", "createMesh", 2),
                new("Vintagestory.GameContent.AnvilPartRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.AnvilWorkItemRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.FirepitContentsRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.ForgeContentsRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.GroundStorageRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.IngotMoldRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.ToolMoldRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.BlockEntitySignRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.ChestLabelRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.FruitpressContentsRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.ResonatorRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.Mechanics.MechBlockRenderer", "UpdateCustomFloatBuffer", 0),
                new("Vintagestory.GameContent.BEBehaviorMicroblockSnowCover", "buildSnowCuboids", 1),
                new("Vintagestory.GameContent.GenStoryStructures", "InitWorldGen", 0),
                new("Vintagestory.GameContent.GenStoryStructures", "OnChunkColumnGen", 1),
                new("Vintagestory.GameContent.EntityBehaviorBodyTemperature", "updateFreezingAnimState", 0),
                new("Vintagestory.GameContent.BlockFirepit", "OnTryIgniteBlockOver", 4),
                new("Vintagestory.GameContent.BlockEntityFirepit", "Initialize", 1),
                new("Vintagestory.GameContent.BlockEntityFirepit", "OnSlotModified", 1),
                new("Vintagestory.GameContent.BlockEntityFirepit", "On500msTick", 1),
                new("Vintagestory.GameContent.BlockEntityFirepit", "OnBurnTick", 1),
                new("Vintagestory.GameContent.BlockEntityFirepit", "CoolNow", 2),
                new("Vintagestory.GameContent.BlockEntityFirepit", "igniteWithFuel", 1),
                new("Vintagestory.GameContent.BlockEntityFirepit", "OnSetTransform", 3),
                new("Vintagestory.GameContent.BlockEntityFirepit", "UpdateRenderer", 0),
                new("Vintagestory.GameContent.BlockEntityFirepit", "FromTreeAttributes", 2),
                new("Vintagestory.GameContent.BlockEntityFirepit", "OnBlockRemoved", 0),
                new("Vintagestory.GameContent.BlockEntityFirepit", "getContentMesh", 2),
                new("Vintagestory.GameContent.BlockEntityFirepit", "OnBlockUnloaded", 0),
                new("Vintagestory.GameContent.FirepitContentsRenderer", "Dispose", 0),
                new("Vintagestory.GameContent.PotInFirepitRenderer", "OnRenderFrame", 2),
                new("Vintagestory.GameContent.EntityBehaviorHideWaterSurface", "OnEntityDespawn", 1),
                new("Vintagestory.GameContent.EntityBehaviorWritingSurface", "OnEntityDespawn", 1),
                new("Vintagestory.GameContent.BlockSlabSnowRemove", "OnJsonTesselation", 5),
                new("Vintagestory.GameContent.BlockCrop", "OnJsonTesselation", 5),
                new(
                    "Vintagestory.GameContent.BlockLiquidContainerTopOpened",
                    "GenMesh",
                    3,
                    ParameterTypes: ["Vintagestory.API.Client.ICoreClientAPI", "Vintagestory.API.Common.ItemStack", "Vintagestory.API.MathTools.BlockPos"]),
                new("Vintagestory.GameContent.BlockBarrel", "GenMesh", 4),
                new("Vintagestory.GameContent.BlockBerryBush", "GetPrunedMesh", 1),
                new("Vintagestory.GameContent.BlockBerryBush", "genPrunedMeshes", 0),
                new("Vintagestory.GameContent.BlockSmoothTextureTransition", "OnJsonTesselation", 5),
                new("Vintagestory.GameContent.BlockSmoothTextureTransition", "genMeshes", 0),
                new("Vintagestory.GameContent.BlockFenceStackAware", "OnLoaded", 1),
                new("Vintagestory.GameContent.BlockFenceStackAware", "OnJsonTesselation", 5),
                new("Vintagestory.GameContent.BlockBamboo", "OnJsonTesselation", 5),
                new("Vintagestory.GameContent.BlockBamboo", "applyWindSwayToMesh", 4),
                new("Vintagestory.GameContent.BlockVines", "OnJsonTesselation", 5),
                new("Vintagestory.GameContent.BlockCrate", "OnBeforeRender", 4),
                new("Vintagestory.GameContent.BlockCrate", "GenMesh", 7),
                new("Vintagestory.GameContent.BlockCrate", "GenLabelMesh", 5),
                new("Vintagestory.GameContent.BlockLantern", "OnBeforeRender", 4),
                new("Vintagestory.GameContent.BlockLantern", "GenMesh", 6),
                new("Vintagestory.GameContent.BlockCropProp", "OnBeforeRender", 4),
                new("Vintagestory.GameContent.BEBehaviorCropProp", "loadMesh", 0),
                new("Vintagestory.GameContent.BEBehaviorCropProp", "genMesh", 1),
                new("Vintagestory.GameContent.BlockEntityCrate", "loadOrCreateMesh", 0),
                new("Vintagestory.GameContent.BELantern", "getMesh", 1),
                new("Vintagestory.GameContent.BlockCrock", "OnBeforeRender", 4),
                new("Vintagestory.GameContent.BlockEntityCrock", "GetMesh", 6),
                new("Vintagestory.GameContent.BlockEntityGroundStorage", "get_UploadedMeshCache", 0),
                new("Vintagestory.GameContent.BlockEntityGroundStorage", "OnTesselation", 2),
                new("Vintagestory.GameContent.BlockEntityGroundStorage", "getOrCreateMesh", 2),
                new("Vintagestory.GameContent.BlockEntityGroundStorage", "OnGameDisposed", 1),
                new("Vintagestory.GameContent.MealMeshCache", "Dispose", 0),
                new("Vintagestory.GameContent.MealMeshCache", "GetOrCreatePieMeshRef", 1),
                new("Vintagestory.GameContent.MealMeshCache", "getPieFillingTexture", 5),
                new("Vintagestory.GameContent.MealMeshCache", "GetCookedMeshRefs", 0),
                new("Vintagestory.GameContent.MealMeshCache", "GetOrCreateMealInContainerMeshRef", 4),
                new("Vintagestory.GameContent.MealMeshCache", "Event_LeaveWorld", 0),
                new("Vintagestory.GameContent.BlockEntityGenericTypedContainer", "GenMesh", 1),
                new("Vintagestory.GameContent.BlockShapeFromAttributes", "GetOrCreateMesh", 4),
                new("Vintagestory.GameContent.BlockShapeFromAttributes", "OnUnloaded", 1),
                new("Vintagestory.GameContent.BlockEntityPlantContainer", "GenPotMesh", 1),
                new("Vintagestory.GameContent.BlockEntityPlantContainer", "GenContentMesh", 1),
                new("Vintagestory.GameContent.BEBehaviorDisplay", "get_MeshCache", 0),
                new("Vintagestory.GameContent.BEBehaviorDisplay", "OnSetTransform", 3),
                new("Vintagestory.GameContent.BEBehaviorDisplay", "getOrCreateMesh", 1),
                new("Vintagestory.GameContent.BEBehaviorDisplay", "getCachedMesh", 1),
                new("Vintagestory.GameContent.BlockEntityDisplay", "get_MeshCache", 0),
                new("Vintagestory.GameContent.BlockEntityDisplay", "OnEventBusEvent", 3),
                new("Vintagestory.GameContent.BlockEntityDisplay", "getMesh", 1),
                new("Vintagestory.GameContent.BlockEntityDisplay", "getOrCreateMesh", 2),
                new("Vintagestory.GameContent.BlockMaterialFromAttributes", "OnBeforeRender", 4),
                new("Vintagestory.GameContent.BlockMaterialFromAttributes", "GetOrCreateMesh", 2),
                new("Vintagestory.GameContent.BlockShapeMaterialFromAttributes", "GetOrCreateMesh", 4),
                new("Vintagestory.GameContent.BlockShapeMaterialFromAttributes", "OnBeforeRender", 4),
                new("Vintagestory.GameContent.BEBehaviorDoor", "Initialize", 2),
                new("Vintagestory.GameContent.BEBehaviorDoor", "UpdateMeshAndAnimations", 0),
                new("Vintagestory.GameContent.BEBehaviorDoor", "ToggleDoorWing", 1),
                new("Vintagestory.GameContent.BEBehaviorDoor", "OnTesselation", 2),
                new("Vintagestory.GameContent.BEBehaviorDoor", "FromTreeAttributes", 2),
                new("Vintagestory.GameContent.BEBehaviorTrapDoor", "Initialize", 2),
                new("Vintagestory.GameContent.BEBehaviorTrapDoor", "UpdateMeshAndAnimations", 0),
                new("Vintagestory.GameContent.BEBehaviorTrapDoor", "ToggleDoorWing", 1),
                new("Vintagestory.GameContent.BEBehaviorTrapDoor", "OnTesselation", 2),
                new("Vintagestory.GameContent.BEBehaviorTrapDoor", "FromTreeAttributes", 2),
                new("Vintagestory.GameContent.BEBehaviorCabinetDoors", "Initialize", 2),
                new("Vintagestory.GameContent.BEBehaviorCabinetDoors", "updateAnimationState", 0),
                new("Vintagestory.GameContent.BEBehaviorCabinetDoors", "OnBlockInteractStart", 4),
                new("Vintagestory.GameContent.BEBehaviorCabinetDoors", "OnTesselation", 2),
                new("Vintagestory.GameContent.BEBehaviorCabinetDoors", "ensureMeshExists", 1),
                new("Vintagestory.GameContent.BlockEntityOven", "Initialize", 1),
                new("Vintagestory.GameContent.BlockEntityOven", "FromTreeAttributes", 2),
                new("Vintagestory.GameContent.BlockEntityRiftWard", "FromTreeAttributes", 2),
                new("Vintagestory.GameContent.BlockEntityFruitPress", "onTick100msServer", 1),
                new("Vintagestory.GameContent.BlockEntityFruitPress", "genBucketMesh", 0),
                new("Vintagestory.GameContent.BlockAnvil", "OnLoaded", 1),
                new("Vintagestory.GameContent.BlockAnvil", "GetPlacedBlockInteractionHelp", 3),
                new("Vintagestory.GameContent.BlockShelf", "OnLoaded", 1),
                new("Vintagestory.GameContent.BlockShelf", "GetPlacedBlockInteractionHelp", 3),
                new("Vintagestory.GameContent.CollectibleBehaviorHandbookTextAndExtraInfo", "GetHandbookInfo", 4),
                new("Vintagestory.GameContent.CollectibleBehaviorHandbookTextAndExtraInfo", "addObtainedThroughInfo", 7),
                new("Vintagestory.GameContent.CollectibleBehaviorHandbookTextAndExtraInfo", "addCreatedByInfo", 11),
                new("Vintagestory.GameContent.GuiElementFlatList", "CalcTotalHeight", 0),
                new("Vintagestory.GameContent.GuiElementFlatList", "OnMouseUpOnElement", 2),
                new("Vintagestory.GameContent.GuiElementFlatList", "EachVisibleElem", 1),
                new("Vintagestory.GameContent.GuiElementFlatList", "RenderInteractiveElements", 1),
                new("Vintagestory.GameContent.BlockEntityBarrel", "Inventory_SlotModified", 1),
                new("Vintagestory.GameContent.BlockEntityBarrel", "FindMatchingRecipe", 1),
                new("Vintagestory.GameContent.BlockEntityBarrel", "OnEvery3Second", 1),
                new("Vintagestory.GameContent.BlockEntityBarrel", "OnBlockPlaced", 1),
            ]);
    }

    private static Manifest CreativeManifest()
    {
        return new Manifest(
            Types: [],
            Members: new(),
            Interfaces: new(),
            Methods: []);
    }

    private sealed record Manifest(
        List<string> Types,
        Dictionary<string, List<string>> Members,
        Dictionary<string, List<string>> Interfaces,
        List<MethodTarget> Methods);
}
