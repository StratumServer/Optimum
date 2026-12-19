using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Vintagestory.API.Common;
using Xunit;

namespace Optimum.Tests;

public sealed class DeferredWorkerTesselatorModCompatTests
{
    private const BindingFlags AllInstance = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

    private static string? FindDonorLib()
    {
        string buildLibDir = Path.GetDirectoryName(PatchReader.FindRepositoryFile("build/VintagestoryLib/VintagestoryLib.csproj"))!;
        return new[] { "Release", "Debug" }
            .Select(config => Path.GetFullPath(Path.Combine(buildLibDir, "bin", config, "net10.0", "VintagestoryLib.dll")))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
    }

    private static string? FindVanillaLib()
    {
        return new[]
        {
            ".vanilla/win-x64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/win-x64/vintagestory/VintagestoryLib.dll",
            ".vanilla/linux-x64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/linux-x64/vintagestory/VintagestoryLib.dll",
            ".vanilla/linux-arm64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/linux-arm64/vintagestory/VintagestoryLib.dll",
            ".vanilla/osx-arm64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/osx-arm64/vintagestory/VintagestoryLib.dll",
            ".vanilla/osx-x64/vintagestory/VintagestoryLib.vanilla.dll",
            ".vanilla/osx-x64/vintagestory/VintagestoryLib.dll",
        }
            .Select(relativePath => { try { return PatchReader.FindRepositoryFile(relativePath); } catch (FileNotFoundException) { return null; } })
            .FirstOrDefault(path => path != null && File.Exists(path));
    }

    private static (AssemblyLoadContext Alc, Assembly LibAsm) LoadDonorAssembly()
    {
        string? donorLib = FindDonorLib();
        Assert.True(donorLib != null, "Missing compiled donor VintagestoryLib.dll in Release or Debug output.");
        string libDir = Path.GetDirectoryName(donorLib!)!;
        var alc = new AssemblyLoadContext("optimum-mg-compat-" + Guid.NewGuid().ToString("N"), isCollectible: true);
        alc.Resolving += (ctx, name) =>
        {
            if (name.Name == "VintagestoryAPI" || name.Name == "Optimum.Api.Contracts")
                return null;
            string candidate = Path.Combine(libDir, name.Name + ".dll");
            return File.Exists(candidate) ? ctx.LoadFromAssemblyPath(candidate) : null;
        };
        return (alc, alc.LoadFromAssemblyPath(donorLib!));
    }

    private static object CreateUninitializedTesselator(Type tessType, FieldInfo blockTessField, Type ifaceType, params (int Slot, object Value)[] entries)
    {
        object tess = RuntimeHelpers.GetUninitializedObject(tessType);
        Array table = Array.CreateInstance(ifaceType, 40);
        foreach (var (slot, value) in entries)
        {
            table.SetValue(value, slot);
        }
        blockTessField.SetValue(tess, table);
        return tess;
    }

    private static object AttachCapturingLogger(Assembly libAsm, object mgr, out List<string> messages)
    {
        Type sysType = libAsm.GetType("Vintagestory.Client.NoObf.ClientSystem", throwOnError: true)!;
        Type clientMainType = libAsm.GetType("Vintagestory.Client.NoObf.ClientMain", throwOnError: true)!;
        Type platformWinType = libAsm.GetType("Vintagestory.Client.NoObf.ClientPlatformWindows", throwOnError: true)!;
        Type nullLoggerType = libAsm.GetType("Vintagestory.Common.NullLogger", throwOnError: true)!;

        object game = RuntimeHelpers.GetUninitializedObject(clientMainType);
        sysType.GetField("game", AllInstance)!.SetValue(mgr, game);

        object nullLogger = RuntimeHelpers.GetUninitializedObject(nullLoggerType);
        var captured = new List<string>();
        EventInfo entryAdded = nullLoggerType.GetEvent("EntryAdded", AllInstance)!;
        LogEntryDelegate handler = (_, message, args) =>
            captured.Add(args is { Length: > 0 } ? string.Format(message, args) : message);
        entryAdded.AddEventHandler(nullLogger, handler);

        object platform = RuntimeHelpers.GetUninitializedObject(platformWinType);
        platformWinType.GetField("logger", AllInstance)!.SetValue(platform, nullLogger);
        clientMainType.GetField("Platform", AllInstance)!.SetValue(game, platform);

        messages = captured;
        return game;
    }

    private static object CreatePool(Type mgrType, Type tessType, params object?[] slots)
    {
        FieldInfo poolField = mgrType.GetField("tesselators", AllInstance)!;
        Type poolType = poolField.FieldType;
        Type funcType = typeof(System.Func<,>).MakeGenericType(typeof(int), tessType);
        var holder = new WorkerFactoryHolder(slots);
        ParameterExpression slotParam = Expression.Parameter(typeof(int), "slot");
        MethodCallExpression callCreate = Expression.Call(
            Expression.Constant(holder),
            typeof(WorkerFactoryHolder).GetMethod(nameof(WorkerFactoryHolder.Create))!,
            slotParam);
        Delegate factoryDelegate = Expression.Lambda(
            funcType,
            Expression.Convert(callCreate, tessType),
            slotParam).Compile();

        ConstructorInfo poolCtor = poolType.GetConstructor(new[] { typeof(int), funcType, typeof(bool) })!;
        object pool = poolCtor.Invoke(new object[] { slots.Length, factoryDelegate, true });
        MethodInfo getOrCreate = poolType.GetMethod("GetOrCreate")!;
        for (int i = 1; i < slots.Length; i++)
        {
            if (slots[i] != null)
            {
                getOrCreate.Invoke(pool, new object[] { i, factoryDelegate });
            }
        }
        return pool;
    }

    [Fact]
    public void BlockTesselatorHelpers_HandleParityLengthMismatchNullTablesAndSwaps()
    {
        var (alc, libAsm) = LoadDonorAssembly();
        try
        {
            Type tessType = libAsm.GetType("Vintagestory.Client.NoObf.ChunkTesselator", throwOnError: true)!;
            Type ifaceType = libAsm.GetType("Vintagestory.Client.NoObf.IBlockTesselator", throwOnError: true)!;
            Type crossType = libAsm.GetType("Vintagestory.Client.NoObf.CrossTesselator", throwOnError: true)!;
            Type topsoilType = libAsm.GetType("Vintagestory.Client.NoObf.TopsoilTesselator", throwOnError: true)!;
            Type cubeType = libAsm.GetType("Vintagestory.Client.NoObf.CubeTesselator", throwOnError: true)!;
            FieldInfo tableField = tessType.GetField("blockTesselators", AllInstance)!;

            MethodInfo snapshotMethod = tessType.GetMethod("OptimumSnapshotBlockTesselators", AllInstance)!;
            MethodInfo matchMethod = tessType.GetMethod("OptimumHasMatchingBlockTesselatorTypes", AllInstance)!;
            MethodInfo changedMethod = tessType.GetMethod("OptimumFindChangedBlockTesselatorSlot", AllInstance)!;
            MethodInfo typeNameMethod = tessType.GetMethod("OptimumGetBlockTesselatorTypeName", AllInstance)!;

            object primary = CreateUninitializedTesselator(tessType, tableField, ifaceType,
                (11, RuntimeHelpers.GetUninitializedObject(crossType)),
                (14, RuntimeHelpers.GetUninitializedObject(topsoilType)));
            object matchingWorker = CreateUninitializedTesselator(tessType, tableField, ifaceType,
                (11, RuntimeHelpers.GetUninitializedObject(crossType)),
                (14, RuntimeHelpers.GetUninitializedObject(topsoilType)));
            object mismatchedWorker = CreateUninitializedTesselator(tessType, tableField, ifaceType,
                (11, RuntimeHelpers.GetUninitializedObject(crossType)),
                (14, RuntimeHelpers.GetUninitializedObject(cubeType)));
            object oneSidedNullWorker = CreateUninitializedTesselator(tessType, tableField, ifaceType,
                (11, RuntimeHelpers.GetUninitializedObject(crossType)));

            Array snapshot = (Array)snapshotMethod.Invoke(primary, null)!;
            Assert.Equal(40, snapshot.Length);
            Assert.Equal(-1, (int)changedMethod.Invoke(primary, new object?[] { snapshot })!);
            Assert.Equal(-1, (int)changedMethod.Invoke(primary, new object?[] { null })!);

            object?[] matchArgs = { matchingWorker, 0, null, null };
            Assert.True((bool)matchMethod.Invoke(primary, matchArgs)!);
            Assert.Equal(-1, (int)matchArgs[1]!);

            object?[] nullOtherArgs = { null, 0, null, null };
            Assert.False((bool)matchMethod.Invoke(primary, nullOtherArgs)!);
            Assert.Equal(-1, (int)nullOtherArgs[1]!);
            Assert.Equal("primary", (string)nullOtherArgs[2]!);
            Assert.Equal("null", (string)nullOtherArgs[3]!);

            object?[] oneSidedArgs = { oneSidedNullWorker, 0, null, null };
            Assert.False((bool)matchMethod.Invoke(primary, oneSidedArgs)!);
            Assert.Equal(14, (int)oneSidedArgs[1]!);
            Assert.Equal(topsoilType.FullName, (string)oneSidedArgs[2]!);
            Assert.Equal("null", (string)oneSidedArgs[3]!);

            object?[] mismatchArgs = { mismatchedWorker, 0, null, null };
            Assert.False((bool)matchMethod.Invoke(primary, mismatchArgs)!);
            Assert.Equal(14, (int)mismatchArgs[1]!);
            Assert.Equal(topsoilType.FullName, (string)mismatchArgs[2]!);
            Assert.Equal(cubeType.FullName, (string)mismatchArgs[3]!);

            Assert.Equal(topsoilType.FullName, (string)typeNameMethod.Invoke(primary, new object[] { 14 })!);
            Assert.Equal("null", (string)typeNameMethod.Invoke(primary, new object[] { 0 })!);
            Assert.Equal("out-of-range", (string)typeNameMethod.Invoke(primary, new object[] { -1 })!);
            Assert.Equal("out-of-range", (string)typeNameMethod.Invoke(primary, new object[] { 99 })!);

            // Same-type instance replacement must be detected via ReferenceEquals.
            Array primaryTable = (Array)tableField.GetValue(primary)!;
            primaryTable.SetValue(RuntimeHelpers.GetUninitializedObject(topsoilType), 14);
            Assert.Equal(14, (int)changedMethod.Invoke(primary, new object?[] { snapshot })!);

            // Resized array replacement must trigger drift (never silently return -1).
            Array resized = Array.CreateInstance(ifaceType, 44);
            tableField.SetValue(primary, resized);
            Assert.Equal(40, (int)changedMethod.Invoke(primary, new object?[] { snapshot })!);

            object?[] lenMismatchArgs = { matchingWorker, 0, null, null };
            Assert.False((bool)matchMethod.Invoke(primary, lenMismatchArgs)!);
            Assert.Equal(40, (int)lenMismatchArgs[1]!);
            Assert.Equal("Length=44", (string)lenMismatchArgs[2]!);
            Assert.Equal("Length=40", (string)lenMismatchArgs[3]!);

            // Null table guards must not throw.
            tableField.SetValue(primary, null);
            Assert.Empty((Array)snapshotMethod.Invoke(primary, null)!);
            Assert.Equal("null-table", (string)typeNameMethod.Invoke(primary, new object[] { 14 })!);
            Assert.Equal(0, (int)changedMethod.Invoke(primary, new object?[] { snapshot })!);
            object?[] nullTableArgs = { matchingWorker, 0, null, null };
            Assert.False((bool)matchMethod.Invoke(primary, nullTableArgs)!);
            Assert.Equal("null-table", (string)nullTableArgs[2]!);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void ManagerParityDriftAndFallback_CoverMultiWorkerDiagnosticsAndSingleLogGuarantee()
    {
        var (alc, libAsm) = LoadDonorAssembly();
        try
        {
            Type tessType = libAsm.GetType("Vintagestory.Client.NoObf.ChunkTesselator", throwOnError: true)!;
            Type mgrType = libAsm.GetType("Vintagestory.Client.NoObf.ChunkTesselatorManager", throwOnError: true)!;
            Type workerSysType = libAsm.GetType("Vintagestory.Client.NoObf.OptimumTessWorkerSystem", throwOnError: true)!;
            Type ifaceType = libAsm.GetType("Vintagestory.Client.NoObf.IBlockTesselator", throwOnError: true)!;
            Type crossType = libAsm.GetType("Vintagestory.Client.NoObf.CrossTesselator", throwOnError: true)!;
            Type topsoilType = libAsm.GetType("Vintagestory.Client.NoObf.TopsoilTesselator", throwOnError: true)!;
            Type cubeType = libAsm.GetType("Vintagestory.Client.NoObf.CubeTesselator", throwOnError: true)!;
            FieldInfo tableField = tessType.GetField("blockTesselators", AllInstance)!;
            FieldInfo poolField = mgrType.GetField("tesselators", AllInstance)!;
            MethodInfo validate = mgrType.GetMethod("OptimumValidateWorkerBlockTesselators", AllInstance)!;
            MethodInfo checkDrift = mgrType.GetMethod("OptimumCheckPrimaryBlockTesselatorsDrift", AllInstance)!;
            PropertyInfo fallbackProp = mgrType.GetProperty("OptimumFallbackToPrimaryWorker", AllInstance)!;
            MethodInfo intervalMethod = workerSysType.GetMethod("SeperateThreadTickIntervalMs", AllInstance)!;

            // Case 1: Matching multi-worker stays active, then runtime swap triggers fallback once and parks workers.
            object primary = CreateUninitializedTesselator(tessType, tableField, ifaceType,
                (11, RuntimeHelpers.GetUninitializedObject(crossType)),
                (14, RuntimeHelpers.GetUninitializedObject(topsoilType)));
            object worker1 = CreateUninitializedTesselator(tessType, tableField, ifaceType,
                (11, RuntimeHelpers.GetUninitializedObject(crossType)),
                (14, RuntimeHelpers.GetUninitializedObject(topsoilType)));
            object mgr = RuntimeHelpers.GetUninitializedObject(mgrType);
            poolField.SetValue(mgr, CreatePool(mgrType, tessType, primary, worker1));
            mgrType.GetField("optimumWorkersReady", AllInstance)!.SetValue(mgr, true);
            AttachCapturingLogger(libAsm, mgr, out List<string> messages);

            object workerSys = RuntimeHelpers.GetUninitializedObject(workerSysType);
            workerSysType.GetField("manager", AllInstance)!.SetValue(workerSys, mgr);

            validate.Invoke(mgr, null);
            Assert.False((bool)fallbackProp.GetValue(mgr)!);
            Assert.Equal(0, (int)intervalMethod.Invoke(workerSys, null)!);

            checkDrift.Invoke(mgr, null);
            Assert.False((bool)fallbackProp.GetValue(mgr)!);

            // Runtime swap triggers fallback with single log entry and int.MaxValue tick interval.
            ((Array)tableField.GetValue(primary)!).SetValue(RuntimeHelpers.GetUninitializedObject(cubeType), 14);
            checkDrift.Invoke(mgr, null);
            checkDrift.Invoke(mgr, null);
            Assert.True((bool)fallbackProp.GetValue(mgr)!);
            Assert.Equal(int.MaxValue, (int)intervalMethod.Invoke(workerSys, null)!);
            Assert.Single(messages);
            Assert.Contains("drawType=14", messages[0]);
            Assert.Contains("worker[1]=", messages[0]);

            // Case 2: worker[2] mismatch on non-11/14 slot (drawType=8) reports worker[2] specifically.
            object primary2 = CreateUninitializedTesselator(tessType, tableField, ifaceType,
                (8, RuntimeHelpers.GetUninitializedObject(topsoilType)));
            object matchW1 = CreateUninitializedTesselator(tessType, tableField, ifaceType,
                (8, RuntimeHelpers.GetUninitializedObject(topsoilType)));
            object badW2 = CreateUninitializedTesselator(tessType, tableField, ifaceType,
                (8, RuntimeHelpers.GetUninitializedObject(cubeType)));
            object mgr2 = RuntimeHelpers.GetUninitializedObject(mgrType);
            poolField.SetValue(mgr2, CreatePool(mgrType, tessType, primary2, matchW1, badW2));
            AttachCapturingLogger(libAsm, mgr2, out List<string> messages2);

            validate.Invoke(mgr2, null);
            Assert.True((bool)fallbackProp.GetValue(mgr2)!);
            Assert.Single(messages2);
            Assert.Contains("drawType=8", messages2[0]);
            Assert.Contains("worker[2]=", messages2[0]);

            // Case 3: uninitialized secondary worker reports primary=n/a, worker[1]=uninitialized.
            object mgr3 = RuntimeHelpers.GetUninitializedObject(mgrType);
            poolField.SetValue(mgr3, CreatePool(mgrType, tessType, primary2, null));
            AttachCapturingLogger(libAsm, mgr3, out List<string> messages3);

            validate.Invoke(mgr3, null);
            Assert.True((bool)fallbackProp.GetValue(mgr3)!);
            Assert.Single(messages3);
            Assert.Contains("primary=n/a", messages3[0]);
            Assert.Contains("worker[1]=uninitialized", messages3[0]);
        }
        finally
        {
            alc.Unload();
        }
    }

    [Fact]
    public void LivePatchedVintagestoryLib_DefersSecondaryWorkersAndGuardsParity()
    {
        string? donorLib = FindDonorLib();
        string? vanillaLib = FindVanillaLib();
        Assert.True(donorLib != null, "Missing compiled donor VintagestoryLib.dll in Release or Debug output.");
        Assert.True(vanillaLib != null, "Missing vanilla baseline VintagestoryLib DLL across known .vanilla RIDs.");

        string tempDir = Path.Combine(Path.GetTempPath(), "optimum-mg-il-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        try
        {
            string outLib = Path.Combine(tempDir, "VintagestoryLib-patched.dll");
            int exit = Optimum.Patcher.Program.Run(new[] { vanillaLib!, donorLib!, outLib });
            Assert.Equal(0, exit);

            using var libAsm = AssemblyDefinition.ReadAssembly(outLib);
            TypeDefinition tessMgr = libAsm.MainModule.GetType("Vintagestory.Client.NoObf.ChunkTesselatorManager")!;
            TypeDefinition tess = libAsm.MainModule.GetType("Vintagestory.Client.NoObf.ChunkTesselator")!;
            TypeDefinition workerSys = libAsm.MainModule.GetType("Vintagestory.Client.NoObf.OptimumTessWorkerSystem")!;
            Assert.NotNull(tessMgr);
            Assert.NotNull(tess);
            Assert.NotNull(workerSys);

            foreach (string fieldName in new[]
            {
                "optimumLightlevelsReceived",
                "optimumBlockTexturesLoaded",
                "optimumSecondaryWorkersInitialized",
                "optimumWorkersReady",
                "optimumFallbackToPrimaryWorker",
                "optimumPrimaryBlockTesselatorSnapshot",
                "tlCachedSlotManager",
                "tlCachedWorkerSlot",
            })
            {
                Assert.Contains(tessMgr.Fields, f => f.Name == fieldName);
            }
            Assert.DoesNotContain(tessMgr.Fields, f => f.Name == "optimumDivergenceLogged");

            foreach (string methodName in new[]
            {
                "get_OptimumFallbackToPrimaryWorker",
                "OptimumEnsureSecondaryWorkersInitialized",
                "OptimumValidateWorkerBlockTesselators",
                "OptimumCheckPrimaryBlockTesselatorsDrift",
                "OptimumEnablePrimaryWorkerFallback",
                "OptimumGetCurrentWorkerSlot",
            })
            {
                Assert.Contains(tessMgr.Methods, m => m.Name == methodName);
            }
            foreach (string methodName in new[]
            {
                "OptimumSnapshotBlockTesselators",
                "OptimumHasMatchingBlockTesselatorTypes",
                "OptimumFindChangedBlockTesselatorSlot",
                "OptimumGetBlockTesselatorTypeName",
            })
            {
                Assert.Contains(tess.Methods, m => m.Name == methodName);
            }

            // .ctor uses 3-arg OptimumWorkerInstances with deferSecondarySlots=true.
            MethodDefinition ctor = tessMgr.Methods.Single(m => m.IsConstructor && !m.IsStatic && m.Parameters.Count == 1);
            int ctorCallIdx = -1;
            for (int i = 0; i < ctor.Body.Instructions.Count; i++)
            {
                if (ctor.Body.Instructions[i].Operand is MethodReference mr
                    && mr.DeclaringType.Name.StartsWith("OptimumWorkerInstances", StringComparison.Ordinal)
                    && mr.Name == ".ctor"
                    && mr.Parameters.Count == 3)
                {
                    ctorCallIdx = i;
                    break;
                }
            }
            Assert.True(ctorCallIdx > 0, "Expected 3-arg OptimumWorkerInstances constructor call in ChunkTesselatorManager..ctor.");
            Assert.Equal(Code.Ldc_I4_1, ctor.Body.Instructions[ctorCallIdx - 1].OpCode.Code);

            // OnBlockTexturesLoaded order: ensure < primaryTex < validate < optimumWorkersReady write.
            MethodDefinition onTex = tessMgr.Methods.Single(m => m.Name == "OnBlockTexturesLoaded" && m.Parameters.Count == 0);
            int ensureIdx = FindCallIndex(onTex, "OptimumEnsureSecondaryWorkersInitialized");
            int primaryTexIdx = FindLastCallIndex(onTex, "BlockTexturesLoaded");
            int validateIdx = FindCallIndex(onTex, "OptimumValidateWorkerBlockTesselators");
            int readyWriteIdx = FindFieldAccessIndex(onTex, "optimumWorkersReady");
            Assert.True(ensureIdx >= 0 && primaryTexIdx > ensureIdx && validateIdx > primaryTexIdx && readyWriteIdx > validateIdx,
                $"Unexpected OnBlockTexturesLoaded ordering: ensure={ensureIdx}, primaryTex={primaryTexIdx}, validate={validateIdx}, ready={readyWriteIdx}");

            // OnLightlevelsReceived also runs primary LightlevelsReceived before validate and ready.
            MethodDefinition onLight = tessMgr.Methods.Single(m => m.Name == "OnLightlevelsReceived" && m.Parameters.Count == 0);
            int primaryLightIdx = FindLastCallIndex(onLight, "LightlevelsReceived");
            int lightValidateIdx = FindCallIndex(onLight, "OptimumValidateWorkerBlockTesselators");
            int lightReadyIdx = FindFieldAccessIndex(onLight, "optimumWorkersReady");
            Assert.True(primaryLightIdx >= 0 && lightValidateIdx > primaryLightIdx && lightReadyIdx > lightValidateIdx,
                $"Unexpected OnLightlevelsReceived ordering: primaryLight={primaryLightIdx}, validate={lightValidateIdx}, ready={lightReadyIdx}");

            // OnSeperateThreadGameTick acquire-reads optimumWorkersReady BEFORE started, and checks fallback inside loops.
            MethodDefinition tick = tessMgr.Methods.Single(m => m.Name == "OnSeperateThreadGameTick" && m.Parameters.Count == 1);
            int tickReadyIdx = FindFieldAccessIndex(tick, "optimumWorkersReady");
            int tickStartedIdx = FindFieldAccessIndex(tick, "started");
            Assert.True(tickReadyIdx >= 0 && tickStartedIdx > tickReadyIdx,
                $"Expected optimumWorkersReady read before started in OnSeperateThreadGameTick: ready={tickReadyIdx}, started={tickStartedIdx}");
            Assert.True(CountFieldAccesses(tick, "optimumFallbackToPrimaryWorker") >= 4,
                "Expected optimumFallbackToPrimaryWorker check at entry and inside all three dequeue loops.");

            // TesselateChunk calls OptimumGetCurrentWorkerSlot and GetIfCreated.
            MethodDefinition tessChunk = tessMgr.Methods.Single(m => m.Name == "TesselateChunk" && m.Parameters.Count == 6);
            Assert.True(FindCallIndex(tessChunk, "OptimumGetCurrentWorkerSlot") >= 0);
            Assert.True(FindCallIndex(tessChunk, "GetIfCreated") >= 0);

            // OptimumFrameUploadDone reads optimumFallbackToPrimaryWorker.
            MethodDefinition uploadDone = tessMgr.Methods.Single(m => m.Name == "OptimumFrameUploadDone");
            Assert.True(FindFieldAccessIndex(uploadDone, "optimumFallbackToPrimaryWorker") >= 0);

            // OnBeforeFrame calls OptimumCheckPrimaryBlockTesselatorsDrift and keeps 3 Monitor.Exit scopes.
            MethodDefinition onBeforeFrame = tessMgr.Methods.Single(m => m.Name == "OnBeforeFrame" && m.Parameters.Count == 1);
            Assert.True(FindCallIndex(onBeforeFrame, "OptimumCheckPrimaryBlockTesselatorsDrift") >= 0);
            int monitorExits = onBeforeFrame.Body.Instructions.Count(i =>
                i.Operand is MethodReference mr
                && mr.DeclaringType.FullName == "System.Threading.Monitor"
                && mr.Name == "Exit");
            Assert.Equal(3, monitorExits);

            // OptimumTessWorkerSystem backs off via OptimumFallbackToPrimaryWorker.
            MethodDefinition interval = workerSys.Methods.Single(m => m.Name == "SeperateThreadTickIntervalMs" && m.Parameters.Count == 0);
            Assert.Contains(interval.Body.Instructions, i => i.Operand is MethodReference mr && mr.Name == "get_OptimumFallbackToPrimaryWorker");

            // ChunkTesselator.ReloadTextures guards OnRuntimeAtlasAdded on PrimaryTesselator.
            MethodDefinition reloadTex = tess.Methods.Single(m => m.Name == "ReloadTextures" && m.Parameters.Count == 0);
            Assert.True(FindCallIndex(reloadTex, "get_PrimaryTesselator") >= 0);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    private sealed class WorkerFactoryHolder
    {
        private readonly object?[] slots;

        public WorkerFactoryHolder(object?[] slots)
        {
            this.slots = slots;
        }

        public object Create(int slot) => slots[slot]!;
    }

    private static int FindCallIndex(MethodDefinition method, string calleeName)
    {
        for (int i = 0; i < method.Body.Instructions.Count; i++)
        {
            if (method.Body.Instructions[i].Operand is MethodReference mr && mr.Name == calleeName)
            {
                return i;
            }
        }
        return -1;
    }

    private static int FindLastCallIndex(MethodDefinition method, string calleeName)
    {
        int found = -1;
        for (int i = 0; i < method.Body.Instructions.Count; i++)
        {
            if (method.Body.Instructions[i].Operand is MethodReference mr && mr.Name == calleeName)
            {
                found = i;
            }
        }
        return found;
    }

    private static int FindFieldAccessIndex(MethodDefinition method, string fieldName)
    {
        for (int i = 0; i < method.Body.Instructions.Count; i++)
        {
            if (method.Body.Instructions[i].Operand is FieldReference fr && fr.Name == fieldName)
            {
                return i;
            }
        }
        return -1;
    }

    private static int CountFieldAccesses(MethodDefinition method, string fieldName)
    {
        int count = 0;
        for (int i = 0; i < method.Body.Instructions.Count; i++)
        {
            if (method.Body.Instructions[i].Operand is FieldReference fr && fr.Name == fieldName)
            {
                count++;
            }
        }
        return count;
    }
}
