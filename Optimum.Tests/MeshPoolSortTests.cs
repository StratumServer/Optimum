using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Mono.Cecil;
using OpenTK.Graphics.OpenGL;
using OpenTK.Windowing.Common;
using OpenTK.Windowing.Desktop;
using OpenTK.Windowing.GraphicsLibraryFramework;
using Optimum.Patcher;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Xunit;

namespace Optimum.Tests;

[Collection("OptimumConfig")]
public sealed class MeshPoolSortTests
{
    public class InterceptorProxy : DispatchProxy
    {
        internal System.Func<MethodInfo, object?[]?, object?> Handler = (_, _) => null;

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            return targetMethod == null ? null : Handler(targetMethod, args);
        }
    }

    private sealed class SortMeshRef : MeshRef
    {
        public int PoolTag;
        public override bool Initialized => !Disposed;
    }

    private sealed class RecordedDrawCall
    {
        public int PoolTag;
        public int[] Starts = Array.Empty<int>();
        public int[] Sizes = Array.Empty<int>();
    }

    private sealed class SortTestHarness
    {
        private int nextTag;
        internal readonly List<RecordedDrawCall> DrawCalls = new();
        internal readonly List<SortMeshRef> CreatedMeshRefs = new();
        internal readonly ICoreClientAPI Api;

        public SortTestHarness()
        {
            var shader = CreateProxy<IShaderProgram>((_, _) => null);
            var logger = CreateProxy<ILogger>((_, _) => null);
            var world = CreateProxy<IClientWorldAccessor>((method, _) => method.Name switch
            {
                "get_Logger" => logger,
                "TryGetMiniDimension" => false,
                _ => null,
            });

            var render = CreateProxy<IRenderAPI>((method, args) =>
            {
                switch (method.Name)
                {
                    case "get_UseSSBOs":
                        return false;
                    case "get_CurrentActiveShader":
                        return shader;
                    case "AllocateEmptyMesh":
                    {
                        var mr = new SortMeshRef { PoolTag = nextTag++ };
                        CreatedMeshRefs.Add(mr);
                        return mr;
                    }
                    case "RenderMesh":
                    {
                        if (args != null && args.Length >= 4 && args[0] is SortMeshRef mr && args[1] is int[] starts && args[2] is int[] sizes)
                        {
                            int groupCount = (int)args[3]!;
                            var startCopy = new int[groupCount];
                            var sizeCopy = new int[groupCount];
                            for (int i = 0; i < groupCount; i++)
                            {
                                startCopy[i] = starts[i * 2];
                                sizeCopy[i] = sizes[i];
                            }
                            DrawCalls.Add(new RecordedDrawCall
                            {
                                PoolTag = mr.PoolTag,
                                Starts = startCopy,
                                Sizes = sizeCopy,
                            });
                        }
                        return null;
                    }
                    case "DeleteMesh":
                        if (args![0] is MeshRef mrDel) mrDel.Dispose();
                        return null;
                    default:
                        return null;
                }
            });

            Api = CreateProxy<ICoreClientAPI>((method, _) => method.Name switch
            {
                "get_Render" => render,
                "get_World" => world,
                "get_Logger" => logger,
                _ => null,
            });
        }

        private static T CreateProxy<T>(System.Func<MethodInfo, object?[]?, object?> handler) where T : class
        {
            var proxy = DispatchProxy.Create<T, InterceptorProxy>();
            ((InterceptorProxy)(object)proxy).Handler = handler;
            return proxy;
        }
    }

    private static MeshData CreateTestMesh(int vertices, int indices)
    {
        var mesh = new MeshData(vertices, indices, withNormals: false, withUv: true, withRgba: true, withFlags: true);
        mesh.VerticesCount = vertices;
        mesh.IndicesCount = indices;
        return mesh;
    }

    private static FrustumCulling CreateOpenFrustum(double viewDistance = 2000d)
    {
        var fc = new FrustumCulling();
        fc.UpdateViewDistance((int)viewDistance);
        fc.lod0BiasSq = 0;
        fc.lod2BiasSq = double.MaxValue;
        fc.shadowRangeX = viewDistance;
        fc.shadowRangeZ = viewDistance;

        // Wide orthographic frustum enclosing [-5000..5000]^3 around origin
        double[] proj = Mat4d.Create();
        Mat4d.Ortho(proj, -5000, 5000, -5000, 5000, -5000, 5000);
        double[] cam = Mat4d.Create();
        fc.CalcFrustumEquations(new BlockPos(0, 0, 0), proj, cam);
        return fc;
    }

    private static ModelDataPoolLocation AddChunk(
        MeshDataPoolManager manager,
        int originX,
        int originY,
        int originZ,
        float sphereX,
        float sphereY,
        float sphereZ,
        int verts = 16,
        int indices = 24,
        int dim = 0)
    {
        var origin = new Vec3i(originX, originY, originZ);
        var sphere = new Sphere(sphereX, sphereY, sphereZ, 16f, 16f, 16f);
        var loc = manager.AddModel(CreateTestMesh(verts, indices), origin, dim, sphere);
        Assert.NotNull(loc);
        loc.CullVisible = new Bools(true, true);
        loc.LodLevel = 1;
        return loc;
    }

    [Fact]
    public void Render_SortsPoolsAndSpansFrontToBack_WithoutMutatingPoolsList_OrAllocating()
    {
        bool origSort = OptimumConfig.FrontToBackChunkSortEnabled;
        OptimumDiagnostics.ResetAllCounters();
        try
        {
            OptimumConfig.FrontToBackChunkSortEnabled = true;
            var harness = new SortTestHarness();
            var master = new MeshDataPoolMasterManager(harness.Api);
            var frustum = CreateOpenFrustum();
            var manager = new MeshDataPoolManager(master, frustum, harness.Api, 1024, 1536, 64);

            // 4 separate pools (>5000 blocks apart on different Z bands) added OUT OF distance order:
            // Pool 0 @ 500m, Pool 1 @ 200m, Pool 2 @ 40m, Pool 3 @ 120m.
            // Within Pool 2 (40m pool), add chunks far-to-near (80m, 40m, 60m) to test span sorting too.
            var p0a = AddChunk(manager, 0, 0, 0, 500, 0, 0);
            var p0b = AddChunk(manager, 0, 0, 0, 460, 0, 0);
            var p1a = AddChunk(manager, 6000, 0, 0, 200, 0, 0);
            var p1b = AddChunk(manager, 6000, 0, 0, 240, 0, 0);
            var p2a = AddChunk(manager, 12000, 0, 0, 80, 0, 0);
            var p2b = AddChunk(manager, 12000, 0, 0, 40, 0, 0);
            var p2c = AddChunk(manager, 12000, 0, 0, 60, 0, 0);
            var p3a = AddChunk(manager, 18000, 0, 0, 120, 0, 0);
            var p3b = AddChunk(manager, 18000, 0, 0, 150, 0, 0);

            var camera = new Vec3d(0, 0, 0);
            var poolsField = typeof(MeshDataPoolManager).GetField("pools", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var poolsList = (List<MeshDataPool>)poolsField.GetValue(manager)!;
            var originalPoolRefs = poolsList.ToArray();

            // 1. Inside opaque pass: expects Pool order [2 (40m), 3 (120m), 1 (200m), 0 (460m)]
            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                manager.Render(camera, "origin", EnumFrustumCullMode.CullNormal);
            }

            Assert.Equal(4, harness.DrawCalls.Count);
            Assert.Equal(new[] { 2, 3, 1, 0 }, harness.DrawCalls.Select(d => d.PoolTag).ToArray());

            // Within Pool 2, spans were added at [80m (start=0), 40m (start=96), 60m (start=192)].
            // Front-to-back sort MUST emit [40m (96), 60m (192), 80m (0)].
            Assert.Equal(new[] { p2b.IndicesStart * 4, p2c.IndicesStart * 4, p2a.IndicesStart * 4 }, harness.DrawCalls[0].Starts);
            // Within Pool 3: [120m, 150m]
            Assert.Equal(new[] { p3a.IndicesStart * 4, p3b.IndicesStart * 4 }, harness.DrawCalls[1].Starts);
            // Within Pool 1: [200m, 240m]
            Assert.Equal(new[] { p1a.IndicesStart * 4, p1b.IndicesStart * 4 }, harness.DrawCalls[2].Starts);
            // Within Pool 0: [460m, 500m]
            Assert.Equal(new[] { p0b.IndicesStart * 4, p0a.IndicesStart * 4 }, harness.DrawCalls[3].Starts);

            // Underlying manager.pools MUST keep its exact original order (warm pool invariant!).
            Assert.Equal(originalPoolRefs, poolsList.ToArray());
            Assert.True(OptimumDiagnostics.ChunkSortPoolsOrdered >= 4);
            Assert.True(OptimumDiagnostics.ChunkSortSpansSorted >= 9);

            // 2. Outside opaque pass (simulating BlendNoCull / Decor / RenderOIT) OR shadow mode -> original order + contiguous coalescing
            harness.DrawCalls.Clear();
            manager.Render(camera, "origin", EnumFrustumCullMode.CullNormal);
            Assert.Equal(new[] { 0, 1, 2, 3 }, harness.DrawCalls.Select(d => d.PoolTag).ToArray());
            Assert.Equal(new[] { p2a.IndicesStart * 4 }, harness.DrawCalls[2].Starts);
            Assert.Equal(new[] { 72 }, harness.DrawCalls[2].Sizes);

            harness.DrawCalls.Clear();
            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                manager.Render(camera, "origin", EnumFrustumCullMode.CullInstantShadowPassNear);
            }
            Assert.Equal(new[] { 0, 1, 2, 3 }, harness.DrawCalls.Select(d => d.PoolTag).ToArray());

            // 3. Toggle disabled -> original order
            OptimumConfig.FrontToBackChunkSortEnabled = false;
            harness.DrawCalls.Clear();
            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                manager.Render(camera, "origin", EnumFrustumCullMode.CullNormal);
            }
            Assert.Equal(new[] { 0, 1, 2, 3 }, harness.DrawCalls.Select(d => d.PoolTag).ToArray());

            // 4. Zero heap allocation check across 100 steady pool sort + FrustumCull passes (avoids mock DispatchProxy boxing noise)
            OptimumConfig.FrontToBackChunkSortEnabled = true;
            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                _ = OptimumMeshPoolSort.GetSortedPoolIndices(poolsList, poolsList.Count, camera);
                poolsList[2].FrustumCull(frustum, EnumFrustumCullMode.CullNormal);
                OptimumMeshPoolSort.ClearRenderCameraPosition();

                long beforeAlloc = GC.GetAllocatedBytesForCurrentThread();
                for (int i = 0; i < 100; i++)
                {
                    int[]? sorted = OptimumMeshPoolSort.GetSortedPoolIndices(poolsList, poolsList.Count, camera);
                    for (int k = 0; k < poolsList.Count; k++)
                    {
                        poolsList[sorted![k]].FrustumCull(frustum, EnumFrustumCullMode.CullNormal);
                    }
                    OptimumMeshPoolSort.ClearRenderCameraPosition();
                }
                long allocated = GC.GetAllocatedBytesForCurrentThread() - beforeAlloc;
                Assert.Equal(0L, allocated);
            }

            master.DisposeAllPools(harness.Api);
        }
        finally
        {
            OptimumConfig.FrontToBackChunkSortEnabled = origSort;
        }
    }

    [Fact]
    public void SinglePoolOverlappingAabb_And_MiniDimensionFallbackWorkCleanly()
    {
        bool origSort = OptimumConfig.FrontToBackChunkSortEnabled;
        try
        {
            OptimumConfig.FrontToBackChunkSortEnabled = true;
            var harness = new SortTestHarness();
            var master = new MeshDataPoolMasterManager(harness.Api);
            var frustum = CreateOpenFrustum();
            var manager = new MeshDataPoolManager(master, frustum, harness.Api, 1024, 1536, 64);

            // Single pool holding 6 staggered chunks added in arbitrary order -> spans MUST sort front-to-back even when pools.Count == 1
            var c1 = AddChunk(manager, 0, 0, 0, 300, 0, 0);
            var c2 = AddChunk(manager, 0, 0, 0, 50, 0, 0);
            var c3 = AddChunk(manager, 0, 0, 0, 180, 0, 0);
            var c4 = AddChunk(manager, 0, 0, 0, 10, 0, 0);

            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                manager.Render(new Vec3d(0, 0, 0), "origin", EnumFrustumCullMode.CullNormal);
            }

            Assert.Single(harness.DrawCalls);
            Assert.Equal(
                new[] { c4.IndicesStart * 4, c2.IndicesStart * 4, c3.IndicesStart * 4, c1.IndicesStart * 4 },
                harness.DrawCalls[0].Starts);

            // Now add a second pool far away whose poolOrigin is far from chunk spheres, then test tight AABB cache refresh
            var farChunk = AddChunk(manager, 6000, 0, 0, 1000, 0, 0);
            // Add a very close chunk inside Pool 1 while camera is at (950, 0, 0) -> Pool 1 AABB encloses camera (distSq == 0)
            var closeInPool1 = AddChunk(manager, 6000, 0, 0, 955, 0, 0);

            harness.DrawCalls.Clear();
            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                manager.Render(new Vec3d(950, 0, 0), "origin", EnumFrustumCullMode.CullNormal);
            }

            // Pool 1 encloses (950, 0, 0) so Pool 1 MUST render before Pool 0!
            Assert.Equal(new[] { 1, 0 }, harness.DrawCalls.Select(d => d.PoolTag).ToArray());

            // Remove close chunk from Pool 1 and add an even farther chunk -> cached tight AABB MUST invalidate!
            master.RemoveDataPoolLocations(new[] { closeInPool1 });
            var fartherInPool1 = AddChunk(manager, 6000, 0, 0, 1100, 0, 0);
            harness.DrawCalls.Clear();
            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                // Move camera near Pool 0's 300m chunk -> Pool 0 now wins cleanly over Pool 1!
                manager.Render(new Vec3d(295, 0, 0), "origin", EnumFrustumCullMode.CullNormal);
            }
            Assert.Equal(new[] { 0, 1 }, harness.DrawCalls.Select(d => d.PoolTag).ToArray());
            _ = farChunk;
            _ = fartherInPool1;

            // MiniDimension pool (dimension 1) with null TryGetMiniDimension must not crash
            AddChunk(manager, 20, 0, 20, 20, 0, 20, dim: Dimensions.MiniDimensions);
            harness.DrawCalls.Clear();
            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                manager.Render(new Vec3d(0, 0, 0), "origin", EnumFrustumCullMode.CullNormal);
            }
            Assert.Equal(2, harness.DrawCalls.Count);

            master.DisposeAllPools(harness.Api);
        }
        finally
        {
            OptimumConfig.FrontToBackChunkSortEnabled = origSort;
        }
    }

    [Fact]
    public void ConfigDiagnosticsAndChunkRendererOpaqueBoundariesMatchDesign()
    {
        OptimumDiagnostics.ResetAllCounters();
        Assert.False(new OptimumConfigData().FrontToBackChunkSort);
        Assert.Contains(OptimumConfig.DescribeToggles(), entry => entry.Name == nameof(OptimumConfigData.FrontToBackChunkSort));

        OptimumDiagnostics.RecordChunkDrawSort(3, 42);
        string summary = OptimumDiagnostics.GetFrontToBackSortSummary();
        Assert.Contains("calls=1", summary);
        Assert.Contains("poolsOrdered=3", summary);
        Assert.Contains("spansSorted=42", summary);

        string statusCs = File.ReadAllText(PatchReader.FindRepositoryFile("sources/VSEssentials/Systems/OptimumStatus.cs"));
        Assert.Contains("GetFrontToBackSortSummary()", statusCs);

        string chunkRendererCs = File.ReadAllText(PatchReader.FindRepositoryFile("build/VintagestoryLib/Vintagestory.Client.NoObf/ChunkRenderer.cs"));
        Assert.Contains("OptimumMeshPoolSort.SetOpaqueEarlyZPass(true);", chunkRendererCs);
        Assert.Contains("OptimumMeshPoolSort.SetOpaqueEarlyZPass(false);", chunkRendererCs);

        int idxEnable0 = chunkRendererCs.IndexOf("OptimumMeshPoolSort.SetOpaqueEarlyZPass(true);", StringComparison.Ordinal);
        int idxPass0 = chunkRendererCs.IndexOf("poolsByRenderPass[0][i].Render", idxEnable0, StringComparison.Ordinal);
        int idxPass5 = chunkRendererCs.IndexOf("poolsByRenderPass[5][j].Render", idxPass0, StringComparison.Ordinal);
        int idxDisableForBlend = chunkRendererCs.IndexOf("OptimumMeshPoolSort.SetOpaqueEarlyZPass(false);", idxPass5, StringComparison.Ordinal);
        int idxPass2 = chunkRendererCs.IndexOf("poolsByRenderPass[2][k].Render", idxDisableForBlend, StringComparison.Ordinal);
        int idxEnable1 = chunkRendererCs.IndexOf("OptimumMeshPoolSort.SetOpaqueEarlyZPass(true);", idxPass2, StringComparison.Ordinal);
        int idxPass1 = chunkRendererCs.IndexOf("poolsByRenderPass[1][l].Render", idxEnable1, StringComparison.Ordinal);
        int idxFinallyDisable = chunkRendererCs.IndexOf("OptimumMeshPoolSort.SetOpaqueEarlyZPass(false);", idxPass1, StringComparison.Ordinal);
        int idxPass8 = chunkRendererCs.IndexOf("poolsByRenderPass[8][m].Render", idxFinallyDisable, StringComparison.Ordinal);

        Assert.True(idxEnable0 > 0 && idxEnable0 < idxPass0 && idxPass0 < idxPass5 && idxPass5 < idxDisableForBlend);
        Assert.True(idxDisableForBlend < idxPass2 && idxPass2 < idxEnable1 && idxEnable1 < idxPass1 && idxPass1 < idxFinallyDisable && idxFinallyDisable < idxPass8);
    }

    [Fact]
    public void ApiPatcher_ShipsValidIlAndSortsPatchedVanillaApi()
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string vanillaApiPath = PatchReader.FindRepositoryFile(".vanilla/win-x64/runtime-donors/VintagestoryAPI.dll");
        string contractsPath = PatchReader.FindRepositoryFile($"bin/{configuration}/net10.0/Optimum.Api.Contracts.dll");
        if (!File.Exists(vanillaApiPath) || !File.Exists(contractsPath))
        {
            return;
        }

        using var vanilla = AssemblyDefinition.ReadAssembly(vanillaApiPath);
        using var contracts = AssemblyDefinition.ReadAssembly(contractsPath);

        int applied = ApiPatcher.PatchMeshDataPoolSort(vanilla.MainModule, contracts.MainModule);
        Assert.Equal(2, applied);
        Assert.Equal(2, ApiPatcher.PatchMeshDataPoolSort(vanilla.MainModule, contracts.MainModule));

        string tempDir = Path.Combine(AppContext.BaseDirectory, "meshpool-sort-patch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string patchedApiPath = Path.Combine(tempDir, "VintagestoryAPI-patched.dll");
        try
        {
            Assert.True(ApiPatcher.Patch(vanillaApiPath, contractsPath, patchedApiPath));
            using var patchedDef = AssemblyDefinition.ReadAssembly(patchedApiPath);
            Assert.Empty(IlStackVerifier.VerifyModule(patchedDef.MainModule));
            Assert.Empty(SelfConsistencyVerifier.VerifySelfReferences(patchedDef.MainModule));

            var alc = new PatchedSortLoadContext(patchedApiPath, contractsPath);
            Assembly patchedApi = alc.LoadFromStream(new MemoryStream(File.ReadAllBytes(patchedApiPath)));
            Assembly patchedContracts = alc.LoadFromStream(new MemoryStream(File.ReadAllBytes(contractsPath)));
            VerifyPatchedVanillaSort(patchedApi, patchedContracts);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void PoolCullState_UpdatesFlaggedClearsOnCull_AndInvalidatesOnMiddleReplacement()
    {
        bool origSort = OptimumConfig.FrontToBackChunkSortEnabled;
        OptimumDiagnostics.ResetSimdFrustumCounters();
        try
        {
            OptimumConfig.FrontToBackChunkSortEnabled = true;
            var harness = new SortTestHarness();
            var master = new MeshDataPoolMasterManager(harness.Api);
            var frustum = CreateOpenFrustum(5000);
            var manager = new MeshDataPoolManager(master, frustum, harness.Api, 1024, 1536, 64);

            var cFirst = AddChunk(manager, 0, 0, 0, 100, 0, 0);
            var cMid = AddChunk(manager, 0, 0, 0, 200, 0, 0);
            var cLast = AddChunk(manager, 0, 0, 0, 300, 0, 0);

            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                manager.Render(new Vec3d(0, 0, 0), "origin", EnumFrustumCullMode.CullNormal);
            }

            Assert.True(cFirst.FrustumVisible);
            Assert.True(cMid.FrustumVisible);
            Assert.True(cLast.FrustumVisible);

            // Replace middle location while keeping Count == 3, First == cFirst, Last == cLast.
            // PoolCullState must detect Mid/UsedVertices change and recompute pool bounds & CullData.
            master.RemoveDataPoolLocations(new[] { cMid });
            var cMidReplacement = AddChunk(manager, 0, 0, 0, 50, 0, 0);

            harness.DrawCalls.Clear();
            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                manager.Render(new Vec3d(0, 0, 0), "origin", EnumFrustumCullMode.CullNormal);
            }

            // Nearest chunk in Pool 0 is now cMidReplacement (50m) before cFirst (100m) and cLast (300m).
            Assert.Single(harness.DrawCalls);
            Assert.Equal(new[] { cMidReplacement.IndicesStart * 4, cFirst.IndicesStart * 4, cLast.IndicesStart * 4 }, harness.DrawCalls[0].Starts);
            Assert.True(cMidReplacement.FrustumVisible);

            // Shrink ViewDistance to minimum (32m) -> all chunks (50m, 100m, 300m) are out of range and flagged must clear!
            frustum.UpdateViewDistance(1);
            harness.DrawCalls.Clear();
            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                manager.Render(new Vec3d(0, 0, 0), "origin", EnumFrustumCullMode.CullNormal);
            }

            Assert.Empty(harness.DrawCalls);
            Assert.False(cFirst.FrustumVisible);
            Assert.False(cMidReplacement.FrustumVisible);
            Assert.False(cLast.FrustumVisible);

            // Verify CullInstant and CullInstantShadowPassNear coalesce contiguous [cLast, cMidReplacement] while keeping [cFirst] separate.
            frustum.UpdateViewDistance(5000);
            frustum.shadowRangeX = 1000;
            frustum.shadowRangeZ = 1000;
            harness.DrawCalls.Clear();
            manager.Render(new Vec3d(0, 0, 0), "origin", EnumFrustumCullMode.CullInstant);
            Assert.Single(harness.DrawCalls);
            Assert.Equal(2, harness.DrawCalls[0].Starts.Length);
            Assert.Equal(new[] { 24, 48 }, harness.DrawCalls[0].Sizes);

            harness.DrawCalls.Clear();
            manager.Render(new Vec3d(0, 0, 0), "origin", EnumFrustumCullMode.CullInstantShadowPassNear);
            Assert.Single(harness.DrawCalls);
            Assert.Equal(2, harness.DrawCalls[0].Starts.Length);
            Assert.Equal(new[] { 24, 48 }, harness.DrawCalls[0].Sizes);

            master.DisposeAllPools(harness.Api);
        }
        finally
        {
            OptimumConfig.FrontToBackChunkSortEnabled = origSort;
        }
    }

    [Fact]
    public void PalindromicLodOrder_CoalescesAdjacentLodSpansPerChunk_WhilePreservingChunkFrontToBackOrder()
    {
        bool origSort = OptimumConfig.FrontToBackChunkSortEnabled;
        try
        {
            OptimumConfig.FrontToBackChunkSortEnabled = true;
            var harness = new SortTestHarness();
            var master = new MeshDataPoolMasterManager(harness.Api);
            var frustum = CreateOpenFrustum(5000);
            var manager = new MeshDataPoolManager(master, frustum, harness.Api, 1024, 1536, 64);

            // Chunk Far (200m) and Chunk Near (50m) uploaded consecutively inside the same pool.
            // Each chunk uploads 8 palindromic LOD slots sharing the same chunk sphere:
            // center: [Lod3(Lod2Far), Lod0, Lod2(NotLod2Far), Lod1]
            // edge:   [Lod1, Lod2(NotLod2Far), Lod0, Lod3(Lod2Far)]
            // Notice center.Lod1 and edge.Lod1 become physically contiguous in pool memory!
            int[] centerOrder = { 3, 0, 2, 1 };
            int[] edgeOrder = { 1, 2, 0, 3 };

            var farLocs = new List<ModelDataPoolLocation>();
            foreach (int lod in centerOrder)
            {
                var loc = AddChunk(manager, 0, 0, 0, 200, 0, 0);
                loc.LodLevel = lod;
                farLocs.Add(loc);
            }
            foreach (int lod in edgeOrder)
            {
                var loc = AddChunk(manager, 0, 0, 0, 200, 0, 0);
                loc.LodLevel = lod;
                farLocs.Add(loc);
            }

            var nearLocs = new List<ModelDataPoolLocation>();
            foreach (int lod in centerOrder)
            {
                var loc = AddChunk(manager, 0, 0, 0, 50, 0, 0);
                loc.LodLevel = lod;
                nearLocs.Add(loc);
            }
            foreach (int lod in edgeOrder)
            {
                var loc = AddChunk(manager, 0, 0, 0, 50, 0, 0);
                loc.LodLevel = lod;
                nearLocs.Add(loc);
            }

            // Force Far (200m) to show only Lod2 + Lod1 (center.Lod2, center.Lod1, edge.Lod1, edge.Lod2 = 4 adjacent spans!),
            // and Near (50m) to show Lod1 only (center.Lod1, edge.Lod1 = 2 adjacent spans!).
            // Note: farLocs[3], farLocs[4] are center.Lod1 and edge.Lod1; farLocs[2], farLocs[5] are Lod2.
            foreach (var loc in farLocs) loc.CullVisible = new Bools(loc.LodLevel == 1 || loc.LodLevel == 2, true);
            foreach (var loc in nearLocs) loc.CullVisible = new Bools(loc.LodLevel == 1, true);

            // Set ModelDataPoolLocation.VisibleBufIndex = 0 via CullVisible[0].
            ModelDataPoolLocation.VisibleBufIndex = 0;

            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                manager.Render(new Vec3d(0, 0, 0), "origin", EnumFrustumCullMode.CullNormal);
            }

            Assert.Single(harness.DrawCalls);
            // Near (50m) MUST stay strictly before Far (200m), AND each chunk's adjacent visible LOD spans
            // coalesce into ONE span per chunk -> 2 total spans instead of 6!
            Assert.Equal(2, harness.DrawCalls[0].Starts.Length);
            Assert.Equal(new[] { nearLocs[3].IndicesStart * 4, farLocs[2].IndicesStart * 4 }, harness.DrawCalls[0].Starts);
            Assert.Equal(new[] { 48, 96 }, harness.DrawCalls[0].Sizes);

            // Verify CullInstantShadowPassNear and SetFullyVisible also coalesce contiguous spans cleanly.
            harness.DrawCalls.Clear();
            manager.Render(new Vec3d(0, 0, 0), "origin", EnumFrustumCullMode.CullInstantShadowPassNear);
            Assert.Single(harness.DrawCalls);
            Assert.Equal(2, harness.DrawCalls[0].Starts.Length);
            Assert.Equal(new[] { farLocs[2].IndicesStart * 4, nearLocs[3].IndicesStart * 4 }, harness.DrawCalls[0].Starts);
            Assert.Equal(new[] { 96, 48 }, harness.DrawCalls[0].Sizes);

            var poolsField = typeof(MeshDataPoolManager).GetField("pools", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var pool = ((List<MeshDataPool>)poolsField.GetValue(manager)!)[0];
            pool.SetFullyVisible();
            Assert.Equal(1, pool.indicesGroupsCount);
            Assert.Equal(16 * 24, pool.indicesSizes[0]);

            master.DisposeAllPools(harness.Api);
        }
        finally
        {
            OptimumConfig.FrontToBackChunkSortEnabled = origSort;
        }
    }

    [Fact]
    public void TesselatedChunkPart_PatchedIl_UsesPalindromicCenterAndEdgeLodUploadOrder()
    {
        string repoRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(PatchReader.FindRepositoryFile("Optimum.Tests/Optimum.Tests.csproj"))!, ".."));
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string? tempPatchedPath = null;
        try
        {
            string? patchedLibPath = new[] { configuration, "Release", "Debug" }
                .Distinct()
                .Select(cfg => Path.Combine(repoRoot, "build", "VintagestoryLib", "bin", cfg, "net10.0", "VintagestoryLib-patched.dll"))
                .FirstOrDefault(File.Exists);

            if (patchedLibPath == null)
            {
                string? compiledLibPath = new[] { configuration, "Release", "Debug" }
                    .Distinct()
                    .Select(cfg => Path.Combine(repoRoot, "build", "VintagestoryLib", "bin", cfg, "net10.0", "VintagestoryLib.dll"))
                    .FirstOrDefault(File.Exists);
                string? vanillaLibPath = new[]
                    {
                        Path.Combine(repoRoot, ".vanilla", "linux-x64", "vintagestory", "VintagestoryLib.vanilla.dll"),
                        Path.Combine(repoRoot, ".vanilla", "win-x64", "vintagestory", "VintagestoryLib.vanilla.dll"),
                    }
                    .FirstOrDefault(File.Exists);

                if (compiledLibPath == null || vanillaLibPath == null)
                {
                    return;
                }

                tempPatchedPath = Path.Combine(Path.GetTempPath(), $"optimum-lod-patched-{Guid.NewGuid():N}.dll");
                Assert.Equal(0, Optimum.Patcher.Program.Run(new[] { vanillaLibPath, compiledLibPath, tempPatchedPath }));
                patchedLibPath = tempPatchedPath;
            }

            using var patchedDef = AssemblyDefinition.ReadAssembly(patchedLibPath);
            Assert.Empty(IlStackVerifier.VerifyModule(patchedDef.MainModule));

            TypeDefinition chunkPartType = patchedDef.MainModule.Types.First(t => t.FullName == "Vintagestory.Client.NoObf.TesselatedChunkPart");
            MethodDefinition addToPools7 = chunkPartType.Methods.First(m => m.Name == "AddToPools" && m.Parameters.Count == 7);
            MethodDefinition uploadLodSlot = chunkPartType.Methods.First(m => m.Name == "UploadLodSlot");
            Assert.NotNull(uploadLodSlot);

            // Verify AddToPools/7 delegates all 4 LOD slots through UploadLodSlot and AddCenterToPools/AddEdgeToPools pass false/true.
            int uploadSlotCalls = addToPools7.Body.Instructions.Count(ins =>
                ins.OpCode.Code == Mono.Cecil.Cil.Code.Call &&
                ins.Operand is MethodReference mr &&
                mr.Name == "UploadLodSlot");
            Assert.Equal(8, uploadSlotCalls);

            TypeDefinition chunkType = patchedDef.MainModule.Types.First(t => t.FullName == "Vintagestory.Client.NoObf.TesselatedChunk");
            MethodDefinition addCenter = chunkType.Methods.First(m => m.Name == "AddCenterToPools");
            MethodDefinition addEdge = chunkType.Methods.First(m => m.Name == "AddEdgeToPools");

            Assert.Contains(addCenter.Body.Instructions, ins =>
                (ins.OpCode.Code == Mono.Cecil.Cil.Code.Call || ins.OpCode.Code == Mono.Cecil.Cil.Code.Callvirt) &&
                ins.Operand is MethodReference mr && mr.Name == "AddToPools" && mr.Parameters.Count == 7);
            Assert.Contains(addEdge.Body.Instructions, ins =>
                (ins.OpCode.Code == Mono.Cecil.Cil.Code.Call || ins.OpCode.Code == Mono.Cecil.Cil.Code.Callvirt) &&
                ins.Operand is MethodReference mr && mr.Name == "AddToPools" && mr.Parameters.Count == 7);
        }
        finally
        {
            if (tempPatchedPath != null && File.Exists(tempPatchedPath))
            {
                File.Delete(tempPatchedPath);
            }
        }
    }

    [GlContextFact]
    public void RealGlContext_FrontToBackSortReducesOverdrawOnOverlappingOpaqueLayers()
    {
        bool origSort = OptimumConfig.FrontToBackChunkSortEnabled;
        try
        {
            OptimumConfig.FrontToBackChunkSortEnabled = true;

            GLFWProvider.CheckForMainThread = false;
            using var window = new NativeWindow(new NativeWindowSettings
            {
                StartVisible = false,
                APIVersion = new Version(4, 3),
                Profile = ContextProfile.Core,
                Flags = ContextFlags.ForwardCompatible,
                ClientSize = new OpenTK.Mathematics.Vector2i(128, 128),
            });
            window.MakeCurrent();
            while (GL.GetError() != OpenTK.Graphics.OpenGL.ErrorCode.NoError) { }

            const string vsrc = @"#version 330 core
layout(location = 0) in vec3 inPos;
void main() { gl_Position = vec4(inPos, 1.0); }";
            const string fsrc = @"#version 330 core
uniform float alphaTest;
out vec4 outColor;
void main() {
    float alpha = 1.0;
    if (alpha < alphaTest) discard;
    outColor = vec4(0.2, 0.7, 0.3, 1.0);
}";
            int vs = GL.CreateShader(ShaderType.VertexShader);
            GL.ShaderSource(vs, vsrc);
            GL.CompileShader(vs);
            int fs = GL.CreateShader(ShaderType.FragmentShader);
            GL.ShaderSource(fs, fsrc);
            GL.CompileShader(fs);
            int prog = GL.CreateProgram();
            GL.AttachShader(prog, vs);
            GL.AttachShader(prog, fs);
            GL.LinkProgram(prog);

            // 8 overlapping screen-filling layers submitted back-to-front in pool list (near layer added LAST across distant Z pools)
            const int Layers = 8;
            var glHarness = new GlEarlyZHarness();
            var master = new MeshDataPoolMasterManager(glHarness.Api);
            var frustum = CreateOpenFrustum(5000);
            var manager = new MeshDataPoolManager(master, frustum, glHarness.Api, 64, 96, 32);

            // Add 8 pools at world z = 800..100 (near pool added LAST!), mapping each pool's NDC depth cleanly to its distance!
            for (int layer = 0; layer < Layers; layer++)
            {
                float worldDist = (Layers - layer) * 100f; // 800m, 700m, ... 100m
                float ndcZ = 0.8f - layer * 0.2f; // 0.8 (far) down to -0.6 (near)
                var mesh = CreateTestMesh(4, 6);
                mesh.xyz = new[]
                {
                    -1f, -1f, ndcZ,
                     1f, -1f, ndcZ,
                     1f,  1f, ndcZ,
                    -1f,  1f, ndcZ,
                };
                mesh.Indices = new[] { 0, 1, 2, 0, 2, 3 };
                var origin = new Vec3i(layer * 6000, 0, 0);
                var loc = manager.AddModel(mesh, origin, 0, MakeSphere(0, 0, worldDist, 16f));
                loc.CullVisible = new Bools(true, true);
                loc.LodLevel = 1;
            }

            GL.Viewport(0, 0, 128, 128);
            GL.Enable(EnableCap.DepthTest);
            GL.DepthFunc(DepthFunction.Less);
            GL.UseProgram(prog);
            GL.Uniform1(GL.GetUniformLocation(prog, "alphaTest"), 0.001f);

            int query = GL.GenQuery();

            // Unsorted (back-to-front worst case): every later layer passes depth test -> 8x 128*128 samples passed
            GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
            GL.BeginQuery(QueryTarget.SamplesPassed, query);
            OptimumConfig.FrontToBackChunkSortEnabled = false;
            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                manager.Render(new Vec3d(0, 0, 0), "origin", EnumFrustumCullMode.CullNormal);
            }
            GL.Finish();
            GL.EndQuery(QueryTarget.SamplesPassed);
            GL.GetQueryObject(query, GetQueryObjectParam.QueryResult, out long unsortedSamples);

            // Sorted (front-to-back): near layer renders first -> all 7 rear layers fail Early-Z -> exactly 128*128 samples passed!
            GL.Clear(ClearBufferMask.ColorBufferBit | ClearBufferMask.DepthBufferBit);
            GL.BeginQuery(QueryTarget.SamplesPassed, query);
            OptimumConfig.FrontToBackChunkSortEnabled = true;
            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                manager.Render(new Vec3d(0, 0, 0), "origin", EnumFrustumCullMode.CullNormal);
            }
            GL.Finish();
            GL.EndQuery(QueryTarget.SamplesPassed);
            GL.GetQueryObject(query, GetQueryObjectParam.QueryResult, out long sortedSamples);

            Assert.Equal(8L * 128 * 128, unsortedSamples);
            Assert.Equal(128L * 128, sortedSamples);
            Assert.Equal(OpenTK.Graphics.OpenGL.ErrorCode.NoError, GL.GetError());

            master.DisposeAllPools(glHarness.Api);
            GL.DeleteQuery(query);
            GL.DeleteProgram(prog);
            GL.DeleteShader(vs);
            GL.DeleteShader(fs);
        }
        finally
        {
            OptimumConfig.FrontToBackChunkSortEnabled = origSort;
        }
    }

    [Fact]
    public void TryFrustumCullSortedOpaque_ReturnsFalse_WhenSimdCullingDisabled_OrKometGuardActive()
    {
        bool origSimd = OptimumConfig.SimdCullingEnabled;
        bool origSort = OptimumConfig.FrontToBackChunkSortEnabled;
        bool origBuckets = OptimumConfig.ChunkFaceBucketCullEnabled;
        bool origKometDetected = OptimumConfig.KometDetected;
        bool origKometGuard = OptimumConfig.KometGuardEnabled;
        try
        {
            OptimumConfig.SimdCullingEnabled = true;
            OptimumConfig.FrontToBackChunkSortEnabled = false;
            OptimumConfig.ChunkFaceBucketCullEnabled = false;
            OptimumConfig.KometDetected = false;
            OptimumConfig.KometGuardEnabled = true;

            var harness = new SortTestHarness();
            var pool = MeshDataPool.AllocateNewPool(harness.Api, 1024, 1536, 64);
            var frustum = CreateOpenFrustum();

            var loc = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(0, 0, 0, 16f));
            Assert.NotNull(loc);
            loc!.CullVisible = new Bools(true, true);
            loc.LodLevel = 1;

            // Warm SIMD path so PoolCullState.Flagged holds loc
            Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
            Assert.True(loc.FrustumVisible);

            // Issue #808: SimdCulling = false with sort & face buckets off must bypass TryFrustumCullSortedOpaque
            OptimumConfig.SimdCullingEnabled = false;
            Assert.False(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
            Assert.False(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullInstant));
            Assert.False(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullInstantShadowPassNear));
            Assert.False(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullInstantShadowPassFar));

            // Opt-in FrontToBackChunkSort still activates TryFrustumCullSortedOpaque during opaque CullNormal
            OptimumConfig.FrontToBackChunkSortEnabled = true;
            using (OptimumMeshPoolSort.EnterOpaquePassScope())
            {
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
                Assert.False(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullInstant));
            }
            OptimumConfig.FrontToBackChunkSortEnabled = false;

            // Komet render guard forces EffectiveSimdCulling = false and must also bypass
            OptimumConfig.SimdCullingEnabled = true;
            OptimumConfig.KometDetected = true;
            OptimumConfig.KometGuardEnabled = true;
            Assert.False(OptimumConfig.EffectiveSimdCulling);
            Assert.False(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
        }
        finally
        {
            OptimumConfig.SimdCullingEnabled = origSimd;
            OptimumConfig.FrontToBackChunkSortEnabled = origSort;
            OptimumConfig.ChunkFaceBucketCullEnabled = origBuckets;
            OptimumConfig.KometDetected = origKometDetected;
            OptimumConfig.KometGuardEnabled = origKometGuard;
        }
    }

    [Fact]
    public void TryFrustumCullSortedOpaque_RebuildsCullData_OnSameSizeMiddleSlotReplacement()
    {
        bool origSimd = OptimumConfig.SimdCullingEnabled;
        bool origSort = OptimumConfig.FrontToBackChunkSortEnabled;
        bool origBuckets = OptimumConfig.ChunkFaceBucketCullEnabled;
        bool origKometDetected = OptimumConfig.KometDetected;
        try
        {
            OptimumConfig.SimdCullingEnabled = true;
            OptimumConfig.FrontToBackChunkSortEnabled = false;
            OptimumConfig.ChunkFaceBucketCullEnabled = false;
            OptimumConfig.KometDetected = false;

            var harness = new SortTestHarness();
            var pool = MeshDataPool.AllocateNewPool(harness.Api, 1024, 1536, 64);
            var frustum = CreateOpenFrustum(viewDistance: 2000d);

            // 5 chunks with a slightly larger middle gap at index 1 so TrySqueezeInbetween (strict >)
            // reuses index 1 in place without touching indicesPosition, verticesPosition, UsedVertices, First, Mid, or Last.
            var c0 = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(0, 0, 0, 16f))!;
            var spacer = pool.TryAdd(harness.Api, CreateTestMesh(20, 30), new Vec3i(0, 0, 0), 0, MakeSphere(16, 0, 0, 16f))!;
            var c2 = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(32, 0, 0, 16f))!;
            var c3 = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(64, 0, 0, 16f))!;
            var c4 = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(96, 0, 0, 16f))!;
            pool.RemoveLocation(spacer);
            var c1 = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(-20000, 0, 0, 16f))!;
            foreach (var loc in new[] { c0, c1, c2, c3, c4 })
            {
                loc.CullVisible = new Bools(true, true);
                loc.LodLevel = 1;
            }

            // Warm PoolCullState: c1 is outside frustum so only 4 chunks (32 tris) render.
            Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
            Assert.False(c1.FrustumVisible);
            Assert.Equal(4 * 8, pool.RenderedTriangles);

            int prevIndicesPos = pool.indicesPosition;
            int prevVerticesPos = pool.verticesPosition;
            int prevUsedVerts = pool.UsedVertices;

            // Issue #809: Remove middle slot c1 and insert a same-size replacement c1New into the gap.
            // Count, indicesPosition, verticesPosition, UsedVertices, First, Mid, and Last are all unchanged.
            pool.RemoveLocation(c1);
            var c1New = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(16, 0, 0, 16f))!;
            c1New.CullVisible = new Bools(true, true);
            c1New.LodLevel = 1;

            var locationsField = typeof(MeshDataPool).GetField("poolLocations", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var poolLocations = (List<ModelDataPoolLocation>)locationsField.GetValue(pool)!;
            Assert.Equal(5, poolLocations.Count);
            Assert.Equal(prevIndicesPos, pool.indicesPosition);
            Assert.Equal(prevVerticesPos, pool.verticesPosition);
            Assert.Equal(prevUsedVerts, pool.UsedVertices);
            Assert.Same(c0, poolLocations[0]);
            Assert.Same(c1New, poolLocations[1]);
            Assert.Same(c2, poolLocations[2]);
            Assert.Same(c4, poolLocations[4]);

            // PoolCullData must rebuild via List<T>._version and include c1New as visible.
            Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
            Assert.True(c1New.FrustumVisible);
            Assert.Equal(5 * 8, pool.RenderedTriangles);

            // Reverse mutation: replace c1New with an out-of-frustum chunk of the same size.
            pool.RemoveLocation(c1New);
            var c1Outside = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(-20000, 0, 0, 16f))!;
            c1Outside.CullVisible = new Bools(true, true);
            c1Outside.LodLevel = 1;

            Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
            Assert.False(c1Outside.FrustumVisible);
            Assert.Equal(4 * 8, pool.RenderedTriangles);

            // Disposing the pool cleanly removes cached PoolCullState.
            OptimumMeshPoolLifecycle.DisposePool(pool, harness.Api);
        }
        finally
        {
            OptimumConfig.SimdCullingEnabled = origSimd;
            OptimumConfig.FrontToBackChunkSortEnabled = origSort;
            OptimumConfig.ChunkFaceBucketCullEnabled = origBuckets;
            OptimumConfig.KometDetected = origKometDetected;
        }
    }

    [Fact]
    public void TryFrustumCullSortedOpaque_PreservesFrustumVisible_ForChiselLodHysteresis()
    {
        bool origSimd = OptimumConfig.SimdCullingEnabled;
        bool origSort = OptimumConfig.FrontToBackChunkSortEnabled;
        bool origBuckets = OptimumConfig.ChunkFaceBucketCullEnabled;
        bool origKometDetected = OptimumConfig.KometDetected;
        bool origChiselLod = OptimumConfig.ChiselLodEnabled;
        int origChiselDist = OptimumConfig.ChiselLodDistance;
        try
        {
            OptimumConfig.SimdCullingEnabled = true;
            OptimumConfig.FrontToBackChunkSortEnabled = false;
            OptimumConfig.ChunkFaceBucketCullEnabled = false;
            OptimumConfig.KometDetected = false;
            OptimumConfig.ChiselLodEnabled = true;
            OptimumConfig.SetChiselLodDistance(64);

            var harness = new SortTestHarness();
            var pool = MeshDataPool.AllocateNewPool(harness.Api, 1024, 1536, 64);
            var frustum = new FrustumCulling();
            frustum.UpdateViewDistance(2000);
            frustum.lod0BiasSq = 0;
            frustum.lod2BiasSq = double.MaxValue;

            double[] proj = Mat4d.Create();
            Mat4d.Ortho(proj, -5000, 5000, -5000, 5000, -5000, 5000);
            double[] cam = Mat4d.Create();

            var lod2 = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(0, 0, 0, 16f))!;
            lod2.CullVisible = new Bools(true, true);
            lod2.LodLevel = 2;
            OptimumApiBridge.SetChiselLodDistance(lod2, true);

            var lod3 = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(0, 0, 0, 16f))!;
            lod3.CullVisible = new Bools(true, true);
            lod3.LodLevel = 3;
            OptimumApiBridge.SetChiselLodDistance(lod3, true);

            try
            {
                // Frame 1: player at 50 blocks (< 64 inner threshold) -> LOD 2 visible, LOD 3 hidden.
                frustum.CalcFrustumEquations(new BlockPos(50, 0, 0), proj, cam);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
                Assert.True(lod2.FrustumVisible);
                Assert.False(lod3.FrustumVisible);
                Assert.Equal(8, pool.RenderedTriangles);

                // Frame 2 (Issue #810): player enters hysteresis band (64 < 67 < 70.4) from inside.
                // LOD 2 must stay visible (nowVisible == true) instead of dropping into a dead zone.
                frustum.CalcFrustumEquations(new BlockPos(67, 0, 0), proj, cam);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
                Assert.True(lod2.FrustumVisible);
                Assert.False(lod3.FrustumVisible);
                Assert.Equal(8, pool.RenderedTriangles);

                // Frame 3: player moves beyond outer threshold (80 > 70.4) -> switches to LOD 3.
                frustum.CalcFrustumEquations(new BlockPos(80, 0, 0), proj, cam);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
                Assert.False(lod2.FrustumVisible);
                Assert.True(lod3.FrustumVisible);
                Assert.Equal(8, pool.RenderedTriangles);

                // Frame 4: player re-enters hysteresis band (67) from outside -> LOD 3 stays visible.
                frustum.CalcFrustumEquations(new BlockPos(67, 0, 0), proj, cam);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
                Assert.False(lod2.FrustumVisible);
                Assert.True(lod3.FrustumVisible);
                Assert.Equal(8, pool.RenderedTriangles);

                // Frame 5: pool-level range early-exit must clear previously flagged FrustumVisible.
                frustum.CalcFrustumEquations(new BlockPos(3000, 0, 0), proj, cam);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
                Assert.False(lod2.FrustumVisible);
                Assert.False(lod3.FrustumVisible);
                Assert.Equal(0, pool.RenderedTriangles);
            }
            finally
            {
                OptimumApiBridge.SetChiselLodDistance(lod2, false);
                OptimumApiBridge.SetChiselLodDistance(lod3, false);
            }
        }
        finally
        {
            OptimumConfig.SimdCullingEnabled = origSimd;
            OptimumConfig.FrontToBackChunkSortEnabled = origSort;
            OptimumConfig.ChunkFaceBucketCullEnabled = origBuckets;
            OptimumConfig.KometDetected = origKometDetected;
            OptimumConfig.ChiselLodEnabled = origChiselLod;
            OptimumConfig.SetChiselLodDistance(origChiselDist);
        }
    }

    [Fact]
    public void ChiselLod_HysteresisBand_HasNoDeadZone_AfterUploadFrustumCullOrOcclusion()
    {
        bool origSimd = OptimumConfig.SimdCullingEnabled;
        bool origSort = OptimumConfig.FrontToBackChunkSortEnabled;
        bool origBuckets = OptimumConfig.ChunkFaceBucketCullEnabled;
        bool origKometDetected = OptimumConfig.KometDetected;
        bool origChiselLod = OptimumConfig.ChiselLodEnabled;
        int origChiselDist = OptimumConfig.ChiselLodDistance;
        try
        {
            OptimumConfig.SimdCullingEnabled = true;
            OptimumConfig.FrontToBackChunkSortEnabled = false;
            OptimumConfig.ChunkFaceBucketCullEnabled = false;
            OptimumConfig.KometDetected = false;
            OptimumConfig.ChiselLodEnabled = true;
            OptimumConfig.SetChiselLodDistance(64);

            var harness = new SortTestHarness();
            var pool = MeshDataPool.AllocateNewPool(harness.Api, 1024, 1536, 64);
            var frustum = new FrustumCulling();
            frustum.UpdateViewDistance(200);
            frustum.lod0BiasSq = 0;
            frustum.lod2BiasSq = double.MaxValue;
            frustum.shadowRangeX = 1000;
            frustum.shadowRangeZ = 1000;

            double[] proj = Mat4d.Create();
            Mat4d.Ortho(proj, -5000, 5000, -5000, 5000, -5000, 5000);
            double[] cam = Mat4d.Create();

            var lod2 = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(0, 0, 0, 16f))!;
            lod2.CullVisible = new Bools(true, true);
            lod2.LodLevel = 2;
            OptimumApiBridge.SetChiselLodDistance(lod2, true);

            var lod3 = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(0, 0, 0, 16f))!;
            lod3.CullVisible = new Bools(true, true);
            lod3.LodLevel = 3;
            OptimumApiBridge.SetChiselLodDistance(lod3, true);

            var group = new List<ModelDataPoolLocation> { lod2, lod3 };
            OptimumApiBridge.LinkChiselLodGroup(group, 0);

            try
            {
                // 1. Fresh chunk uploaded directly inside the hysteresis band (64 < 67 <= 70.4)
                // with both FrustumVisible == false: LOD 2 must render, never disappear.
                Assert.False(lod2.FrustumVisible);
                Assert.False(lod3.FrustumVisible);
                frustum.CalcFrustumEquations(new BlockPos(67, 0, 0), proj, cam);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
                Assert.True(lod2.FrustumVisible);
                Assert.False(lod3.FrustumVisible);
                Assert.Equal(8, pool.RenderedTriangles);

                // 2. Frustum-culled (camera turned away) and turned back inside the band while showing near.
                double[] behindProj = Mat4d.Create();
                Mat4d.Ortho(behindProj, 5000, 6000, -500, 500, -500, 500);
                frustum.CalcFrustumEquations(new BlockPos(67, 0, 0), behindProj, cam);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
                Assert.False(lod2.FrustumVisible);
                Assert.False(lod3.FrustumVisible);
                Assert.Equal(0, pool.RenderedTriangles);

                frustum.CalcFrustumEquations(new BlockPos(67, 0, 0), proj, cam);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
                Assert.True(lod2.FrustumVisible);
                Assert.False(lod3.FrustumVisible);
                Assert.Equal(8, pool.RenderedTriangles);

                // 3. Move beyond outer threshold (> 70.4) to switch to LOD 3, re-enter band,
                // then simulate occlusion cull + restore inside band: LOD 3 stays visible.
                frustum.CalcFrustumEquations(new BlockPos(80, 0, 0), proj, cam);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
                Assert.False(lod2.FrustumVisible);
                Assert.True(lod3.FrustumVisible);

                frustum.CalcFrustumEquations(new BlockPos(67, 0, 0), proj, cam);
                lod2.CullVisible = new Bools(false, false);
                lod3.CullVisible = new Bools(false, false);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
                Assert.False(lod2.FrustumVisible);
                Assert.False(lod3.FrustumVisible);

                lod2.CullVisible = new Bools(true, true);
                lod3.CullVisible = new Bools(true, true);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
                Assert.False(lod2.FrustumVisible);
                Assert.True(lod3.FrustumVisible);
                Assert.Equal(8, pool.RenderedTriangles);

                // 4. Shadow pass must pick strictly one LOD matching main pass (no double-draw).
                bool nearShadowLod2 = OptimumApiBridge.InFrustumShadowPass(true, frustum, lod2);
                bool nearShadowLod3 = OptimumApiBridge.InFrustumShadowPass(true, frustum, lod3);
                Assert.Equal(lod2.FrustumVisible, nearShadowLod2);
                Assert.Equal(lod3.FrustumVisible, nearShadowLod3);
                Assert.True(nearShadowLod2 ^ nearShadowLod3);

                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullInstantShadowPassNear));
                Assert.Equal(8, pool.RenderedTriangles);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullInstantShadowPassFar));
                Assert.Equal(8, pool.RenderedTriangles);

                // 5. Distance sweep 0..300 across both SimdCullingEnabled=true and SimdCullingEnabled=false
                // via OptimumFrustumCullSimd.InFrustumAndRange (source-tree VintagestoryAPI uses the 4-arg overload,
                // while OptimumApiBridge.InFrustumAndRange(5-arg) targets vanilla's 3-arg overload and is covered
                // by the collectible-ALC test against VintagestoryAPI-patched.dll below).
                for (int mode = 0; mode < 2; mode++)
                {
                    OptimumConfig.SimdCullingEnabled = mode == 0;
                    for (int d = 0; d <= 300; d++)
                    {
                        frustum.CalcFrustumEquations(new BlockPos(d, 0, 0), proj, cam);
                        bool v2 = OptimumFrustumCullSimd.InFrustumAndRange(frustum, lod2.FrustumCullSphere, false, 2, lod2);
                        bool v3 = OptimumFrustumCullSimd.InFrustumAndRange(frustum, lod3.FrustumCullSphere, false, 3, lod3);
                        if (d * d < frustum.ViewDistanceSq)
                        {
                            Assert.True(v2 ^ v3, $"mode={mode} d={d}: expected exactly one LOD visible, got lod2={v2} lod3={v3}");
                        }
                        else
                        {
                            Assert.False(v2 || v3, $"mode={mode} d={d}: expected both hidden beyond ViewDistance, got lod2={v2} lod3={v3}");
                        }
                    }
                    for (int d = 300; d >= 0; d--)
                    {
                        frustum.CalcFrustumEquations(new BlockPos(d, 0, 0), proj, cam);
                        bool v2 = OptimumFrustumCullSimd.InFrustumAndRange(frustum, lod2.FrustumCullSphere, false, 2, lod2);
                        bool v3 = OptimumFrustumCullSimd.InFrustumAndRange(frustum, lod3.FrustumCullSphere, false, 3, lod3);
                        if (d * d < frustum.ViewDistanceSq)
                        {
                            Assert.True(v2 ^ v3, $"mode={mode} rev d={d}: expected exactly one LOD visible, got lod2={v2} lod3={v3}");
                        }
                        else
                        {
                            Assert.False(v2 || v3, $"mode={mode} rev d={d}: expected both hidden beyond ViewDistance, got lod2={v2} lod3={v3}");
                        }
                    }
                }
            }
            finally
            {
                OptimumApiBridge.SetChiselLodDistance(lod2, false);
                OptimumApiBridge.SetChiselLodDistance(lod3, false);
            }
        }
        finally
        {
            OptimumConfig.SimdCullingEnabled = origSimd;
            OptimumConfig.FrontToBackChunkSortEnabled = origSort;
            OptimumConfig.ChunkFaceBucketCullEnabled = origBuckets;
            OptimumConfig.KometDetected = origKometDetected;
            OptimumConfig.ChiselLodEnabled = origChiselLod;
            OptimumConfig.SetChiselLodDistance(origChiselDist);
        }
    }

    [Fact]
    public void ChiselLod_LinkChiselLodGroup_SharesStateAcrossPools_AndLifecycleClearsTracking()
    {
        bool origSimd = OptimumConfig.SimdCullingEnabled;
        bool origSort = OptimumConfig.FrontToBackChunkSortEnabled;
        bool origBuckets = OptimumConfig.ChunkFaceBucketCullEnabled;
        bool origKometDetected = OptimumConfig.KometDetected;
        bool origChiselLod = OptimumConfig.ChiselLodEnabled;
        int origChiselDist = OptimumConfig.ChiselLodDistance;
        try
        {
            OptimumConfig.SimdCullingEnabled = true;
            OptimumConfig.FrontToBackChunkSortEnabled = false;
            OptimumConfig.ChunkFaceBucketCullEnabled = false;
            OptimumConfig.KometDetected = false;
            OptimumConfig.ChiselLodEnabled = true;
            OptimumConfig.SetChiselLodDistance(64);

            var harness = new SortTestHarness();
            var master = new MeshDataPoolMasterManager(harness.Api);
            var poolA = MeshDataPool.AllocateNewPool(harness.Api, 1024, 1536, 64);
            var poolB = MeshDataPool.AllocateNewPool(harness.Api, 1024, 1536, 64);
            master.AddModelDataPool(poolA);
            master.AddModelDataPool(poolB);

            var frustum = new FrustumCulling();
            frustum.UpdateViewDistance(200);
            frustum.lod0BiasSq = 0;
            frustum.lod2BiasSq = double.MaxValue;
            double[] proj = Mat4d.Create();
            Mat4d.Ortho(proj, -5000, 5000, -5000, 5000, -5000, 5000);
            double[] cam = Mat4d.Create();

            var lod2 = poolA.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(0, 0, 0, 16f))!;
            lod2.CullVisible = new Bools(true, true);
            lod2.LodLevel = 2;
            OptimumApiBridge.SetChiselLodDistance(lod2, true);

            var lod3 = poolB.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(0, 0, 0, 16f))!;
            lod3.CullVisible = new Bools(true, true);
            lod3.LodLevel = 3;
            OptimumApiBridge.SetChiselLodDistance(lod3, true);

            try
            {
                // StartIndex skips an unrelated leading element.
                var leading = new ModelDataPoolLocation { LodLevel = 1 };
                OptimumApiBridge.LinkChiselLodGroup(new List<ModelDataPoolLocation> { leading, lod2, lod3 }, 1);
                Assert.False(OptimumApiBridge.IsChiselTracked(leading));

                // Evaluate only poolA beyond outer threshold -> shared state flips to ShowingFar = true.
                frustum.CalcFrustumEquations(new BlockPos(80, 0, 0), proj, cam);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(poolA, frustum, EnumFrustumCullMode.CullNormal));
                Assert.False(lod2.FrustumVisible);

                // Re-enter band (67) and evaluate poolB for the very first time -> must show LOD 3.
                frustum.CalcFrustumEquations(new BlockPos(67, 0, 0), proj, cam);
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(poolB, frustum, EnumFrustumCullMode.CullNormal));
                Assert.True(lod3.FrustumVisible);

                // Verify poolA still agrees inside band (67): LOD 2 hidden.
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(poolA, frustum, EnumFrustumCullMode.CullNormal));
                Assert.False(lod2.FrustumVisible);

                // RemoveLocationsNow must deterministically untrack both locations.
                OptimumMeshPoolLifecycle.RemoveLocationsNow(master, new[] { lod2, lod3 });
                Assert.False(OptimumApiBridge.IsChiselTracked(lod2));
                Assert.False(OptimumApiBridge.IsChiselTracked(lod3));
            }
            finally
            {
                OptimumApiBridge.SetChiselLodDistance(lod2, false);
                OptimumApiBridge.SetChiselLodDistance(lod3, false);
            }
        }
        finally
        {
            OptimumConfig.SimdCullingEnabled = origSimd;
            OptimumConfig.FrontToBackChunkSortEnabled = origSort;
            OptimumConfig.ChunkFaceBucketCullEnabled = origBuckets;
            OptimumConfig.KometDetected = origKometDetected;
            OptimumConfig.ChiselLodEnabled = origChiselLod;
            OptimumConfig.SetChiselLodDistance(origChiselDist);
        }
    }

    [Fact]
    public void PatchedTesselatedChunkPart_AddToPools_CallsLinkChiselLodGroup()
    {
        string repoRoot = Path.GetDirectoryName(PatchReader.FindRepositoryFile("VERSION"))!;
        string? patchedLib = new[]
            {
                Path.Combine(repoRoot, "build", "VintagestoryLib", "bin", "Release", "net10.0", "VintagestoryLib-patched.dll"),
            }
            .FirstOrDefault(File.Exists);

        string? tempPatchedPath = null;
        try
        {
            if (patchedLib == null)
            {
                string? compiledLib = new[] { "Release", "Debug" }
                    .Select(cfg => Path.Combine(repoRoot, "build", "VintagestoryLib", "bin", cfg, "net10.0", "VintagestoryLib.dll"))
                    .FirstOrDefault(File.Exists);
                string? vanillaLib = new[]
                    {
                        Path.Combine(repoRoot, ".vanilla", "linux-x64", "vintagestory", "VintagestoryLib.vanilla.dll"),
                        Path.Combine(repoRoot, ".vanilla", "win-x64", "vintagestory", "VintagestoryLib.vanilla.dll"),
                        Path.Combine(repoRoot, ".vanilla", "osx-arm64", "vintagestory", "VintagestoryLib.vanilla.dll"),
                    }
                    .FirstOrDefault(File.Exists);
                Assert.True(compiledLib != null && vanillaLib != null, "Expected compiled donor and vanilla VintagestoryLib.");
                tempPatchedPath = Path.Combine(Path.GetTempPath(), $"optimum-911-il-{Guid.NewGuid():N}.dll");
                Assert.Equal(0, Optimum.Patcher.Program.Run(new[] { vanillaLib!, compiledLib!, tempPatchedPath }));
                patchedLib = tempPatchedPath;
            }

            using var module = Mono.Cecil.ModuleDefinition.ReadModule(patchedLib);
            Assert.Empty(IlStackVerifier.VerifyModule(module));
            var partType = module.GetType("Vintagestory.Client.NoObf.TesselatedChunkPart");
            Assert.NotNull(partType);
            var addToPools = partType!.Methods.Single(m => m.Name == "AddToPools" && m.Parameters.Count == 7);
            bool callsLink = addToPools.Body.Instructions.Any(ins =>
                ins.Operand is Mono.Cecil.MethodReference mr &&
                mr.DeclaringType.FullName == "Vintagestory.API.Config.OptimumApiBridge" &&
                mr.Name == "LinkChiselLodGroup");
            Assert.True(callsLink, "TesselatedChunkPart.AddToPools/7 must call OptimumApiBridge.LinkChiselLodGroup.");
        }
        finally
        {
            if (tempPatchedPath != null && File.Exists(tempPatchedPath))
            {
                File.Delete(tempPatchedPath);
            }
        }
    }

    [Fact]
    public void ChiselLod_DisposeAllPools_AndRemovalQueue_UntrackAndResetFastPathCount()
    {
        var harness = new SortTestHarness();
        var master = new MeshDataPoolMasterManager(harness.Api);
        var pool = MeshDataPool.AllocateNewPool(harness.Api, 1024, 1536, 64);
        master.AddModelDataPool(pool);

        var liveLoc = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(0, 0, 0, 16f))!;
        liveLoc.LodLevel = 2;
        var singleList = new List<ModelDataPoolLocation> { liveLoc };
        OptimumApiBridge.LinkChiselLodGroup(singleList, 0);
        Assert.True(OptimumApiBridge.IsChiselTracked(liveLoc));

        var queuedLoc = new ModelDataPoolLocation { PoolId = 999, LodLevel = 3 };
        OptimumApiBridge.SetChiselLodDistance(queuedLoc, true);
        Assert.True(OptimumApiBridge.IsChiselTracked(queuedLoc));

        var orphanedLoc = new ModelDataPoolLocation { PoolId = 999, LodLevel = 2 };
        OptimumApiBridge.SetChiselLodDistance(orphanedLoc, true);
        OptimumMeshPoolLifecycle.RemoveLocationsNow(master, new[] { orphanedLoc });
        Assert.False(OptimumApiBridge.IsChiselTracked(orphanedLoc));

        var queueField = typeof(MeshDataPoolMasterManager).GetField("removalQueue", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var queues = (Queue<ModelDataPoolLocation[]>[])queueField.GetValue(master)!;
        queues[0].Enqueue(new[] { queuedLoc });

        OptimumMeshPoolLifecycle.DisposeAllPools(master, harness.Api);
        Assert.False(OptimumApiBridge.IsChiselTracked(liveLoc));
        Assert.False(OptimumApiBridge.IsChiselTracked(queuedLoc));
    }

    [Fact]
    public void ChiselLod_SingleLodAndConcurrentLifecycle_MaintainConsistentStateAndCounter()
    {
        double origHyst = OptimumConfig.HysteresisFactorSq;
        int origDist = OptimumConfig.ChiselLodDistance;
        try
        {
            OptimumConfig.SetChiselLodDistance(64);

            // NaN hysteresis collapses safely to innerThreshold rather than freezing ShowingFar.
            OptimumConfig.HysteresisFactorSq = double.NaN;
            var nanState = new OptimumApiBridge.ChiselLodState();
            Assert.True(OptimumApiBridge.EvaluateChiselLodState(nanState, 60.0 * 60.0, 2));
            Assert.False(OptimumApiBridge.EvaluateChiselLodState(nanState, 67.0 * 67.0, 2));
            Assert.True(OptimumApiBridge.EvaluateChiselLodState(nanState, 67.0 * 67.0, 3));

            OptimumConfig.HysteresisFactorSq = 1.21;

            // Single LOD-2-only part links cleanly without requiring a paired LOD 3.
            var singleLoc = new ModelDataPoolLocation { LodLevel = 2 };
            OptimumApiBridge.LinkChiselLodGroup(new List<ModelDataPoolLocation> { singleLoc }, 0);
            Assert.True(OptimumApiBridge.IsChiselTracked(singleLoc));
            OptimumApiBridge.SetChiselLodDistance(singleLoc, false);
            Assert.False(OptimumApiBridge.IsChiselTracked(singleLoc));

            // Concurrent LinkChiselLodGroup / SetChiselLodDistance / Remove must not lose track of live entries.
            var locs = Enumerable.Range(0, 64).Select(i => new ModelDataPoolLocation { LodLevel = (i & 1) == 0 ? 2 : 3 }).ToList();
            System.Threading.Tasks.Parallel.For(0, 8, worker =>
            {
                for (int round = 0; round < 50; round++)
                {
                    int start = (worker * 8) % locs.Count;
                    OptimumApiBridge.LinkChiselLodGroup(locs, start);
                    for (int k = start; k < Math.Min(start + 2, locs.Count); k++)
                    {
                        _ = OptimumApiBridge.TryGetChiselLodState(locs[k], out _);
                    }
                    if ((round & 1) == 0)
                    {
                        for (int k = start; k < Math.Min(start + 2, locs.Count); k++)
                        {
                            OptimumApiBridge.SetChiselLodDistance(locs[k], false);
                        }
                    }
                }
            });

            // After draining every location, a newly added lone location must still be visible through TryGetChiselLodState.
            for (int i = 0; i < locs.Count; i++)
            {
                OptimumApiBridge.SetChiselLodDistance(locs[i], false);
            }
            var sentinel = new ModelDataPoolLocation { LodLevel = 2 };
            OptimumApiBridge.LinkChiselLodGroup(new List<ModelDataPoolLocation> { sentinel }, 0);
            Assert.True(OptimumApiBridge.IsChiselTracked(sentinel));
            OptimumApiBridge.SetChiselLodDistance(sentinel, false);
            Assert.False(OptimumApiBridge.IsChiselTracked(sentinel));
        }
        finally
        {
            OptimumConfig.HysteresisFactorSq = origHyst;
            OptimumConfig.SetChiselLodDistance(origDist);
        }
    }

    private sealed class PatchedChiselLodLoadContext : AssemblyLoadContext
    {
        private readonly Dictionary<string, Assembly> cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly string patchedApiPath;
        private readonly string contractsPath;
        private readonly string depsDir;

        public PatchedChiselLodLoadContext(string patchedApiPath, string contractsPath)
            : base("PatchedChiselLodTestAlc", isCollectible: true)
        {
            this.patchedApiPath = patchedApiPath;
            this.contractsPath = contractsPath;
            this.depsDir = Path.GetDirectoryName(contractsPath)!;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? simpleName = assemblyName.Name;
            if (string.IsNullOrEmpty(simpleName)) return null;
            if (cache.TryGetValue(simpleName, out var cached)) return cached;

            string? path = simpleName.ToLowerInvariant() switch
            {
                "vintagestoryapi" => patchedApiPath,
                "optimum.api.contracts" => contractsPath,
                _ => File.Exists(Path.Combine(depsDir, simpleName + ".dll")) ? Path.Combine(depsDir, simpleName + ".dll") : null,
            };

            if (path == null) return null;
            using var stream = new MemoryStream(File.ReadAllBytes(path));
            var loaded = LoadFromStream(stream);
            cache[simpleName] = loaded;
            return loaded;
        }
    }

    [Fact]
    public void PatchedApi_OptimumApiBridge_HasNoDeadZoneOrShadowDoubleDraw_SimdAndNonSimd()
    {
        string repoRoot = Path.GetDirectoryName(PatchReader.FindRepositoryFile("VERSION"))!;
        string contractsPath = Path.Combine(repoRoot, "bin", "Release", "net10.0", "Optimum.Api.Contracts.dll");
        if (!File.Exists(contractsPath))
        {
            contractsPath = Path.Combine(repoRoot, "bin", "Debug", "net10.0", "Optimum.Api.Contracts.dll");
        }
        Assert.True(File.Exists(contractsPath), "Expected built Optimum.Api.Contracts.dll.");

        string? patchedApiPath = Path.Combine(repoRoot, "bin", "Release", "net10.0", "VintagestoryAPI-patched.dll");
        string? tempPatchedApiPath = null;
        try
        {
            if (!File.Exists(patchedApiPath))
            {
                string? vanillaApiPath = new[]
                    {
                        Path.Combine(repoRoot, ".vanilla", "linux-x64", "vintagestory", "VintagestoryAPI.dll"),
                        Path.Combine(repoRoot, ".vanilla", "win-x64", "vintagestory", "VintagestoryAPI.dll"),
                        Path.Combine(repoRoot, ".vanilla", "osx-arm64", "vintagestory", "VintagestoryAPI.dll"),
                    }
                    .FirstOrDefault(File.Exists);
                Assert.True(vanillaApiPath != null, "Expected vanilla VintagestoryAPI.dll.");
                tempPatchedApiPath = Path.Combine(Path.GetTempPath(), $"optimum-911-api-{Guid.NewGuid():N}.dll");
                Assert.True(Optimum.Patcher.ApiPatcher.Patch(vanillaApiPath!, contractsPath, tempPatchedApiPath));
                patchedApiPath = tempPatchedApiPath;
            }

            var alc = new PatchedChiselLodLoadContext(patchedApiPath, contractsPath);
            try
            {
                Assembly apiAsm = alc.LoadFromAssemblyName(new AssemblyName("VintagestoryAPI"));
                Assembly contractsAsm = alc.LoadFromAssemblyName(new AssemblyName("Optimum.Api.Contracts"));

                Type bridgeType = contractsAsm.GetType("Vintagestory.API.Config.OptimumApiBridge", throwOnError: true)!;
                Type configType = contractsAsm.GetType("Vintagestory.API.Config.OptimumConfig", throwOnError: true)!;
                Type frustumType = apiAsm.GetType("Vintagestory.API.Client.FrustumCulling", throwOnError: true)!;
                Type locType = apiAsm.GetType("Vintagestory.API.Client.ModelDataPoolLocation", throwOnError: true)!;
                Type sphereType = apiAsm.GetType("Vintagestory.API.MathTools.Sphere", throwOnError: true)!;
                Type blockPosType = apiAsm.GetType("Vintagestory.API.MathTools.BlockPos", throwOnError: true)!;
                Type mat4dType = apiAsm.GetType("Vintagestory.API.MathTools.Mat4d", throwOnError: true)!;

                configType.GetField("SimdCullingEnabled")!.SetValue(null, true);
                configType.GetField("ChiselLodEnabled")!.SetValue(null, true);
                configType.GetField("KometDetected")!.SetValue(null, false);
                configType.GetMethod("SetChiselLodDistance")!.Invoke(null, new object[] { 64 });

                object frustum = Activator.CreateInstance(frustumType)!;
                frustumType.GetMethod("UpdateViewDistance")!.Invoke(frustum, new object[] { 200 });
                frustumType.GetField("lod0BiasSq")!.SetValue(frustum, 0f);
                frustumType.GetField("lod2BiasSq")!.SetValue(frustum, double.MaxValue);
                frustumType.GetField("shadowRangeX")!.SetValue(frustum, 1000d);
                frustumType.GetField("shadowRangeZ")!.SetValue(frustum, 1000d);

                double[] proj = (double[])mat4dType.GetMethod("Create")!.Invoke(null, null)!;
                mat4dType.GetMethod("Ortho", new[] { typeof(double[]), typeof(double), typeof(double), typeof(double), typeof(double), typeof(double), typeof(double) })!
                    .Invoke(null, new object[] { proj, -5000d, 5000d, -5000d, 5000d, -5000d, 5000d });
                double[] cam = (double[])mat4dType.GetMethod("Create")!.Invoke(null, null)!;

                object sphere = Activator.CreateInstance(sphereType, new object[] { 0f, 0f, 0f, 16f, 16f, 16f })!;
                object lod2 = Activator.CreateInstance(locType)!;
                locType.GetField("LodLevel")!.SetValue(lod2, 2);
                locType.GetField("FrustumCullSphere")!.SetValue(lod2, sphere);

                object lod3 = Activator.CreateInstance(locType)!;
                locType.GetField("LodLevel")!.SetValue(lod3, 3);
                locType.GetField("FrustumCullSphere")!.SetValue(lod3, sphere);

                MethodInfo setChisel = bridgeType.GetMethod("SetChiselLodDistance")!;
                MethodInfo linkGroup = bridgeType.GetMethod("LinkChiselLodGroup")!;
                MethodInfo inFrustumAndRange5 = bridgeType.GetMethods().Single(m => m.Name == "InFrustumAndRange" && m.GetParameters().Length == 5);
                MethodInfo inShadowPass3 = bridgeType.GetMethods().Single(m => m.Name == "InFrustumShadowPass" && m.GetParameters().Length == 3);
                MethodInfo calcFrustum = frustumType.GetMethod("CalcFrustumEquations", new[] { blockPosType, typeof(double[]), typeof(double[]) })!;

                setChisel.Invoke(null, new object[] { lod2, true });
                setChisel.Invoke(null, new object[] { lod3, true });
                Type listType = typeof(List<>).MakeGenericType(locType);
                object group = Activator.CreateInstance(listType)!;
                listType.GetMethod("Add")!.Invoke(group, new object[] { lod2 });
                listType.GetMethod("Add")!.Invoke(group, new object[] { lod3 });
                linkGroup.Invoke(null, new object[] { group, 0 });

                int viewDistSq = (int)frustumType.GetField("ViewDistanceSq")!.GetValue(frustum)!;
                try
                {
                    foreach (bool simd in new[] { false, true })
                    {
                        configType.GetField("SimdCullingEnabled")!.SetValue(null, simd);
                        for (int d = 0; d <= 220; d++)
                        {
                            object pos = Activator.CreateInstance(blockPosType, new object[] { d, 0, 0 })!;
                            calcFrustum.Invoke(frustum, new object[] { pos, proj, cam });
                            bool v2 = (bool)inFrustumAndRange5.Invoke(null, new object[] { frustum, sphere, false, 2, lod2 })!;
                            bool v3 = (bool)inFrustumAndRange5.Invoke(null, new object[] { frustum, sphere, false, 3, lod3 })!;
                            bool s2 = (bool)inShadowPass3.Invoke(null, new object[] { true, frustum, lod2 })!;
                            bool s3 = (bool)inShadowPass3.Invoke(null, new object[] { true, frustum, lod3 })!;
                            if (d * d < viewDistSq)
                            {
                                Assert.True(v2 ^ v3, $"patched API simd={simd} d={d}: lod2={v2} lod3={v3}");
                                Assert.Equal(v2, s2);
                                Assert.Equal(v3, s3);
                            }
                            else
                            {
                                Assert.False(v2 || v3, $"patched API simd={simd} d={d}: expected hidden beyond ViewDistance");
                                Assert.True(s2 ^ s3, $"patched API shadow simd={simd} d={d}: expected strictly one shadow LOD");
                            }
                        }
                        for (int d = 220; d >= 0; d--)
                        {
                            object pos = Activator.CreateInstance(blockPosType, new object[] { d, 0, 0 })!;
                            calcFrustum.Invoke(frustum, new object[] { pos, proj, cam });
                            bool v2 = (bool)inFrustumAndRange5.Invoke(null, new object[] { frustum, sphere, false, 2, lod2 })!;
                            bool v3 = (bool)inFrustumAndRange5.Invoke(null, new object[] { frustum, sphere, false, 3, lod3 })!;
                            bool s2 = (bool)inShadowPass3.Invoke(null, new object[] { true, frustum, lod2 })!;
                            bool s3 = (bool)inShadowPass3.Invoke(null, new object[] { true, frustum, lod3 })!;
                            if (d * d < viewDistSq)
                            {
                                Assert.True(v2 ^ v3, $"patched API simd={simd} rev d={d}: lod2={v2} lod3={v3}");
                                Assert.Equal(v2, s2);
                                Assert.Equal(v3, s3);
                            }
                            else
                            {
                                Assert.False(v2 || v3, $"patched API simd={simd} rev d={d}: expected hidden beyond ViewDistance");
                                Assert.True(s2 ^ s3, $"patched API shadow simd={simd} rev d={d}: expected strictly one shadow LOD");
                            }
                        }
                    }
                }
                finally
                {
                    setChisel.Invoke(null, new object[] { lod2, false });
                    setChisel.Invoke(null, new object[] { lod3, false });
                }
            }
            finally
            {
                alc.Unload();
            }
        }
        finally
        {
            if (tempPatchedApiPath != null && File.Exists(tempPatchedApiPath))
            {
                File.Delete(tempPatchedApiPath);
            }
        }
    }

    [Fact]
    public void TryFrustumCullSortedOpaque_AllocatesZeroBytes_InSteadyState()
    {
        bool origSimd = OptimumConfig.SimdCullingEnabled;
        bool origSort = OptimumConfig.FrontToBackChunkSortEnabled;
        bool origBuckets = OptimumConfig.ChunkFaceBucketCullEnabled;
        bool origKometDetected = OptimumConfig.KometDetected;
        try
        {
            OptimumConfig.SimdCullingEnabled = true;
            OptimumConfig.FrontToBackChunkSortEnabled = false;
            OptimumConfig.ChunkFaceBucketCullEnabled = false;
            OptimumConfig.KometDetected = false;

            var harness = new SortTestHarness();
            var pool = MeshDataPool.AllocateNewPool(harness.Api, 1024, 1536, 64);
            var frustum = CreateOpenFrustum();

            for (int i = 0; i < 8; i++)
            {
                var loc = pool.TryAdd(harness.Api, CreateTestMesh(16, 24), new Vec3i(0, 0, 0), 0, MakeSphere(i * 32, 0, 0, 16f))!;
                loc.CullVisible = new Bools(true, true);
                loc.LodLevel = 1;
            }

            // Warm up PoolCullState and both Flagged / NextFlagged list capacities.
            for (int w = 0; w < 4; w++)
            {
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
            }

            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                Assert.True(OptimumMeshPoolSort.TryFrustumCullSortedOpaque(pool, frustum, EnumFrustumCullMode.CullNormal));
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

            Assert.Equal(0L, allocated);
        }
        finally
        {
            OptimumConfig.SimdCullingEnabled = origSimd;
            OptimumConfig.FrontToBackChunkSortEnabled = origSort;
            OptimumConfig.ChunkFaceBucketCullEnabled = origBuckets;
            OptimumConfig.KometDetected = origKometDetected;
        }
    }

    private static Sphere MakeSphere(float x, float y, float z, float r) => new Sphere(x, y, z, r, r, r);

    private static T CreateStub<T>(params (string Method, object? Value)[] overrides) where T : class
    {
        var map = overrides.ToDictionary(x => x.Method, x => x.Value);
        var proxy = DispatchProxy.Create<T, InterceptorProxy>();
        ((InterceptorProxy)(object)proxy).Handler = (m, _) => map.TryGetValue(m.Name, out var v) ? v : null;
        return proxy;
    }

    private sealed class GlEarlyZHarness
    {
        private sealed class GlMeshRef : MeshRef
        {
            public int Vao;
            public int Vbo;
            public int Ebo;
            public override bool Initialized => !Disposed;
        }

        internal readonly ICoreClientAPI Api;

        public GlEarlyZHarness()
        {
            var shader = CreateStub<IShaderProgram>();
            var logger = CreateStub<ILogger>();
            var world = CreateStub<IClientWorldAccessor>(("get_Logger", logger));

            var renderProxy = DispatchProxy.Create<IRenderAPI, InterceptorProxy>();
            ((InterceptorProxy)(object)renderProxy).Handler = (method, args) =>
            {
                switch (method.Name)
                {
                    case "get_UseSSBOs":
                        return false;
                    case "get_CurrentActiveShader":
                        return shader;
                    case "AllocateEmptyMesh":
                    {
                        int vao = GL.GenVertexArray();
                        int vbo = GL.GenBuffer();
                        int ebo = GL.GenBuffer();
                        int xyzBytes = (int)args![0]!;
                        int idxBytes = (int)args[5]!;
                        GL.BindVertexArray(vao);
                        GL.BindBuffer(BufferTarget.ArrayBuffer, vbo);
                        GL.BufferData(BufferTarget.ArrayBuffer, xyzBytes, IntPtr.Zero, BufferUsageHint.DynamicDraw);
                        GL.VertexAttribPointer(0, 3, VertexAttribPointerType.Float, false, 12, 0);
                        GL.EnableVertexAttribArray(0);
                        GL.BindBuffer(BufferTarget.ElementArrayBuffer, ebo);
                        GL.BufferData(BufferTarget.ElementArrayBuffer, idxBytes, IntPtr.Zero, BufferUsageHint.DynamicDraw);
                        GL.BindVertexArray(0);
                        return new GlMeshRef { Vao = vao, Vbo = vbo, Ebo = ebo };
                    }
                    case "UpdateChunkMesh":
                    {
                        var mr = (GlMeshRef)args![0]!;
                        var md = (MeshData)args[1]!;
                        GL.BindBuffer(BufferTarget.ArrayBuffer, mr.Vbo);
                        GL.BufferSubData(BufferTarget.ArrayBuffer, (IntPtr)md.XyzOffset, md.VerticesCount * 12, md.xyz);
                        GL.BindBuffer(BufferTarget.ElementArrayBuffer, mr.Ebo);
                        GL.BufferSubData(BufferTarget.ElementArrayBuffer, (IntPtr)md.IndicesOffset, md.IndicesCount * 4, md.Indices);
                        GL.BindBuffer(BufferTarget.ArrayBuffer, 0);
                        GL.BindBuffer(BufferTarget.ElementArrayBuffer, 0);
                        return null;
                    }
                    case "RenderMesh":
                    {
                        var mr = (GlMeshRef)args![0]!;
                        int[] starts = (int[])args[1]!;
                        int[] sizes = (int[])args[2]!;
                        int groupCount = (int)args[3]!;
                        var offsets = new IntPtr[groupCount];
                        for (int i = 0; i < groupCount; i++) offsets[i] = (IntPtr)starts[i * 2];
                        GL.BindVertexArray(mr.Vao);
                        GL.MultiDrawElements(PrimitiveType.Triangles, sizes, DrawElementsType.UnsignedInt, offsets, groupCount);
                        GL.BindVertexArray(0);
                        return null;
                    }
                    case "DeleteMesh":
                    {
                        if (args![0] is GlMeshRef mr && !mr.Disposed)
                        {
                            GL.DeleteVertexArray(mr.Vao);
                            GL.DeleteBuffer(mr.Vbo);
                            GL.DeleteBuffer(mr.Ebo);
                            mr.Dispose();
                        }
                        return null;
                    }
                    default:
                        return null;
                }
            };

            var capiProxy = DispatchProxy.Create<ICoreClientAPI, InterceptorProxy>();
            ((InterceptorProxy)(object)capiProxy).Handler = (m, _) => m.Name switch
            {
                "get_Render" => renderProxy,
                "get_World" => world,
                "get_Logger" => logger,
                _ => null,
            };
            Api = capiProxy;
        }
    }

    private sealed class PatchedSortLoadContext : AssemblyLoadContext
    {
        private readonly Dictionary<string, Assembly> cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly string patchedApiPath;
        private readonly string contractsPath;
        private readonly string depsDir;

        public PatchedSortLoadContext(string patchedApiPath, string contractsPath)
            : base("PatchedMeshPoolSortTestAlc", isCollectible: false)
        {
            this.patchedApiPath = patchedApiPath;
            this.contractsPath = contractsPath;
            this.depsDir = Path.GetDirectoryName(contractsPath)!;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            string? simpleName = assemblyName.Name;
            if (string.IsNullOrEmpty(simpleName)) return null;
            if (cache.TryGetValue(simpleName, out var cached)) return cached;

            string? path = simpleName.ToLowerInvariant() switch
            {
                "vintagestoryapi" => patchedApiPath,
                "optimum.api.contracts" => contractsPath,
                _ => File.Exists(Path.Combine(depsDir, simpleName + ".dll")) ? Path.Combine(depsDir, simpleName + ".dll") : null,
            };

            if (path == null) return null;
            var loaded = LoadFromStream(new MemoryStream(File.ReadAllBytes(path)));
            cache[simpleName] = loaded;
            return loaded;
        }
    }

    private static void VerifyPatchedVanillaSort(Assembly patchedApi, Assembly patchedContracts)
    {
        Type configType = patchedContracts.GetType("Vintagestory.API.Config.OptimumConfig", true)!;
        Type sortType = patchedContracts.GetType("Vintagestory.API.Config.OptimumMeshPoolSort", true)!;
        configType.GetField("FrontToBackChunkSortEnabled", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, true);

        Type capiType = patchedApi.GetType("Vintagestory.API.Client.ICoreClientAPI", true)!;
        Type renderType = patchedApi.GetType("Vintagestory.API.Client.IRenderAPI", true)!;
        Type worldType = patchedApi.GetType("Vintagestory.API.Client.IClientWorldAccessor", true)!;
        Type loggerType = patchedApi.GetType("Vintagestory.API.Common.ILogger", true)!;
        Type shaderType = patchedApi.GetType("Vintagestory.API.Client.IShaderProgram", true)!;
        Type meshRefBaseType = patchedApi.GetType("Vintagestory.API.Client.MeshRef", true)!;
        Type masterType = patchedApi.GetType("Vintagestory.API.Client.MeshDataPoolMasterManager", true)!;
        Type managerType = patchedApi.GetType("Vintagestory.API.Client.MeshDataPoolManager", true)!;
        Type meshDataType = patchedApi.GetType("Vintagestory.API.Client.MeshData", true)!;
        Type frustumType = patchedApi.GetType("Vintagestory.API.Client.FrustumCulling", true)!;
        Type vec3iType = patchedApi.GetType("Vintagestory.API.MathTools.Vec3i", true)!;
        Type vec3dType = patchedApi.GetType("Vintagestory.API.MathTools.Vec3d", true)!;
        Type blockPosType = patchedApi.GetType("Vintagestory.API.MathTools.BlockPos", true)!;
        Type sphereType = patchedApi.GetType("Vintagestory.API.MathTools.Sphere", true)!;
        Type boolsType = patchedApi.GetType("Vintagestory.API.Datastructures.Bools", true)!;
        Type cullModeEnum = patchedApi.GetType("Vintagestory.API.Client.EnumFrustumCullMode", true)!;
        Type mat4dType = patchedApi.GetType("Vintagestory.API.MathTools.Mat4d", true)!;

        var asmBuilder = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("PatchedSortDyn"), AssemblyBuilderAccess.Run);
        var modBuilder = asmBuilder.DefineDynamicModule("PatchedSortMod");

        var mrTb = modBuilder.DefineType("TestSortMeshRef", System.Reflection.TypeAttributes.Public, meshRefBaseType);
        var tagField = mrTb.DefineField("PoolTag", typeof(int), System.Reflection.FieldAttributes.Public);
        var getInit = mrTb.DefineMethod(
            "get_Initialized",
            System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual | System.Reflection.MethodAttributes.SpecialName | System.Reflection.MethodAttributes.HideBySig,
            typeof(bool),
            Type.EmptyTypes);
        var initIl = getInit.GetILGenerator();
        initIl.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_1);
        initIl.Emit(System.Reflection.Emit.OpCodes.Ret);
        mrTb.DefineMethodOverride(getInit, meshRefBaseType.GetProperty("Initialized")!.GetMethod!);
        Type concreteMeshRef = mrTb.CreateType()!;
        FieldInfo concreteTagField = concreteMeshRef.GetField("PoolTag")!;

        int nextPoolTag = 0;
        var drawLog = new List<(int tag, int[] starts)>();

        System.Func<object> allocFn = () =>
        {
            object mr = Activator.CreateInstance(concreteMeshRef)!;
            concreteTagField.SetValue(mr, nextPoolTag++);
            return mr;
        };
        System.Action<object, int[], int[], int> renderFn = (mr, starts, _, gc) =>
        {
            int tag = (int)concreteTagField.GetValue(mr)!;
            var copied = new int[gc];
            for (int i = 0; i < gc; i++) copied[i] = starts[i * 2];
            drawLog.Add((tag, copied));
        };

        object logger = EmitStub(modBuilder, "SortLogger", loggerType);
        object shader = EmitStub(modBuilder, "SortShader", shaderType);
        object world = EmitStub(modBuilder, "SortWorld", worldType, ("get_Logger", logger));
        object render = EmitRenderStub(modBuilder, renderType, shader, allocFn, renderFn);
        object capi = EmitStub(modBuilder, "SortCapi", capiType, ("get_Render", render), ("get_World", world), ("get_Logger", logger));

        object frustum = Activator.CreateInstance(frustumType)!;
        frustumType.GetMethod("UpdateViewDistance")!.Invoke(frustum, new object[] { 2000 });
        frustumType.GetField("lod2BiasSq")!.SetValue(frustum, double.MaxValue);
        double[] proj = (double[])mat4dType.GetMethod("Create", Type.EmptyTypes)!.Invoke(null, null)!;
        mat4dType.GetMethod("Ortho")!.Invoke(null, new object[] { proj, -5000d, 5000d, -5000d, 5000d, -5000d, 5000d });
        double[] cam = (double[])mat4dType.GetMethod("Create", Type.EmptyTypes)!.Invoke(null, null)!;
        object zeroBlockPos = Activator.CreateInstance(blockPosType, 0, 0, 0)!;
        frustumType.GetMethod("CalcFrustumEquations")!.Invoke(frustum, new[] { zeroBlockPos, proj, cam });

        object master = Activator.CreateInstance(masterType, capi)!;
        object manager = Activator.CreateInstance(managerType, master, frustum, capi, 1024, 1536, 64, null, null, null, null)!;

        MethodInfo addModel = managerType.GetMethod("AddModel")!;
        MethodInfo renderMethod = managerType.GetMethod("Render")!;
        FieldInfo cullVisibleField = patchedApi.GetType("Vintagestory.API.Client.ModelDataPoolLocation", true)!.GetField("CullVisible")!;
        FieldInfo lodField = patchedApi.GetType("Vintagestory.API.Client.ModelDataPoolLocation", true)!.GetField("LodLevel")!;
        FieldInfo startsField = patchedApi.GetType("Vintagestory.API.Client.ModelDataPoolLocation", true)!.GetField("IndicesStart")!;

        int AddLoc(int ox, float sx)
        {
            object md = Activator.CreateInstance(meshDataType, 16, 24, false, true, true, true)!;
            meshDataType.GetField("VerticesCount")!.SetValue(md, 16);
            meshDataType.GetField("IndicesCount")!.SetValue(md, 24);
            object loc = addModel.Invoke(manager, new[]
            {
                md,
                Activator.CreateInstance(vec3iType, ox, 0, 0)!,
                0,
                Activator.CreateInstance(sphereType, sx, 0f, 0f, 16f, 16f, 16f)!,
            })!;
            cullVisibleField.SetValue(loc, Activator.CreateInstance(boolsType, true, true));
            lodField.SetValue(loc, 1);
            return (int)startsField.GetValue(loc)! * 4;
        }

        // Pool 0 @ 400m, Pool 1 @ 50m (spans @ 90m, 30m), Pool 2 @ 200m
        AddLoc(0, 400f);
        int p1Far = AddLoc(6000, 90f);
        int p1Near = AddLoc(6000, 30f);
        AddLoc(12000, 200f);

        object camPos = Activator.CreateInstance(vec3dType, 0d, 0d, 0d)!;
        object cullNormal = Enum.ToObject(cullModeEnum, 1);
        MethodInfo setPass = sortType.GetMethod("SetOpaqueEarlyZPass")!;

        // 1. Inside opaque pass -> Expect Pool 1 (spans [p1Near, p1Far]), Pool 2, Pool 0
        setPass.Invoke(null, new object[] { true });
        try
        {
            renderMethod.Invoke(manager, new[] { camPos, "origin", cullNormal });
        }
        finally
        {
            setPass.Invoke(null, new object[] { false });
        }

        Assert.Equal(new[] { 1, 2, 0 }, drawLog.Select(d => d.tag).ToArray());
        Assert.Equal(new[] { p1Near, p1Far }, drawLog[0].starts);

        // 2. Outside opaque pass -> Expect original pool order [0, 1, 2] and contiguous spans [p1Far, p1Near] coalesced to [p1Far]
        drawLog.Clear();
        renderMethod.Invoke(manager, new[] { camPos, "origin", cullNormal });
        Assert.Equal(new[] { 0, 1, 2 }, drawLog.Select(d => d.tag).ToArray());
        Assert.Equal(new[] { p1Far }, drawLog[1].starts);

        // 3. Issue #808: SimdCulling = false with sort disabled falls back to vanilla FrustumCull with zero SIMD batch counts
        Type diagType = patchedContracts.GetType("Vintagestory.API.Config.OptimumDiagnostics", true)!;
        FieldInfo simdEnabledField = configType.GetField("SimdCullingEnabled", BindingFlags.Public | BindingFlags.Static)!;
        FieldInfo sortEnabledField = configType.GetField("FrontToBackChunkSortEnabled", BindingFlags.Public | BindingFlags.Static)!;
        simdEnabledField.SetValue(null, false);
        sortEnabledField.SetValue(null, false);
        diagType.GetMethod("ResetSimdFrustumCounters", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);

        drawLog.Clear();
        renderMethod.Invoke(manager, new[] { camPos, "origin", cullNormal });
        Assert.Equal(new[] { 0, 1, 2 }, drawLog.Select(d => d.tag).ToArray());
        long simdTests = (long)diagType.GetProperty("SimdFrustumTests", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;
        Assert.Equal(0L, simdTests);
    }

    private static IEnumerable<Type> CollectAllInterfaces(Type iface)
    {
        var seen = new HashSet<Type> { iface };
        var q = new Queue<Type>();
        q.Enqueue(iface);
        while (q.Count > 0)
        {
            foreach (var p in q.Dequeue().GetInterfaces())
            {
                if (seen.Add(p)) q.Enqueue(p);
            }
        }
        return seen;
    }

    private static object EmitStub(ModuleBuilder modBuilder, string name, Type iface, params (string Method, object Value)[] getters)
    {
        var tb = modBuilder.DefineType(name, System.Reflection.TypeAttributes.Public, typeof(object), new[] { iface });
        var fields = new Dictionary<string, FieldBuilder>();
        foreach (var (mName, _) in getters)
        {
            fields[mName] = tb.DefineField("f_" + mName, typeof(object), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);
        }

        foreach (var itf in CollectAllInterfaces(iface))
        {
            foreach (var m in itf.GetMethods())
            {
                EmitMethod(tb, m, il =>
                {
                    if (fields.TryGetValue(m.Name, out var field))
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, field);
                        il.Emit(System.Reflection.Emit.OpCodes.Castclass, m.ReturnType);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    return false;
                });
            }
        }

        Type built = tb.CreateType()!;
        foreach (var (mName, val) in getters)
        {
            built.GetField("f_" + mName)!.SetValue(null, val);
        }
        return Activator.CreateInstance(built)!;
    }

    private static object EmitRenderStub(
        ModuleBuilder modBuilder,
        Type renderType,
        object shaderObj,
        System.Func<object> allocFn,
        System.Action<object, int[], int[], int> renderFn)
    {
        var tb = modBuilder.DefineType("SortStubRender", System.Reflection.TypeAttributes.Public, typeof(object), new[] { renderType });
        var shaderF = tb.DefineField("f_shader", typeof(object), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);
        var allocF = tb.DefineField("f_alloc", typeof(System.Func<object>), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);
        var renderF = tb.DefineField("f_render", typeof(System.Action<object, int[], int[], int>), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);

        foreach (var itf in CollectAllInterfaces(renderType))
        {
            foreach (var m in itf.GetMethods())
            {
                EmitMethod(tb, m, il =>
                {
                    if (m.Name == "get_CurrentActiveShader")
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, shaderF);
                        il.Emit(System.Reflection.Emit.OpCodes.Castclass, m.ReturnType);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    if (m.Name == "AllocateEmptyMesh")
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, allocF);
                        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, typeof(System.Func<object>).GetMethod("Invoke")!);
                        il.Emit(System.Reflection.Emit.OpCodes.Castclass, m.ReturnType);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    if (m.Name == "RenderMesh" && m.GetParameters().Length >= 4)
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, renderF);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_3);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_S, (byte)4);
                        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, typeof(System.Action<object, int[], int[], int>).GetMethod("Invoke")!);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    return false;
                });
            }
        }

        Type built = tb.CreateType()!;
        built.GetField("f_shader")!.SetValue(null, shaderObj);
        built.GetField("f_alloc")!.SetValue(null, allocFn);
        built.GetField("f_render")!.SetValue(null, renderFn);
        return Activator.CreateInstance(built)!;
    }

    private static void EmitMethod(TypeBuilder tb, MethodInfo m, System.Func<ILGenerator, bool> custom)
    {
        var mb = tb.DefineMethod(
            m.Name,
            System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual | System.Reflection.MethodAttributes.NewSlot | System.Reflection.MethodAttributes.HideBySig | System.Reflection.MethodAttributes.Final,
            m.ReturnType,
            m.GetParameters().Select(p => p.ParameterType).ToArray());
        if (m.IsGenericMethodDefinition)
        {
            mb.DefineGenericParameters(m.GetGenericArguments().Select(g => g.Name).ToArray());
        }
        var il = mb.GetILGenerator();
        if (!custom(il))
        {
            if (m.ReturnType == typeof(void)) il.Emit(System.Reflection.Emit.OpCodes.Ret);
            else if (!m.ReturnType.IsValueType) { il.Emit(System.Reflection.Emit.OpCodes.Ldnull); il.Emit(System.Reflection.Emit.OpCodes.Ret); }
            else
            {
                var local = il.DeclareLocal(m.ReturnType);
                il.Emit(System.Reflection.Emit.OpCodes.Ldloca_S, local);
                il.Emit(System.Reflection.Emit.OpCodes.Initobj, m.ReturnType);
                il.Emit(System.Reflection.Emit.OpCodes.Ldloc, local);
                il.Emit(System.Reflection.Emit.OpCodes.Ret);
            }
        }
        tb.DefineMethodOverride(mb, m);
    }
}
