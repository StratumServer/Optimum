using System;
using System.IO;
using System.Text;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;

namespace Vintagestory.GameContent;

public class OptimumStatusModSystem : ModSystem
{
    private const string UserFeedbackCollectEvent = "userfeedback:collect";
    private const string UserFeedbackSentEvent = "userfeedback:sent";
    private const string ProfilerOpenEvent = "optimum:profiler:open";
    private ICoreClientAPI api;
    private OptimumProfilerService? profilerService;

    public override bool ShouldLoad(EnumAppSide forSide) => forSide == EnumAppSide.Client;

    public override void StartClientSide(ICoreClientAPI api)
    {
        this.api = api;
        api.Event.LevelFinalize += LogGameLaunchTaskSummary;
        api.Event.LevelFinalize += OnLevelFinalizeResetGcPause;

        // Issue #72 measurement hook: OPTIMUM_CULL_WALK_LOG=1 makes ChunkCuller
        // log a raycast-vs-BFS walk-timing summary to the client log every
        // CullWalkLogEvery recomputes, so a timed headless run captures the
        // number without in-game chat input.
        if (System.Environment.GetEnvironmentVariable("OPTIMUM_CULL_WALK_LOG") == "1")
        {
            OptimumDiagnostics.CullWalkLogEnabled = true;
        }

        if (System.Environment.GetEnvironmentVariable("OPTIMUM_CHUNK_RENDER_LOG") == "1")
        {
            api.Event.RegisterGameTickListener(_ =>
            {
                api.Logger.Notification("[Optimum] " + OptimumDiagnostics.GetChunkRenderSummary());
            }, 5000);
            api.Event.LeaveWorld += () =>
            {
                api.Logger.Notification("[Optimum] Final " + OptimumDiagnostics.GetChunkRenderSummary());
            };
        }

        // Chunk streaming statistics: OPTIMUM_CHUNK_STREAM_LOG=1 records upload, visibility,
        // frame-split, queue-age and send distributions every five seconds for the flight benchmark.
        if (System.Environment.GetEnvironmentVariable("OPTIMUM_CHUNK_STREAM_LOG") == "1")
        {
            OptimumChunkStreamStats.Enabled = true;
            long chunkStreamWindowStartEpochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            api.Event.RegisterGameTickListener(_ =>
            {
                string summary = OptimumChunkStreamStats.GetSummaryAndReset(out long windowEndEpochMs);
                api.Logger.Notification("[Optimum] streamWindowStartEpochMs={0}, streamWindowEndEpochMs={1}, {2}",
                    chunkStreamWindowStartEpochMs, windowEndEpochMs, summary);
                chunkStreamWindowStartEpochMs = windowEndEpochMs;
            }, 5000);
            api.Event.LeaveWorld += () =>
            {
                api.Logger.Notification("[Optimum] Final " + OptimumChunkStreamStats.GetSummary());
            };
        }

        api.Event.LeaveWorld += OptimumAdaptiveRadiusController.ReleaseActive;

        // Issue #73 mesh-construction profiler hook: OPTIMUM_MESH_PROFILE=1 makes
        // ChunkTesselator.NowProcessChunk record per-chunk tess/finalize timing
        // and thread-allocated bytes, logging a summary every MeshProfileLogEvery
        // chunks so a scripted run captures the bottleneck without chat input.
        if (System.Environment.GetEnvironmentVariable("OPTIMUM_MESH_PROFILE") == "1")
        {
            OptimumDiagnostics.MeshProfileEnabled = true;
        }

        // Issue #74 item-render profiler hook: OPTIMUM_ITEM_PROFILE=1 counts
        // GetItemStackRenderInfo calls/frame and their allocation, logged every
        // ItemRenderProfileLogEvery frames, to confirm whether per-slot item
        // rendering (inventory/chest open) is a real per-frame CPU/GC hotspot.
        if (System.Environment.GetEnvironmentVariable("OPTIMUM_ITEM_PROFILE") == "1")
        {
            OptimumDiagnostics.ItemRenderProfileEnabled = true;
            api.Logger.Notification("[Optimum] item-render profiler ENABLED (OPTIMUM_ITEM_PROFILE=1)");
        }

        // Issue #85: detect performance ecosystem mods (Komet, OptiTime, Tungsten, Synergy)
        OptimumCompatibilityGuard.RunDetection(api);
        OptimumCompatibilityGuard.ConnectKometKapi(msg => api.Logger.Notification(msg));
        ReconcileKometInflowYield();
        api.Event.LevelFinalize += OnLevelFinalizeKometReconcile;
        api.Event.PlayerJoin += _ => OptimumCompatibilityGuard.NotifyPlayerOnJoin(api);
        api.Event.LeaveWorld += OptimumCompatibilityGuard.ResetSession;

        // Log Optimum startup status
        api.Logger.Notification("[Optimum] Initializing Optimum v{0}", OptimumConfig.Version);
        LogFeatureStatus(api);

        api.Event.RegisterEventBusListener(OnUserFeedbackCollect, 0.5, UserFeedbackCollectEvent);
        api.Event.RegisterEventBusListener(OnUserFeedbackSent, 0.5, UserFeedbackSentEvent);
        api.Event.RegisterEventBusListener(OnProfilerOpenEvent, 0.5, ProfilerOpenEvent);
        api.Event.LeaveWorld += OnProfilerLeaveWorld;

        CommandArgumentParsers parsers = api.ChatCommands.Parsers;
        api.ChatCommands.GetOrCreate("optimum")
            .WithDescription(Lang.Get("optimum-cmd-description"))
            .BeginSubCommand("stutterwatch")
                .WithDescription("Toggle per-frame stutter diagnostics: logs an Optimum subsystem breakdown for every frame at or above the given threshold (ms, default 25) to the client log")
                .WithArgs(parsers.OptionalInt("thresholdMs", 25))
                .HandleWith(args =>
                {
                    OptimumDiagnostics.StutterWatchEnabled = !OptimumDiagnostics.StutterWatchEnabled;
                    OptimumDiagnostics.StutterWatchThresholdMs = (int)args[0];
                    OptimumDiagnostics.ResetPerFrameStutterCounters();
                    string msg = "Optimum stutter watch now " + (OptimumDiagnostics.StutterWatchEnabled
                        ? "on, threshold " + OptimumDiagnostics.StutterWatchThresholdMs + " ms"
                        : "off");
                    api.Logger.Notification("[Optimum] " + msg);
                    return TextCommandResult.Success(msg);
                })
            .EndSubCommand()
            .BeginSubCommand("status")
                .WithDescription(Lang.Get("optimum-cmd-status"))
                .HandleWith(_ =>
                {
                    string status = BuildStatus();
                    api.Logger.Notification("[Optimum] Full status requested:\n" + status);
                    api.ShowChatMessage(EscapeChatMarkup(status));
                    return new TextCommandResult { Status = EnumCommandStatus.Success };
                })
            .EndSubCommand()
            .BeginSubCommand("reset")
                .WithDescription(Lang.Get("optimum-cmd-reset"))
                .HandleWith(_ =>
                {
                    OptimumDiagnostics.ResetAllCounters();
                    OptimumCircuitBreakerRegistry.ResetAll();
                    return TextCommandResult.Success(Lang.Get("optimum-cmd-reset-done"));
                })
            .EndSubCommand()
            .BeginSubCommand("chisel")
                .WithDescription("Chisel LOD diagnostics")
                .BeginSubCommand("lodstats")
                    .WithDescription("Show chisel LOD counters")
                    .HandleWith(_ =>
                    {
                        string summary = OptimumDiagnostics.GetChiselLodSummary();
                        api.Logger.Notification("[Optimum] chisel lodstats:\n" + summary);
                        return TextCommandResult.Success(summary);
                    })
                .EndSubCommand()
                .BeginSubCommand("lodreset")
                    .WithDescription("Reset chisel LOD counters")
                    .HandleWith(_ =>
                    {
                        OptimumDiagnostics.ResetChiselLod();
                        api.Logger.Notification("[Optimum] chisel LOD diagnostics reset");
                        return TextCommandResult.Success("Chisel LOD diagnostics reset.");
                    })
                .EndSubCommand()
                .BeginSubCommand("dumpmesh")
                    .WithDescription("Export chisel MeshData from the current chunk for the offline harness")
                    .HandleWith(_ => DumpChiselMeshes())
                .EndSubCommand()
            .EndSubCommand()
            .BeginSubCommand("chunk")
                .WithDescription("Chunk data capture and render diagnostics")
                .BeginSubCommand("dumpblocks")
                    .WithDescription("Export block data from the current chunk for the greedy meshing harness")
                    .HandleWith(_ => DumpChunkBlocks())
                .EndSubCommand()
                .BeginSubCommand("renderstats")
                    .WithDescription("Show chunk render diagnostics (draw calls, pools, frustum cull time)")
                    .HandleWith(_ =>
                    {
                        string summary = OptimumDiagnostics.GetChunkRenderSummary();
                        api.Logger.Notification("[Optimum] chunk renderstats:\n" + summary);
                        return TextCommandResult.Success(summary);
                    })
                .EndSubCommand()
                .BeginSubCommand("renderreset")
                    .WithDescription("Reset chunk render counters")
                    .HandleWith(_ =>
                    {
                        OptimumDiagnostics.ResetChunkRender();
                        api.Logger.Notification("[Optimum] chunk render diagnostics reset");
                        return TextCommandResult.Success("Chunk render diagnostics reset.");
                    })
                .EndSubCommand()
                .BeginSubCommand("uploadstats")
                    .WithDescription("Show chunk upload diagnostics (bytes, time, calls)")
                    .HandleWith(_ =>
                    {
                        string summary = OptimumDiagnostics.GetChunkUploadSummary();
                        api.Logger.Notification("[Optimum] chunk uploadstats:\n" + summary);
                        return TextCommandResult.Success(summary);
                    })
                .EndSubCommand()
                .BeginSubCommand("uploadreset")
                    .WithDescription("Reset chunk upload counters")
                    .HandleWith(_ =>
                    {
                        OptimumDiagnostics.ResetChunkUpload();
                        api.Logger.Notification("[Optimum] chunk upload diagnostics reset");
                        return TextCommandResult.Success("Chunk upload diagnostics reset.");
                    })
                .EndSubCommand()
            .EndSubCommand()
            .BeginSubCommand("worldgen")
                .WithDescription("Worldgen per-pass timing diagnostics")
                .BeginSubCommand("passstats")
                    .WithDescription("Show per-pass worldgen timing")
                    .HandleWith(_ =>
                    {
                        string summary = OptimumDiagnostics.GetWorldgenPassTimingSummary();
                        api.Logger.Notification("[Optimum] worldgen passstats:\n" + summary);
                        return TextCommandResult.Success(summary);
                    })
                .EndSubCommand()
                .BeginSubCommand("passreset")
                    .WithDescription("Reset per-pass worldgen timing counters")
                    .HandleWith(_ =>
                    {
                        OptimumDiagnostics.ResetWorldgenPassTiming();
                        api.Logger.Notification("[Optimum] worldgen pass diagnostics reset");
                        return TextCommandResult.Success("Worldgen pass diagnostics reset.");
                    })
                .EndSubCommand()
            .EndSubCommand()
            .BeginSubCommand("greedy")
                .WithDescription("Greedy mesh diagnostics")
                .BeginSubCommand("stats")
                    .WithDescription("Show greedy mesh counters")
                    .HandleWith(_ =>
                    {
                        string summary = OptimumDiagnostics.GetGreedyMeshSummary();
                        api.Logger.Notification("[Optimum] greedy stats:\n" + summary);
                        return TextCommandResult.Success(summary);
                    })
                .EndSubCommand()
                .BeginSubCommand("reset")
                    .WithDescription("Reset greedy mesh counters")
                    .HandleWith(_ =>
                    {
                        OptimumDiagnostics.ResetGreedyMesh();
                        api.Logger.Notification("[Optimum] greedy mesh diagnostics reset");
                        return TextCommandResult.Success("Greedy mesh diagnostics reset.");
                    })
                .EndSubCommand()
            .EndSubCommand()
            .BeginSubCommand("profiler")
                .WithDescription(Lang.Get("optimum-cmd-profiler"))
                .WithArgs(parsers.OptionalWord("action"), parsers.OptionalInt("seconds", 10))
                .HandleWith(HandleProfilerCommand)
            .EndSubCommand();
    }

    private OptimumProfilerService GetOrCreateProfilerService() => profilerService ??= new OptimumProfilerService(api);

    private void OnProfilerOpenEvent(string eventName, ref EnumHandling handling, IAttribute data)
    {
        if (api == null) return;
        GetOrCreateProfilerService().OpenUi();
    }

    private void OnProfilerLeaveWorld()
    {
        profilerService?.Dispose();
        profilerService = null;
    }

    public override void Dispose()
    {
        profilerService?.Dispose();
        profilerService = null;
        base.Dispose();
    }

    private TextCommandResult HandleProfilerCommand(TextCommandCallingArgs args)
    {
        string action = (args[0] as string)?.Trim().ToLowerInvariant() ?? "ui";
        int seconds = args[1] is int sec ? sec : 10;

        if (action == "off" || action == "stop")
        {
            profilerService?.StopAll();
            profilerService?.Dispose();
            profilerService = null;
            return TextCommandResult.Success("Optimum profiler stopped and released.");
        }

        OptimumProfilerService svc = GetOrCreateProfilerService();
        switch (action)
        {
            case "":
            case "ui":
                bool uiNow = svc.ToggleUi();
                return TextCommandResult.Success("Optimum profiler UI " + (uiNow ? "opened." : "closed."));
            case "hud":
                bool hudNow = svc.ToggleHud();
                return TextCommandResult.Success("Optimum profiler HUD " + (hudNow ? "shown." : "hidden."));
            case "record":
                return svc.StartRecording(seconds)
                    ? TextCommandResult.Success($"Optimum profiler recording started ({Math.Clamp(seconds, 1, 120)}s).")
                    : TextCommandResult.Error("A profiler recording is already running.");
            case "snapshot":
                string path = svc.ExportSnapshot();
                return path.Length > 0
                    ? TextCommandResult.Success("Optimum profiler snapshot writing to: " + path)
                    : TextCommandResult.Error("Optimum profiler is not running; open the ui or hud first.");
            case "glcounters":
                bool glNow = svc.ToggleGlCounters();
                return TextCommandResult.Success("Optimum profiler GL counters " + (glNow ? "enabled." : "disabled."));
            default:
                return TextCommandResult.Error("Usage: .optimum profiler [ui|hud|record [seconds]|snapshot|glcounters|off]");
        }
    }

    private void LogGameLaunchTaskSummary()
    {
        api.Logger.Notification("[Optimum] " + OptimumDiagnostics.GetGameLaunchTaskSummary());
        string? smokeSpec = Environment.GetEnvironmentVariable("OPTIMUM_PROFILER_SMOKE");
        if (!string.IsNullOrWhiteSpace(smokeSpec))
        {
            api.Event.RegisterCallback(_ => GetOrCreateProfilerService().RunEnvSmokeSpec(smokeSpec), 1200);
        }
    }

    private TextCommandResult DumpChunkBlocks()
    {
        var plr = api.World.Player.Entity;
        var plrPos = plr.Pos.AsBlockPos;
        int chunkSize = GlobalConstants.ChunkSize;
        int cx = plrPos.X / chunkSize;
        int cy = plrPos.Y / chunkSize;
        int cz = plrPos.Z / chunkSize;

        string outDir = Path.Combine(api.DataBasePath, "benchmarks", "chunks");
        Directory.CreateDirectory(outDir);

        string filename = $"chunk_{cx}_{cy}_{cz}.bin";
        string filePath = Path.Combine(outDir, filename);

        int totalBlocks = chunkSize * chunkSize * chunkSize;
        using var fs = new FileStream(filePath, FileMode.Create);
        using var bw = new BinaryWriter(fs);

        // Header: chunk size and position
        bw.Write(chunkSize);
        bw.Write(cx); bw.Write(cy); bw.Write(cz);

        // Per-block data: blockId, drawType, faceCullMode, sideOpaque (packed byte),
        // renderPass, randomDrawOffset, shapeUsesColormap flag, textureSubIds (6 ints)
        int cubeCount = 0;
        int mergeEligible = 0;

        for (int y = 0; y < chunkSize; y++)
        for (int z = 0; z < chunkSize; z++)
        for (int x = 0; x < chunkSize; x++)
        {
            var pos = new BlockPos(cx * chunkSize + x, cy * chunkSize + y, cz * chunkSize + z);
            var block = api.World.BlockAccessor.GetBlock(pos);

            int blockId = block.BlockId;
            byte drawType = (byte)block.DrawType;
            byte faceCullMode = (byte)block.FaceCullMode;
            byte sideOpaquePacked = 0;
            for (int face = 0; face < 6; face++)
                if (block.SideOpaque[face]) sideOpaquePacked |= (byte)(1 << face);
            byte renderPass = (byte)block.RenderPass;
            byte randomDrawOffset = (byte)(System.Convert.ToInt32(block.RandomDrawOffset) != 0 ? 1 : 0);
            bool usesColormap = block.ShapeUsesColormap || block.LoadColorMapAnyway;

            bw.Write(blockId);
            bw.Write(drawType);
            bw.Write(faceCullMode);
            bw.Write(sideOpaquePacked);
            bw.Write(renderPass);
            bw.Write(randomDrawOffset);
            bw.Write(usesColormap);

            if (block.DrawType == EnumDrawType.Cube) cubeCount++;
            if (block.DrawType == EnumDrawType.Cube &&
                faceCullMode == (byte)EnumFaceCullMode.Default &&
                sideOpaquePacked == 0x3F &&
                randomDrawOffset == 0 &&
                !usesColormap)
                mergeEligible++;
        }

        string msg = $"Exported chunk ({cx},{cy},{cz}): {totalBlocks} blocks, {cubeCount} cubes, {mergeEligible} merge-eligible. File: {filename}";
        api.Logger.Notification("[Optimum] " + msg);
        return TextCommandResult.Success(msg);
    }

    private TextCommandResult DumpChiselMeshes()
    {
        var plr = api.World.Player.Entity;
        var plrPos = plr.Pos.AsBlockPos;
        int chunkSize = GlobalConstants.ChunkSize;
        int cx = plrPos.X / chunkSize;
        int cy = plrPos.Y / chunkSize;
        int cz = plrPos.Z / chunkSize;

        string outDir = Path.Combine(api.DataBasePath, "benchmarks", "meshes");
        Directory.CreateDirectory(outDir);
        int exported = 0;
        int beCount = 0;
        int microBlockCount = 0;
        int nullMeshCount = 0;

        for (int lx = 0; lx < chunkSize; lx++)
        for (int ly = 0; ly < chunkSize; ly++)
        for (int lz = 0; lz < chunkSize; lz++)
        {
            var pos = new BlockPos(cx * chunkSize + lx, cy * chunkSize + ly, cz * chunkSize + lz);
            var be = api.World.BlockAccessor.GetBlockEntity(pos);
            if (be == null) continue;
            beCount++;
            // BlockEntityMicroBlock is the BE type for chiseled blocks (in VSSurvivalMod).
            // Check by type name since VSEssentials does not reference VSSurvivalMod.
            var beType = be.GetType();
            bool isMicroBlock = false;
            var t = beType;
            while (t != null)
            {
                if (t.Name == "BlockEntityMicroBlock") { isMicroBlock = true; break; }
                t = t.BaseType;
            }
            if (!isMicroBlock) continue;
            microBlockCount++;

            // Mesh is a public field on BlockEntityMicroBlock.
            var meshField = beType.GetField("Mesh",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            if (meshField == null) continue;
            var mesh = meshField.GetValue(be) as MeshData;
            if (mesh == null || mesh.VerticesCount == 0) { nullMeshCount++; continue; }

            string filename = $"chisel_{pos.X}_{pos.Y}_{pos.Z}.bin";
            string filePath = Path.Combine(outDir, filename);
            using var fs = new FileStream(filePath, FileMode.Create);
            using var bw = new BinaryWriter(fs);

            bw.Write(mesh.VerticesCount);
            bw.Write(mesh.IndicesCount);
            // Positions: xyz floats
            for (int i = 0; i < mesh.VerticesCount; i++)
            {
                bw.Write(mesh.xyz[i * 3]);
                bw.Write(mesh.xyz[i * 3 + 1]);
                bw.Write(mesh.xyz[i * 3 + 2]);
            }
            // Normals: packed int per vertex
            if (mesh.Normals != null)
                for (int i = 0; i < mesh.VerticesCount; i++)
                    bw.Write(mesh.Normals[i]);
            // UVs: uv floats
            if (mesh.Uv != null)
                for (int i = 0; i < mesh.VerticesCount; i++)
                {
                    bw.Write(mesh.Uv[i * 2]);
                    bw.Write(mesh.Uv[i * 2 + 1]);
                }
            // Indices
            for (int i = 0; i < mesh.IndicesCount; i++)
                bw.Write(mesh.Indices[i]);

            exported++;
        }

        string msg = $"Exported {exported} chisel mesh(es) to {outDir} [chunk({cx},{cy},{cz}) blockEntities={beCount} microBlocks={microBlockCount} nullMesh={nullMeshCount}]";
        api.Logger.Notification("[Optimum] " + msg);
        return TextCommandResult.Success(msg);
    }

    public static string GetShaderCompatibilityStatusSummary()
    {
        string status = OptimumConfig.ShaderCompatibilityReportStatus;
        int disabledCount = OptimumConfig.ShaderCompatibilityDisabledFeatures.Count;
        if (status == "clean" && disabledCount > 0)
        {
            return $"clean (disabled_features={disabledCount})";
        }
        return status;
    }

    public static string GetAdaptiveWorkerSummary()
    {
        var ctrl = AdaptiveWorkerController.ActiveInstance;
        if (ctrl == null)
        {
            return "inactive (no controller registered)";
        }
        return $"phase={ctrl.PhaseName}, cap={ctrl.ActiveWorkerCap}, contention={ctrl.ContentionRatio:P1}, chunks={ctrl.TotalChunksGenerated}";
    }

    public static string GetAdaptiveRadiusSummary()
    {
        var ctrl = OptimumAdaptiveRadiusController.ActiveInstance;
        if (ctrl == null)
        {
            if (!OptimumConfig.EffectiveAdaptiveRadiusEnabled)
                return "disabled";
            return $"phase=cold, effective={OptimumConfig.AdaptiveRadiusEffective}";
        }
        return $"phase={ctrl.PhaseName}, effective={ctrl.EffectiveRadius}, smoothedDepth={ctrl.SmoothedQueueDepth:F1}";
    }

    public static string BuildStatus()
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Optimum v{OptimumConfig.Version}");
        foreach (var (name, value) in OptimumConfig.DescribeToggles())
        {
            sb.AppendLine($"  {name}: {value}");
        }
        sb.AppendLine($"  threadpool: {GetThreadPoolMaxThreadsSummary()}");
        sb.AppendLine($"  shader-report: {GetShaderCompatibilityStatusSummary()}");
        sb.AppendLine($"  adaptive-workers: {GetAdaptiveWorkerSummary()}");
        sb.AppendLine($"  adaptive-radius: {GetAdaptiveRadiusSummary()}");
        sb.AppendLine(OptimumCompatibilityGuard.GetPerformanceModsReport());
        sb.AppendLine(OptimumCircuitBreakerRegistry.GetBreakersSummary());
        // Issue #119 follow-up: what the interop protocol agreed with a peer this session, so a
        // field log says whether the negotiation ran and who holds what down.
        sb.AppendLine(VsModInterop.DescribeInterop());
        sb.AppendLine(OptimumDiagnostics.GetCountersSummary());
        sb.AppendLine(OptimumDiagnostics.GetTessellationSummary());
        sb.AppendLine(OptimumDiagnostics.GetChiselLodSummary());
        sb.AppendLine(OptimumDiagnostics.GetAnimBlockSummary());
        sb.AppendLine(OptimumDiagnostics.GetGcPauseSummary());
        sb.AppendLine(OptimumDiagnostics.GetGlReclaimSummary());
        sb.AppendLine(OptimumDiagnostics.GetMeshPoolReclaimSummary());
        sb.AppendLine(OptimumDiagnostics.GetFrontToBackSortSummary());
        sb.AppendLine(OptimumDiagnostics.GetChunkFaceBucketCullSummary());
        sb.AppendLine(OptimumDiagnostics.GetSsaoDepthPositionSummary());
        sb.AppendLine(OptimumDiagnostics.GetShadowFarReuseSummary());
        sb.AppendLine(OptimumDiagnostics.GetDynamicRenderScaleSummary());
        sb.AppendLine(OptimumDiagnostics.GetCommonNatFloatSummary());
        sb.AppendLine(OptimumDiagnostics.GetOpenDoorBakeSummary());
        sb.AppendLine(OptimumDiagnostics.GetFirepitServerTickSummary());
        sb.Append(OptimumDiagnostics.GetGreedyMeshSummary());
        return sb.ToString();
    }

    private void OnLevelFinalizeResetGcPause()
    {
        // Reset once the LevelFinalize frame completes so startup/asset-loading GC bursts do not pollute in-world hitches/max.
        api.Event.RegisterCallback(_ => OptimumDiagnostics.ResetGcPauseDiagnostics(), 0, permittedWhilePaused: true);
    }

    private void OnLevelFinalizeKometReconcile()
    {
        if (!OptimumConfig.KometDetected) return;
        OptimumCompatibilityGuard.ReconcileKometKapi(msg => api.Logger.Notification(msg));
        ReconcileKometInflowYield();
    }

    private static void ReconcileKometInflowYield()
    {
        OptimumConfig.KometAdaptiveChunkInflowEnabled =
            OptimumCompatibilityGuard.IsKometAdaptiveChunkInflowEnabled();
        if (OptimumConfig.KometAdaptiveChunkInflowEnabled && !OptimumCompatibilityGuard.HasKometInteropProvider)
        {
            // Do this before startup diagnostics: status must not briefly claim the radius is
            // active while Komet's inflow brake is already steering the same backlog.
            VsModInterop.TryYield(VsModInterop.FeatureAdaptiveRadius,
                VsModInterop.RequesterLegacyKometFallback, VsModInterop.ReasonKometInflow, out _);
        }
        else
        {
            VsModInterop.Release(VsModInterop.FeatureAdaptiveRadius, VsModInterop.RequesterLegacyKometFallback);
        }
    }

    private static string EscapeChatMarkup(string text)
    {
        return text.Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }

    private static void LogFeatureStatus(ICoreClientAPI api)
    {
        var toggles = OptimumConfig.DescribeToggles();
        int enabled = 0;
        int total = 0;
        foreach (var (name, value) in toggles)
        {
            total++;
            if (value == "True")
                enabled++;
        }
        api.Logger.Notification("[Optimum] Features: {0}/{1} enabled", enabled, total);
        api.Logger.Notification("[Optimum] threadpool: {0}", GetThreadPoolMaxThreadsSummary());

        if (OptimumConfig.RepulsionGateEnabled)
            api.Logger.Debug("[Optimum] Repulsion gate: ON (distance={0})", OptimumConfig.RepulsionDistance);
        if (OptimumConfig.AnimBlockLodEnabled)
            api.Logger.Debug("[Optimum] Animated block LOD: ON (budget={0})", OptimumConfig.AnimBlockLodFrameBudget);
        if (OptimumConfig.WeatherWindThrottleEnabled)
            api.Logger.Debug("[Optimum] Weather wind throttle: ON");
        if (OptimumConfig.ParticleDistanceGateEnabled)
            api.Logger.Debug("[Optimum] Particle distance gate: ON");
        if (OptimumConfig.ChiselLodEnabled)
            api.Logger.Debug("[Optimum] Chisel LOD: ON (distance={0})", OptimumConfig.ChiselLodDistance);
        if (OptimumConfig.GreedyMeshEnabled)
            api.Logger.Debug("[Optimum] Greedy mesh: ON (maxWidth={0})", OptimumConfig.GreedyMeshMaxMergeWidth);
        if (OptimumConfig.OcclusionCullingScaleEnabled)
            api.Logger.Debug("[Optimum] Occlusion culling scale: ON");
        if (OptimumConfig.BfsChunkVisibilityEnabled)
            api.Logger.Debug("[Optimum] BFS chunk visibility: ON");
        if (OptimumConfig.DynamicLightCacheEnabled)
            api.Logger.Debug("[Optimum] Dynamic light cache: ON");
        if (OptimumConfig.EntityLightBatchEnabled)
            api.Logger.Debug("[Optimum] Entity light batch: ON");
        if (OptimumConfig.EntityShaderStateCacheEnabled)
            api.Logger.Debug("[Optimum] Entity shader state cache: ON");
        api.Logger.Debug("[Optimum] God-rays sample limit: {0} ({1})",
            OptimumConfig.GodRaysSampleLimit,
            OptimumConfig.GodRaysSampleCapEnabled ? "cap" : "vanilla");
        if (OptimumConfig.EffectiveMapPageCache)
        {
            string bc7Status = !OptimumConfig.MapPageCacheBc7
                ? "disabled"
                : (OptimumConfig.MapPageCacheBc7Supported ? "supported" : "detected-on-map-open");
            api.Logger.Debug("[Optimum] Map page cache (FastMap): ON (maxLayers={0}, bc7Configured={1}, bc7Status={2})",
                OptimumConfig.MapPageCacheMaxLayers, OptimumConfig.MapPageCacheBc7, bc7Status);
        }
        if (OptimumConfig.EffectiveAdaptiveRadiusEnabled)
            api.Logger.Debug("[Optimum] Adaptive radius: ON");
        else if (OptimumConfig.AdaptiveRadiusEnabled && OptimumConfig.KometAdaptiveChunkInflowEnabled)
            api.Logger.Notification("[Optimum] Adaptive radius disabled while Komet adaptive chunk inflow is active.");
        if (OptimumConfig.RandomTickSliceEnabled)
            api.Logger.Debug("[Optimum] Random tick slice: ON (server-side)");
        if (OptimumConfig.WorldgenWorkStealingEnabled)
            api.Logger.Debug("[Optimum] Worldgen work stealing: SUSPENDED (serial policy pending R1)");
        if (OptimumConfig.ChunkReadPoolEnabled)
            api.Logger.Debug("[Optimum] Chunk read pool: ON (server-side)");
        if (OptimumConfig.EffectiveIndirectDraw)
            api.Logger.Debug("[Optimum] Indirect draw (glMultiDrawElementsIndirect): ON");
        else if (OptimumConfig.IndirectDrawEnabled && !OptimumConfig.IndirectDrawSupported)
            api.Logger.Debug("[Optimum] Indirect draw: REQUESTED but UNSUPPORTED by GPU/driver (fallback: vanilla multi-draw)");
        if (OptimumConfig.ChunkFaceBucketCullEnabled)
            api.Logger.Debug("[Optimum] Chunk face bucket culling: ON");
        if (OptimumConfig.EffectiveDynamicRenderScale)
            api.Logger.Debug("[Optimum] Dynamic render scale: ON (targetFps={0}, minScale={1:F2}, upscaler={2})",
                OptimumConfig.DynamicRenderScaleTargetFps,
                OptimumConfig.DynamicRenderScaleMinScale,
                OptimumConfig.DynamicRenderScaleUpscaler);
        if (OptimumConfig.ReuseCommonNatFloatEnabled)
            api.Logger.Debug("[Optimum] Common NatFloat reuse: ON");
        if (OptimumConfig.BakeOpenDoorsEnabled)
            api.Logger.Debug("[Optimum] Open door static mesh bake: ON");
        if (OptimumConfig.FirepitIdleServerTickEnabled)
            api.Logger.Debug("[Optimum] Firepit idle server tick pause: ON");

        if (OptimumConfig.OptiTimeDetected)
            api.Logger.Notification(OptimumCompatibilityGuard.GetOptiTimeAdvisoryText());
        if (OptimumConfig.TungstenDetected)
            api.Logger.Notification("[Optimum] Tungsten mod detected: server-side optimizations active.");
        if (OptimumConfig.SynergyDetected)
            api.Logger.Notification("[Optimum] Synergy mod detected: client-server synchronization active.");
    }

    private static string GetThreadPoolMaxThreadsSummary()
    {
        System.Threading.ThreadPool.GetMaxThreads(out int workerThreads, out int completionPortThreads);
        string summary = $"workerMax={workerThreads} ioMax={completionPortThreads}";

        // The runtime donor may compile against the vanilla API, where these Optimum-only
        // telemetry properties do not exist. Read them by reflection when the patched API is present.
        var threadPoolType = typeof(TyronThreadPool);
        var resultProperty = threadPoolType.GetProperty("SetMaxThreadsResult");
        var workerBeforeProperty = threadPoolType.GetProperty("SetMaxThreadsWorkerBefore");
        var workerAfterProperty = threadPoolType.GetProperty("SetMaxThreadsWorkerAfter");
        var ioBeforeProperty = threadPoolType.GetProperty("SetMaxThreadsIoBefore");
        var ioAfterProperty = threadPoolType.GetProperty("SetMaxThreadsIoAfter");

        if (resultProperty is not null && workerBeforeProperty is not null && workerAfterProperty is not null
            && ioBeforeProperty is not null && ioAfterProperty is not null)
        {
            summary += $" setMaxThreads={resultProperty.GetValue(null)?.ToString()?.ToLowerInvariant()}"
                + $" worker={workerBeforeProperty.GetValue(null)}->{workerAfterProperty.GetValue(null)}"
                + $" io={ioBeforeProperty.GetValue(null)}->{ioAfterProperty.GetValue(null)}";
        }

        return summary;
    }

    private void OnUserFeedbackCollect(string eventName, ref EnumHandling handling, IAttribute data)
    {
        if (data is not ITreeAttribute root)
        {
            return;
        }

        try
        {
            PopulateUserFeedbackContext(root);
        }
        catch (Exception ex)
        {
            api?.Logger?.Warning("[Optimum] Failed to populate UserFeedback context: {0}", ex.Message);
        }
    }

    private void OnUserFeedbackSent(string eventName, ref EnumHandling handling, IAttribute data)
    {
        if (data is not ITreeAttribute sent)
        {
            return;
        }

        string modId = sent.GetString("modid");
        if (!string.Equals(modId, "optimum", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string kind = sent.GetString("kind");
        string target = sent.GetString("destination");
        api?.Logger?.Notification("[Optimum] UserFeedback report submitted (kind={0}, destination={1})",
            string.IsNullOrEmpty(kind) ? "unknown" : kind,
            string.IsNullOrEmpty(target) ? "unknown" : target);
    }

    public static void PopulateUserFeedbackContext(ITreeAttribute root)
    {
        if (root == null)
        {
            return;
        }

        ITreeAttribute opt = root.GetOrAddTreeAttribute("optimum");
        opt.SetString("version", OptimumConfig.Version);

        string configuredBackend = OptimumConfig.GuiGpuRenderRequested
            ? OptimumConfig.GuiRenderBackendSkiaGpu
            : OptimumConfig.GuiSkiaCpuRequested
                ? OptimumConfig.GuiRenderBackendSkiaCpu
                : OptimumConfig.GuiRenderBackendCairo;
        string effectiveBackend = OptimumConfig.EffectiveGuiGpuRender
            ? OptimumConfig.GuiRenderBackendSkiaGpu
            : OptimumConfig.GuiSkiaCpuRequested
                ? OptimumConfig.GuiRenderBackendSkiaCpu
                : OptimumConfig.GuiRenderBackendCairo;

        opt.SetString("guiBackendConfigured", configuredBackend);
        opt.SetString("guiBackendEffective", effectiveBackend);
        opt.SetBool("guiGpuProbePassed", OptimumConfig.EffectiveGuiGpuRender);
        opt.SetFloat("renderScale", OptimumConfig.EffectiveRenderScale);
        opt.SetFloat("fsrSharpness", OptimumConfig.FsrSharpness);
        opt.SetBool("dynamicRenderScale", OptimumConfig.EffectiveDynamicRenderScale);

        ITreeAttribute togglesTree = opt.GetOrAddTreeAttribute("toggles");
        foreach (var (name, value) in OptimumConfig.DescribeToggles())
        {
            togglesTree.SetString(name, SanitizeTreeString(value));
        }

        opt.SetString("ecosystemMods", SanitizeTreeString(OptimumCompatibilityGuard.GetPerformanceModsSummary()));
        opt.SetString("interop", SanitizeTreeString(VsModInterop.DescribeInterop()));
        opt.SetString("shaderCompat", SanitizeTreeString(GetShaderCompatibilityStatusSummary()));
        opt.SetString("threadPool", SanitizeTreeString(GetThreadPoolMaxThreadsSummary()));
        opt.SetString("adaptiveWorkers", SanitizeTreeString(GetAdaptiveWorkerSummary()));
        opt.SetString("adaptiveRadius", SanitizeTreeString(GetAdaptiveRadiusSummary()));
        opt.SetString("counters", SanitizeTreeString(OptimumDiagnostics.GetCountersSummary()));
        opt.SetString("breakers", SanitizeTreeString(OptimumCircuitBreakerRegistry.GetBreakersSummary()));
    }

    // StringAttribute.ToJsonToken() wraps values verbatim without JSON escaping,
    // so collapse line breaks and neutralize quotes/backslashes/control chars.
    private static string SanitizeTreeString(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        bool pendingSeparator = false;
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            if (ch == '\r' || ch == '\n')
            {
                pendingSeparator = sb.Length > 0;
                continue;
            }
            if (char.IsControl(ch))
            {
                continue;
            }
            if (pendingSeparator)
            {
                if (ch == ' ' || ch == '\t')
                {
                    continue;
                }
                sb.Append("; ");
                pendingSeparator = false;
            }
            if (ch == '"')
            {
                sb.Append('\'');
            }
            else if (ch == '\\')
            {
                sb.Append('/');
            }
            else
            {
                sb.Append(ch);
            }
        }
        return sb.ToString().Trim();
    }
}
