using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using Mono.Cecil;
using Optimum.Patcher;
using Vintagestory.API.Client;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Vintagestory.API.MathTools;
using Xunit;

namespace Optimum.Tests;

[Collection("OptimumConfig")]
public sealed class MeshPoolDiagnosticsDeliveryTests
{
    private const int BytesPerVertex = MeshData.XyzSize + MeshData.UvSize + MeshData.RgbaSize + MeshData.FlagsSize;
    private const int BytesPerIndex = MeshData.IndexSize;

    [Fact]
    public void OptimumDiagnostics_NonPositiveRenderCullAndUploadInputsDoNotCorruptCounters()
    {
        OptimumDiagnostics.ResetChunkRender();
        OptimumDiagnostics.ResetChunkUpload();
        try
        {
            OptimumDiagnostics.RecordChunkRenderPass(3, 2);
            OptimumDiagnostics.RecordChunkFrustumCullTicks(500);
            OptimumDiagnostics.RecordChunkUpload(1024, 250);

            OptimumDiagnostics.RecordChunkRenderPass(0, 0);
            OptimumDiagnostics.RecordChunkRenderPass(-5, -10);
            OptimumDiagnostics.RecordChunkRenderPass(int.MinValue, int.MinValue);

            OptimumDiagnostics.RecordChunkFrustumCullTicks(0);
            OptimumDiagnostics.RecordChunkFrustumCullTicks(-100);
            OptimumDiagnostics.RecordChunkFrustumCullTicks(long.MinValue);

            OptimumDiagnostics.RecordChunkUpload(0, 0);
            OptimumDiagnostics.RecordChunkUpload(-50, -25);
            OptimumDiagnostics.RecordChunkUpload(int.MinValue, long.MinValue);

            Assert.Equal(3L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkPoolsRendered"));
            Assert.Equal(2L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkPoolsCulled"));
            Assert.Equal(500L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkFrustumCullTicks"));
            Assert.Equal(4L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadCalls"));
            Assert.Equal(1024L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadBytes"));
            Assert.Equal(250L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadTicks"));
        }
        finally
        {
            OptimumDiagnostics.ResetChunkUpload();
            OptimumDiagnostics.ResetChunkRender();
        }
    }

    [Fact]
    public void UpdateChunkMeshWithDiagnostics_RecordsBytesClampsOverflowAndSkipsFailedUploads()
    {
        OptimumDiagnostics.ResetChunkRender();
        OptimumDiagnostics.ResetChunkUpload();
        try
        {
            var asmBuilder = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("DirectUploadDiagDyn"), AssemblyBuilderAccess.RunAndCollect);
            var modBuilder = asmBuilder.DefineDynamicModule("DirectUploadDiagMod");

            int uploadCalls = 0;
            bool throwOnUpload = false;
            var shader = EmitStub(modBuilder, "DirectShader", typeof(IShaderProgram));
            var render = (IRenderAPI)EmitRenderStub(
                modBuilder,
                "DirectRenderStub",
                typeof(IRenderAPI),
                shader,
                () => new StubMeshRef(),
                (_, _) =>
                {
                    if (throwOnUpload)
                    {
                        throw new InvalidOperationException("Simulated upload failure");
                    }
                    uploadCalls++;
                },
                (_, _, _, _) => { });
            var meshRef = new StubMeshRef();

            var normalMesh = new MeshData(100, 150, false, true, true, true)
            {
                VerticesCount = 100,
                IndicesCount = 150,
            };

            // Null render throws NullReferenceException identically to vanilla without incrementing upload counters.
            Assert.Throws<NullReferenceException>(() =>
                OptimumMeshPoolLifecycle.UpdateChunkMeshWithDiagnostics(null!, meshRef, normalMesh));
            Assert.Equal(0L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadCalls"));
            Assert.Equal(0L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadBytes"));

            OptimumMeshPoolLifecycle.UpdateChunkMeshWithDiagnostics(render, meshRef, normalMesh);
            Assert.Equal(1, uploadCalls);
            Assert.Equal(1L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadCalls"));
            Assert.Equal(100L * BytesPerVertex + 150L * BytesPerIndex, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadBytes"));

            // Null MeshData still forwards to UpdateChunkMesh and records zero bytes cleanly.
            OptimumMeshPoolLifecycle.UpdateChunkMeshWithDiagnostics(render, meshRef, null);
            Assert.Equal(2L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadCalls"));
            Assert.Equal(100L * BytesPerVertex + 150L * BytesPerIndex, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadBytes"));

            // Negative counts clamp to zero without decreasing accumulated bytes.
            var negativeMesh = new MeshData(4, 6, false, true, true, true)
            {
                VerticesCount = -10,
                IndicesCount = -20,
            };
            OptimumMeshPoolLifecycle.UpdateChunkMeshWithDiagnostics(render, meshRef, negativeMesh);
            Assert.Equal(3L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadCalls"));
            Assert.Equal(100L * BytesPerVertex + 150L * BytesPerIndex, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadBytes"));

            // Overflowing counts clamp to int.MaxValue rather than wrapping negative.
            var hugeMesh = new MeshData(4, 6, false, true, true, true)
            {
                VerticesCount = int.MaxValue,
                IndicesCount = int.MaxValue,
            };
            long bytesBeforeHuge = ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadBytes");
            OptimumMeshPoolLifecycle.UpdateChunkMeshWithDiagnostics(render, meshRef, hugeMesh);
            Assert.Equal(4L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadCalls"));
            Assert.Equal(bytesBeforeHuge + int.MaxValue, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadBytes"));

            // Throwing UpdateChunkMesh propagates and does not record a completed upload.
            throwOnUpload = true;
            Assert.Throws<InvalidOperationException>(() =>
                OptimumMeshPoolLifecycle.UpdateChunkMeshWithDiagnostics(render, meshRef, normalMesh));
            Assert.Equal(4L, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadCalls"));
            Assert.Equal(bytesBeforeHuge + int.MaxValue, ReadDiagCounter(typeof(OptimumDiagnostics), "_chunkUploadBytes"));
        }
        finally
        {
            OptimumDiagnostics.ResetChunkUpload();
            OptimumDiagnostics.ResetChunkRender();
        }
    }

    [Fact]
    public void SourceBuild_AddModelRecordsSinglePoolAllocationWithoutDoubleCounting()
    {
        bool origStreamEnabled = OptimumChunkStreamStats.Enabled;
        OptimumChunkStreamStats.Reset();
        OptimumDiagnostics.ResetMeshPoolReclaimCounters();
        try
        {
            OptimumChunkStreamStats.Enabled = true;
            var asmBuilder = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("SourcePoolAllocDyn"), AssemblyBuilderAccess.RunAndCollect);
            var modBuilder = asmBuilder.DefineDynamicModule("SourcePoolAllocMod");

            var logger = EmitStub(modBuilder, "SrcLogger", typeof(ILogger));
            var shader = EmitStub(modBuilder, "SrcShader", typeof(IShaderProgram));
            var world = EmitStub(modBuilder, "SrcWorld", typeof(IClientWorldAccessor), ("get_Logger", logger));
            var render = EmitRenderStub(
                modBuilder,
                "SrcRenderStub",
                typeof(IRenderAPI),
                shader,
                () => new StubMeshRef(),
                (_, _) => { },
                (_, _, _, _) => { });
            var capi = (ICoreClientAPI)EmitStub(
                modBuilder,
                "SrcCapi",
                typeof(ICoreClientAPI),
                ("get_Render", render),
                ("get_World", world),
                ("get_Logger", logger));

            var master = new MeshDataPoolMasterManager(capi);
            var frustum = new FrustumCulling();
            var manager = new MeshDataPoolManager(master, frustum, capi, 256, 384, 64);

            var mesh = new MeshData(16, 24, false, true, true, true)
            {
                VerticesCount = 16,
                IndicesCount = 24,
            };

            var loc = manager.AddModel(mesh, new Vec3i(0, 0, 0), 0, new Sphere(0f, 0f, 0f, 16f, 16f, 16f));
            Assert.NotNull(loc);
            Assert.Equal(1L, OptimumDiagnostics.MeshPoolsAllocated);

            var metrics = new Dictionary<string, double>();
            OptimumChunkStreamStats.AddMetrics(metrics);
            Assert.Equal(1d, metrics["stream.poolAllocations.count"]);
            Assert.Contains("poolAllocs=1", OptimumChunkStreamStats.GetSummary());
        }
        finally
        {
            OptimumChunkStreamStats.Enabled = origStreamEnabled;
            OptimumChunkStreamStats.Reset();
            OptimumDiagnostics.ResetMeshPoolReclaimCounters();
            OptimumDiagnostics.ResetChunkUpload();
        }
    }

    [Fact]
    public void ApiPatcher_PatchMeshDataPoolUploadDiagnostics_IsIdempotentAndRewritesInsertAtCallSite()
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string vanillaApiPath = PatchReader.FindRepositoryFile(".vanilla/win-x64/runtime-donors/VintagestoryAPI.dll");
        string contractsPath = PatchReader.FindRepositoryFile($"bin/{configuration}/net10.0/Optimum.Api.Contracts.dll");

        using var vanilla = AssemblyDefinition.ReadAssembly(vanillaApiPath);
        using var contracts = AssemblyDefinition.ReadAssembly(contractsPath);

        int applied = ApiPatcher.PatchMeshDataPoolUploadDiagnostics(vanilla.MainModule, contracts.MainModule);
        Assert.Equal(1, applied);
        Assert.Equal(1, ApiPatcher.PatchMeshDataPoolUploadDiagnostics(vanilla.MainModule, contracts.MainModule));

        var poolType = vanilla.MainModule.GetType("Vintagestory.API.Client.MeshDataPool");
        var insertAt = poolType.Methods.Single(m => m.Name == "InsertAt" && m.Parameters.Count == 7);

        int bridgeCalls = insertAt.Body.Instructions.Count(ins =>
            ins.OpCode == Mono.Cecil.Cil.OpCodes.Call &&
            ins.Operand is MethodReference callee &&
            callee.Name == nameof(OptimumMeshPoolLifecycle.UpdateChunkMeshWithDiagnostics) &&
            callee.DeclaringType.FullName == "Vintagestory.API.Config.OptimumMeshPoolLifecycle");
        int remainingRawCalls = insertAt.Body.Instructions.Count(ins =>
            ins.OpCode == Mono.Cecil.Cil.OpCodes.Callvirt &&
            ins.Operand is MethodReference callee &&
            callee.Name == "UpdateChunkMesh" &&
            callee.DeclaringType.FullName == "Vintagestory.API.Client.IRenderAPI");

        Assert.Equal(1, bridgeCalls);
        Assert.Equal(0, remainingRawCalls);
        Assert.Empty(IlStackVerifier.VerifyModule(vanilla.MainModule));
        Assert.Empty(SelfConsistencyVerifier.VerifySelfReferences(vanilla.MainModule));
    }

    [Fact]
    public void ApiPatcher_PatchedVanillaApi_ReportsUploadRenderCullAndMiniDimDiagnosticsWithDefaultSettings()
    {
        string configuration = new DirectoryInfo(AppContext.BaseDirectory).Parent!.Name;
        string vanillaApiPath = PatchReader.FindRepositoryFile(".vanilla/win-x64/runtime-donors/VintagestoryAPI.dll");
        string contractsPath = PatchReader.FindRepositoryFile($"bin/{configuration}/net10.0/Optimum.Api.Contracts.dll");

        string tempDir = Path.Combine(AppContext.BaseDirectory, "meshpool-diag-patch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        string patchedApiPath = Path.Combine(tempDir, "VintagestoryAPI-patched.dll");
        PatchedDiagnosticsLoadContext? alc = null;
        try
        {
            Assert.True(ApiPatcher.Patch(vanillaApiPath, contractsPath, patchedApiPath));
            using (var patchedDef = AssemblyDefinition.ReadAssembly(patchedApiPath))
            {
                Assert.Empty(IlStackVerifier.VerifyModule(patchedDef.MainModule));
                Assert.Empty(SelfConsistencyVerifier.VerifySelfReferences(patchedDef.MainModule));
            }

            alc = new PatchedDiagnosticsLoadContext(patchedApiPath, contractsPath);
            Assembly patchedApi;
            Assembly patchedContracts;
            using (var apiStream = new MemoryStream(File.ReadAllBytes(patchedApiPath)))
            {
                patchedApi = alc.LoadFromStream(apiStream);
            }
            using (var contractsStream = new MemoryStream(File.ReadAllBytes(contractsPath)))
            {
                patchedContracts = alc.LoadFromStream(contractsStream);
            }
            VerifyPatchedVanillaDiagnostics(patchedApi, patchedContracts);
        }
        finally
        {
            alc?.Unload();
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private static void VerifyPatchedVanillaDiagnostics(Assembly patchedApi, Assembly patchedContracts)
    {
        Type configType = patchedContracts.GetType("Vintagestory.API.Config.OptimumConfig", true)!;
        Type diagType = patchedContracts.GetType("Vintagestory.API.Config.OptimumDiagnostics", true)!;
        Type streamStatsType = patchedContracts.GetType("Vintagestory.API.Config.OptimumChunkStreamStats", true)!;
        Type sortType = patchedContracts.GetType("Vintagestory.API.Config.OptimumMeshPoolSort", true)!;

        // Default production flags: front-to-back sort and face-bucket cull disabled, SIMD culling enabled.
        configType.GetField("FrontToBackChunkSortEnabled", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, false);
        configType.GetField("ChunkFaceBucketCullEnabled", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, false);
        configType.GetField("SimdCullingEnabled", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, true);
        streamStatsType.GetField("Enabled", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, true);

        diagType.GetMethod("ResetAllCounters", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
        streamStatsType.GetMethod("Reset", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);

        Type capiType = patchedApi.GetType("Vintagestory.API.Client.ICoreClientAPI", true)!;
        Type renderType = patchedApi.GetType("Vintagestory.API.Client.IRenderAPI", true)!;
        Type worldType = patchedApi.GetType("Vintagestory.API.Client.IClientWorldAccessor", true)!;
        Type loggerType = patchedApi.GetType("Vintagestory.API.Common.ILogger", true)!;
        Type shaderType = patchedApi.GetType("Vintagestory.API.Client.IShaderProgram", true)!;
        Type settingsType = patchedApi.GetType("Vintagestory.API.Client.ISettings", true)!;
        Type settingsFloatType = settingsType.GetProperty("Float")!.PropertyType;
        Type miniDimType = patchedApi.GetType("Vintagestory.API.Common.IMiniDimension", true)!;
        Type meshRefBaseType = patchedApi.GetType("Vintagestory.API.Client.MeshRef", true)!;
        Type masterType = patchedApi.GetType("Vintagestory.API.Client.MeshDataPoolMasterManager", true)!;
        Type managerType = patchedApi.GetType("Vintagestory.API.Client.MeshDataPoolManager", true)!;
        Type meshDataType = patchedApi.GetType("Vintagestory.API.Client.MeshData", true)!;
        Type frustumType = patchedApi.GetType("Vintagestory.API.Client.FrustumCulling", true)!;
        Type vec3iType = patchedApi.GetType("Vintagestory.API.MathTools.Vec3i", true)!;
        Type vec3dType = patchedApi.GetType("Vintagestory.API.MathTools.Vec3d", true)!;
        Type fastVec3dType = patchedApi.GetType("Vintagestory.API.MathTools.FastVec3d", true)!;
        Type blockPosType = patchedApi.GetType("Vintagestory.API.MathTools.BlockPos", true)!;
        Type sphereType = patchedApi.GetType("Vintagestory.API.MathTools.Sphere", true)!;
        Type boolsType = patchedApi.GetType("Vintagestory.API.Datastructures.Bools", true)!;
        Type cullModeEnum = patchedApi.GetType("Vintagestory.API.Client.EnumFrustumCullMode", true)!;
        Type mat4dType = patchedApi.GetType("Vintagestory.API.MathTools.Mat4d", true)!;

        var asmBuilder = AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("PatchedDiagDyn"), AssemblyBuilderAccess.RunAndCollect);
        var modBuilder = asmBuilder.DefineDynamicModule("PatchedDiagMod");

        var mrTb = modBuilder.DefineType("TestDiagMeshRef", System.Reflection.TypeAttributes.Public, meshRefBaseType);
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

        bool failUpload = false;
        int renderCalls = 0;
        var matrixUniformCalls = new List<(string Name, float[] Matrix)>();
        var floatUniformCalls = new List<(string Name, float Value)>();
        float[] miniDimTransform = new float[16];
        miniDimTransform[0] = 2f;

        System.Func<object> allocFn = () => Activator.CreateInstance(concreteMeshRef)!;
        System.Action<object, object> updateFn = (_, _) =>
        {
            if (failUpload)
            {
                throw new InvalidOperationException("Simulated upload failure");
            }
        };
        System.Action<object, int[], int[], int> renderFn = (_, _, _, _) => renderCalls++;

        object zeroBlockPos = Activator.CreateInstance(blockPosType, 0, 0, 0)!;
        object zeroFastVec = Activator.CreateInstance(fastVec3dType, 0d, 0d, 0d)!;
        object miniDim = EmitMiniDimensionStub(modBuilder, miniDimType, zeroBlockPos, zeroFastVec, miniDimTransform);
        object settingsFloat = EmitFloatSettingsStub(modBuilder, settingsFloatType, 0.5f);
        object settings = EmitStub(modBuilder, "DiagSettings", settingsType, ("get_Float", settingsFloat));
        object logger = EmitStub(modBuilder, "DiagLogger", loggerType);
        object shader = EmitShaderStub(modBuilder, shaderType, matrixUniformCalls, floatUniformCalls);
        object world = EmitWorldStub(modBuilder, worldType, logger, miniDim);
        object render = EmitRenderStub(modBuilder, "DiagRenderStub", renderType, shader, allocFn, updateFn, renderFn);
        object capi = EmitStub(
            modBuilder,
            "DiagCapi",
            capiType,
            ("get_Render", render),
            ("get_World", world),
            ("get_Logger", logger),
            ("get_Settings", settings));

        object frustum = Activator.CreateInstance(frustumType)!;
        frustumType.GetMethod("UpdateViewDistance")!.Invoke(frustum, new object[] { 2000 });
        frustumType.GetField("lod2BiasSq")!.SetValue(frustum, double.MaxValue);
        frustumType.GetField("shadowRangeX")!.SetValue(frustum, 1000d);
        frustumType.GetField("shadowRangeZ")!.SetValue(frustum, 1000d);
        double[] proj = (double[])mat4dType.GetMethod("Create", Type.EmptyTypes)!.Invoke(null, null)!;
        mat4dType.GetMethod("Ortho")!.Invoke(null, new object[] { proj, -5000d, 5000d, -5000d, 5000d, -5000d, 5000d });
        double[] cam = (double[])mat4dType.GetMethod("Create", Type.EmptyTypes)!.Invoke(null, null)!;
        frustumType.GetMethod("CalcFrustumEquations")!.Invoke(frustum, new[] { zeroBlockPos, proj, cam });

        object master = Activator.CreateInstance(masterType, capi)!;
        object manager = Activator.CreateInstance(managerType, master, frustum, capi, 1024, 1536, 64, null, null, null, null)!;

        MethodInfo addModel = managerType.GetMethod("AddModel")!;
        MethodInfo renderMethod = managerType.GetMethod("Render")!;
        MethodInfo onFrameMethod = masterType.GetMethod("OnFrame")!;
        PropertyInfo cullVisibleProp = patchedApi.GetType("Vintagestory.API.Client.ModelDataPoolLocation", true)!.GetProperty("CullVisible")!;
        PropertyInfo lodProp = patchedApi.GetType("Vintagestory.API.Client.ModelDataPoolLocation", true)!.GetProperty("LodLevel")!;

        object AddLoc(int ox, float sx, int verts, int indices, int dim = 0)
        {
            object md = Activator.CreateInstance(meshDataType, verts, indices, false, true, true, true)!;
            meshDataType.GetField("VerticesCount")!.SetValue(md, verts);
            meshDataType.GetField("IndicesCount")!.SetValue(md, indices);
            object loc = addModel.Invoke(manager, new[]
            {
                md,
                Activator.CreateInstance(vec3iType, ox, 0, 0)!,
                dim,
                Activator.CreateInstance(sphereType, sx, 0f, 0f, 16f, 16f, 16f)!,
            })!;
            cullVisibleProp.SetValue(loc, Activator.CreateInstance(boolsType, true, true));
            lodProp.SetValue(loc, 1);
            return loc;
        }

        // Pool 0 (2 chunks inside frustum), Pool 1 (1 chunk inside frustum), Pool 2 (1 chunk outside view/shadow range).
        AddLoc(0, 100f, 16, 24);
        AddLoc(0, 200f, 32, 48);
        AddLoc(6000, 300f, 16, 24);
        AddLoc(12000, 12000f, 16, 24);

        // 1. Pool allocation telemetry in OptimumChunkStreamStats and OptimumDiagnostics must match (3 pools).
        Assert.Equal(3L, (long)diagType.GetProperty("MeshPoolsAllocated", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!);
        string streamSummary = (string)streamStatsType.GetMethod("GetSummary", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        Assert.Contains("poolAllocs=3", streamSummary);

        // 2. Chunk upload telemetry in OptimumDiagnostics must record all 4 uploads and exact byte sum.
        long expectedUploadBytes = (16L + 32L + 16L + 16L) * BytesPerVertex + (24L + 48L + 24L + 24L) * BytesPerIndex;
        Assert.Equal(4L, ReadDiagCounter(diagType, "_chunkUploadCalls"));
        Assert.Equal(expectedUploadBytes, ReadDiagCounter(diagType, "_chunkUploadBytes"));

        // Failed upload must not increment upload counters.
        failUpload = true;
        var tie = Assert.Throws<TargetInvocationException>(() => AddLoc(0, 150f, 16, 24));
        Assert.IsType<InvalidOperationException>(tie.InnerException);
        failUpload = false;
        Assert.Equal(4L, ReadDiagCounter(diagType, "_chunkUploadCalls"));
        Assert.Equal(expectedUploadBytes, ReadDiagCounter(diagType, "_chunkUploadBytes"));

        // 3. Render pass telemetry must record rendered pools, culled pools, and frustum-cull ticks with default settings (sort OFF, face cull OFF).
        object camPos = Activator.CreateInstance(vec3dType, 0d, 0d, 0d)!;
        object cullNormal = Enum.ToObject(cullModeEnum, 1);
        object cullShadowNear = Enum.ToObject(cullModeEnum, 3);
        object cullShadowFar = Enum.ToObject(cullModeEnum, 4);
        float[] mat = new float[16];
        mat[0] = 1f;

        // Baseline frame anchors window sample collection.
        onFrameMethod.Invoke(master, new object[] { 0.016f, mat, mat });

        renderMethod.Invoke(manager, new[] { camPos, "origin", cullNormal });
        Assert.Equal(2, renderCalls);
        Assert.Equal(2L, ReadDiagCounter(diagType, "_chunkPoolsRendered"));
        Assert.Equal(1L, ReadDiagCounter(diagType, "_chunkPoolsCulled"));
        Assert.True(ReadDiagCounter(diagType, "_chunkFrustumCullTicks") > 0L);

        // Shadow passes must also record poolsRendered / poolsCulled / frustumCullTicks.
        long cullTicksBeforeShadows = ReadDiagCounter(diagType, "_chunkFrustumCullTicks");
        renderMethod.Invoke(manager, new[] { camPos, "origin", cullShadowNear });
        renderMethod.Invoke(manager, new[] { camPos, "origin", cullShadowFar });
        Assert.Equal(6L, ReadDiagCounter(diagType, "_chunkPoolsRendered"));
        Assert.Equal(3L, ReadDiagCounter(diagType, "_chunkPoolsCulled"));
        Assert.True(ReadDiagCounter(diagType, "_chunkFrustumCullTicks") >= cullTicksBeforeShadows);

        // Advance frame to commit one rolling window sample.
        onFrameMethod.Invoke(master, new object[] { 0.016f, mat, mat });

        string uploadSummary = (string)diagType.GetMethod("GetChunkUploadSummary", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        Assert.Contains("frames=2", uploadSummary);
        Assert.DoesNotContain("calls/frame=0,0", uploadSummary);
        Assert.DoesNotContain("calls/frame=0.0", uploadSummary);
        Assert.DoesNotContain("KB/frame=0,0", uploadSummary);
        Assert.DoesNotContain("KB/frame=0.0", uploadSummary);

        string renderSummary = (string)diagType.GetMethod("GetChunkRenderSummary", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        Assert.Contains("frames=2", renderSummary);
        Assert.Contains("windowFrames=1", renderSummary);
        Assert.DoesNotContain("poolsRendered/frame=0,0", renderSummary);
        Assert.DoesNotContain("poolsRendered/frame=0.0", renderSummary);
        Assert.DoesNotContain("poolsCulled/frame=0,0", renderSummary);
        Assert.DoesNotContain("poolsCulled/frame=0.0", renderSummary);
        Assert.DoesNotContain("windowPoolsRendered/frame=0,0", renderSummary);
        Assert.DoesNotContain("windowPoolsRendered/frame=0.0", renderSummary);
        Assert.DoesNotContain("windowPoolsCulled/frame=0,0", renderSummary);
        Assert.DoesNotContain("windowPoolsCulled/frame=0.0", renderSummary);

        // 4. Disabling SimdCulling still falls back to vanilla FrustumCull with zero SIMD batches while preserving render-pass counts.
        configType.GetField("SimdCullingEnabled", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, false);
        diagType.GetMethod("ResetSimdFrustumCounters", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null);
        renderMethod.Invoke(manager, new[] { camPos, "origin", cullNormal });
        Assert.Equal(0L, (long)diagType.GetProperty("SimdFrustumTests", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!);
        Assert.Equal(8L, ReadDiagCounter(diagType, "_chunkPoolsRendered"));
        Assert.Equal(4L, ReadDiagCounter(diagType, "_chunkPoolsCulled"));

        // 5. Enabling FrontToBackChunkSort inside opaque pass still records accurate render-pass counts.
        configType.GetField("SimdCullingEnabled", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, true);
        configType.GetField("FrontToBackChunkSortEnabled", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, true);
        MethodInfo setPass = sortType.GetMethod("SetOpaqueEarlyZPass", BindingFlags.Public | BindingFlags.Static)!;
        setPass.Invoke(null, new object[] { true });
        try
        {
            renderMethod.Invoke(manager, new[] { camPos, "origin", cullNormal });
        }
        finally
        {
            setPass.Invoke(null, new object[] { false });
        }
        Assert.Equal(10L, ReadDiagCounter(diagType, "_chunkPoolsRendered"));
        Assert.Equal(5L, ReadDiagCounter(diagType, "_chunkPoolsCulled"));

        // 6. MiniDimensions (dimensionId = 1) pool renders through TryRenderSorted with default settings and reverts shader uniforms in finally.
        configType.GetField("FrontToBackChunkSortEnabled", BindingFlags.Public | BindingFlags.Static)!.SetValue(null, false);
        AddLoc(0, 50f, 16, 24, dim: Dimensions.MiniDimensions);
        Assert.Equal(4L, (long)diagType.GetProperty("MeshPoolsAllocated", BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!);

        matrixUniformCalls.Clear();
        floatUniformCalls.Clear();
        renderMethod.Invoke(manager, new[] { camPos, "origin", cullNormal });
        Assert.Equal(13L, ReadDiagCounter(diagType, "_chunkPoolsRendered")); // +2 normal + 1 mini-dimension
        Assert.Equal(6L, ReadDiagCounter(diagType, "_chunkPoolsCulled"));
        Assert.Equal(2, matrixUniformCalls.Count);
        Assert.Equal("modelViewMatrix", matrixUniformCalls[0].Name);
        Assert.Same(miniDimTransform, matrixUniformCalls[0].Matrix);
        Assert.Equal("modelViewMatrix", matrixUniformCalls[1].Name);
        Assert.Same(mat, matrixUniformCalls[1].Matrix);
        Assert.Equal(2, floatUniformCalls.Count);
        Assert.Equal(("forcedTransparency", 0.5f), floatUniformCalls[0]);
        Assert.Equal(("forcedTransparency", 0f), floatUniformCalls[1]);
    }

    private static long ReadDiagCounter(Type diagType, string fieldName)
    {
        FieldInfo field = diagType.GetField(fieldName, BindingFlags.NonPublic | BindingFlags.Static)
            ?? throw new InvalidOperationException($"Missing field {diagType.FullName}.{fieldName}");
        return (long)field.GetValue(null)!;
    }

    private sealed class PatchedDiagnosticsLoadContext : AssemblyLoadContext
    {
        private readonly Dictionary<string, Assembly> cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly string patchedApiPath;
        private readonly string contractsPath;
        private readonly string depsDir;

        public PatchedDiagnosticsLoadContext(string patchedApiPath, string contractsPath)
            : base("PatchedMeshPoolDiagTestAlc", isCollectible: true)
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

    private sealed class StubMeshRef : MeshRef
    {
        public override bool Initialized => true;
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
                if (m.IsStatic || !m.IsAbstract) continue;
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

    private static object EmitFloatSettingsStub(ModuleBuilder modBuilder, Type settingsFloatType, float value)
    {
        var tb = modBuilder.DefineType("DiagFloatSettings", System.Reflection.TypeAttributes.Public, typeof(object), new[] { settingsFloatType });
        foreach (var itf in CollectAllInterfaces(settingsFloatType))
        {
            foreach (var m in itf.GetMethods())
            {
                EmitMethod(tb, m, il =>
                {
                    if (m.Name == "get_Item" && m.GetParameters().Length == 1 && m.ReturnType == typeof(float))
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldc_R4, value);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    return false;
                });
            }
        }

        return Activator.CreateInstance(tb.CreateType()!)!;
    }

    private static object EmitMiniDimensionStub(
        ModuleBuilder modBuilder,
        Type miniDimType,
        object trackingPos,
        object renderOffset,
        float[] transformMatrix)
    {
        var tb = modBuilder.DefineType("DiagMiniDim", System.Reflection.TypeAttributes.Public, typeof(object), new[] { miniDimType });
        var fPos = tb.DefineField("Pos", typeof(object), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);
        var fOff = tb.DefineField("Off", typeof(object), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);
        var fMat = tb.DefineField("Mat", typeof(float[]), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);

        foreach (var itf in CollectAllInterfaces(miniDimType))
        {
            foreach (var m in itf.GetMethods())
            {
                EmitMethod(tb, m, il =>
                {
                    if (m.Name == "get_selectionTrackingOriginalPos")
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fPos);
                        il.Emit(System.Reflection.Emit.OpCodes.Castclass, m.ReturnType);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    if (m.Name == "GetRenderOffset" && m.GetParameters().Length == 1)
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fOff);
                        il.Emit(System.Reflection.Emit.OpCodes.Castclass, m.ReturnType);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    if (m.Name == "GetRenderTransformMatrix" && m.GetParameters().Length is 2 or 3)
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fMat);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    return false;
                });
            }
        }

        Type built = tb.CreateType()!;
        built.GetField("Pos")!.SetValue(null, trackingPos);
        built.GetField("Off")!.SetValue(null, renderOffset);
        built.GetField("Mat")!.SetValue(null, transformMatrix);
        return Activator.CreateInstance(built)!;
    }

    private static object EmitWorldStub(ModuleBuilder modBuilder, Type worldType, object logger, object miniDim)
    {
        var tb = modBuilder.DefineType("DiagWorld", System.Reflection.TypeAttributes.Public, typeof(object), new[] { worldType });
        var fLogger = tb.DefineField("Logger", typeof(object), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);
        var fMiniDim = tb.DefineField("MiniDim", typeof(object), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);

        foreach (var itf in CollectAllInterfaces(worldType))
        {
            foreach (var m in itf.GetMethods())
            {
                EmitMethod(tb, m, il =>
                {
                    if (m.Name == "get_Logger")
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fLogger);
                        il.Emit(System.Reflection.Emit.OpCodes.Castclass, m.ReturnType);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    if (m.Name == "TryGetMiniDimension" && m.GetParameters().Length == 2)
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fMiniDim);
                        il.Emit(System.Reflection.Emit.OpCodes.Castclass, m.GetParameters()[1].ParameterType.GetElementType()!);
                        il.Emit(System.Reflection.Emit.OpCodes.Stind_Ref);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_1);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    return false;
                });
            }
        }

        Type built = tb.CreateType()!;
        built.GetField("Logger")!.SetValue(null, logger);
        built.GetField("MiniDim")!.SetValue(null, miniDim);
        return Activator.CreateInstance(built)!;
    }

    private static object EmitShaderStub(
        ModuleBuilder modBuilder,
        Type shaderType,
        List<(string Name, float[] Matrix)> matrixUniformCalls,
        List<(string Name, float Value)> floatUniformCalls)
    {
        System.Action<string, float[]> onMatrix = (name, mat) => matrixUniformCalls.Add((name, mat));
        System.Action<string, float> onFloat = (name, val) => floatUniformCalls.Add((name, val));

        var tb = modBuilder.DefineType("DiagShader", System.Reflection.TypeAttributes.Public, typeof(object), new[] { shaderType });
        var fMatrix = tb.DefineField("OnMatrix", typeof(System.Action<string, float[]>), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);
        var fFloat = tb.DefineField("OnFloat", typeof(System.Action<string, float>), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);

        foreach (var itf in CollectAllInterfaces(shaderType))
        {
            foreach (var m in itf.GetMethods())
            {
                EmitMethod(tb, m, il =>
                {
                    if (m.Name == "HasUniform" && m.GetParameters().Length == 1)
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldc_I4_1);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    if (m.Name == "UniformMatrix" && m.GetParameters().Length == 2)
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fMatrix);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
                        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, typeof(System.Action<string, float[]>).GetMethod("Invoke")!);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    if (m.Name == "Uniform" && m.GetParameters().Length == 2 && m.GetParameters()[1].ParameterType == typeof(float))
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fFloat);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
                        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, typeof(System.Action<string, float>).GetMethod("Invoke")!);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    return false;
                });
            }
        }

        Type built = tb.CreateType()!;
        built.GetField("OnMatrix")!.SetValue(null, onMatrix);
        built.GetField("OnFloat")!.SetValue(null, onFloat);
        return Activator.CreateInstance(built)!;
    }

    private static object EmitRenderStub(
        ModuleBuilder modBuilder,
        string typeName,
        Type renderType,
        object shader,
        System.Func<object> allocFn,
        System.Action<object, object> updateFn,
        System.Action<object, int[], int[], int> renderFn)
    {
        var tb = modBuilder.DefineType(typeName, System.Reflection.TypeAttributes.Public, typeof(object), new[] { renderType });
        var fShader = tb.DefineField("Shader", typeof(object), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);
        var fAlloc = tb.DefineField("Alloc", typeof(System.Func<object>), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);
        var fUpdate = tb.DefineField("Update", typeof(System.Action<object, object>), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);
        var fRender = tb.DefineField("Render", typeof(System.Action<object, int[], int[], int>), System.Reflection.FieldAttributes.Public | System.Reflection.FieldAttributes.Static);

        foreach (var itf in CollectAllInterfaces(renderType))
        {
            foreach (var m in itf.GetMethods())
            {
                EmitMethod(tb, m, il =>
                {
                    if (m.Name == "get_CurrentActiveShader")
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fShader);
                        il.Emit(System.Reflection.Emit.OpCodes.Castclass, m.ReturnType);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    if (m.Name == "AllocateEmptyMesh")
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fAlloc);
                        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, typeof(System.Func<object>).GetMethod("Invoke")!);
                        il.Emit(System.Reflection.Emit.OpCodes.Castclass, m.ReturnType);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    if (m.Name == "UpdateChunkMesh" && m.GetParameters().Length == 2)
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fUpdate);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_1);
                        il.Emit(System.Reflection.Emit.OpCodes.Ldarg_2);
                        il.Emit(System.Reflection.Emit.OpCodes.Callvirt, typeof(System.Action<object, object>).GetMethod("Invoke")!);
                        il.Emit(System.Reflection.Emit.OpCodes.Ret);
                        return true;
                    }
                    if (m.Name == "RenderMesh" && m.GetParameters().Length == 4)
                    {
                        il.Emit(System.Reflection.Emit.OpCodes.Ldsfld, fRender);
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
        built.GetField("Shader")!.SetValue(null, shader);
        built.GetField("Alloc")!.SetValue(null, allocFn);
        built.GetField("Update")!.SetValue(null, updateFn);
        built.GetField("Render")!.SetValue(null, renderFn);
        return Activator.CreateInstance(built)!;
    }

    private static void EmitMethod(TypeBuilder tb, MethodInfo m, System.Func<ILGenerator, bool> customBody)
    {
        var pTypes = m.GetParameters().Select(p => p.ParameterType).ToArray();
        var mb = tb.DefineMethod(
            m.Name,
            System.Reflection.MethodAttributes.Public | System.Reflection.MethodAttributes.Virtual | System.Reflection.MethodAttributes.HideBySig | System.Reflection.MethodAttributes.NewSlot | System.Reflection.MethodAttributes.Final,
            m.ReturnType,
            pTypes);
        if (m.IsGenericMethodDefinition)
        {
            var gp = m.GetGenericArguments();
            mb.DefineGenericParameters(gp.Select(g => g.Name).ToArray());
        }

        var il = mb.GetILGenerator();
        if (!customBody(il))
        {
            if (m.ReturnType != typeof(void))
            {
                if (m.ReturnType.IsValueType)
                {
                    var loc = il.DeclareLocal(m.ReturnType);
                    il.Emit(System.Reflection.Emit.OpCodes.Ldloca_S, loc);
                    il.Emit(System.Reflection.Emit.OpCodes.Initobj, m.ReturnType);
                    il.Emit(System.Reflection.Emit.OpCodes.Ldloc, loc);
                }
                else
                {
                    il.Emit(System.Reflection.Emit.OpCodes.Ldnull);
                }
            }
            il.Emit(System.Reflection.Emit.OpCodes.Ret);
        }
        tb.DefineMethodOverride(mb, m);
    }
}
