using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Optimum.Patcher;
using Xunit;

namespace Optimum.Tests;

public sealed class SupplyChunksIdleAllocationTests
{
    private const string SupplyChunksPatch = "patches/VintagestoryLib/Vintagestory.Server/ServerSystemSupplyChunks.cs.patch";

    [Fact]
    public void PatchAndCecilManifestWireIdleYieldAndClosureScope()
    {
        string patch = PatchReader.ReadPatch(SupplyChunksPatch);
        string programCs = File.ReadAllText(PatchReader.FindRepositoryFile("Optimum.Patcher/Program.cs"));

        Assert.Contains("private bool optimumIdleQueue;", patch);
        Assert.Contains("if (chunkthread.additionalWorldGenThreadsCount > 0 || optimumIdleQueue)", patch);
        Assert.Contains("optimumIdleQueue = !optimumMadeProgress;", patch);
        Assert.Contains("ServerSystemSupplyChunks self = this;", patch);
        Assert.Contains("ChunkColumnLoadRequest doneRequest = chunkRequest;", patch);

        Assert.Contains("\"optimumIdleQueue\"", programCs);
        Assert.Contains("new(\"Vintagestory.Server.ServerSystemSupplyChunks\", \"GetUpdateInterval\", 0)", programCs);
        Assert.Contains("new(\"Vintagestory.Server.ServerSystemSupplyChunks\", \"loadOrGenerateChunkColumn_OnChunkThread\", 2)", programCs);
    }

    [Fact]
    public void PatchedSupplyChunksIlDefersClosureToDoneBranchAndWiresIdleYield()
    {
        string patchedPath = BuildLivePatchedVintagestoryLib(out string tempPatchedPath);
        try
        {
            using AssemblyDefinition assembly = AssemblyDefinition.ReadAssembly(patchedPath);
            TypeDefinition supplyChunks = assembly.MainModule.GetType("Vintagestory.Server.ServerSystemSupplyChunks")!;
            Assert.NotNull(supplyChunks);
            Assert.Contains(supplyChunks.Fields, f => f.Name == "optimumIdleQueue" && f.FieldType.FullName == "System.Boolean");

            // Issue #893: loadOrGenerateChunkColumn_OnChunkThread must not hoist its Done closure
            // allocation before the ChunkColumnLoadRequest::get_CurrentIncompletePass() branch.
            MethodDefinition loadMethod = supplyChunks.Methods.Single(
                m => m.Name == "loadOrGenerateChunkColumn_OnChunkThread" && m.Parameters.Count == 2);
            var instructions = loadMethod.Body.Instructions;

            int doneCheckIndex = -1;
            for (int i = 0; i < instructions.Count; i++)
            {
                if (instructions[i].Operand is MethodReference mr
                    && mr.DeclaringType.Name == "ChunkColumnLoadRequest"
                    && mr.Name == "get_CurrentIncompletePass")
                {
                    doneCheckIndex = i;
                    break;
                }
            }
            Assert.True(doneCheckIndex > 0, "Expected ChunkColumnLoadRequest::get_CurrentIncompletePass() check in loadOrGenerateChunkColumn_OnChunkThread.");

            // Locate the conditional branch (bne.un / bne.un.s) right after get_CurrentIncompletePass()
            // that skips the EnumWorldGenPass.Done block when the column is not Done.
            int doneBranchIndex = -1;
            int doneSkipTargetIndex = -1;
            for (int i = doneCheckIndex + 1; i < Math.Min(instructions.Count, doneCheckIndex + 6); i++)
            {
                if (instructions[i].OpCode.Code is Code.Bne_Un or Code.Bne_Un_S
                    && instructions[i].Operand is Instruction target)
                {
                    doneBranchIndex = i;
                    doneSkipTargetIndex = instructions.IndexOf(target);
                    break;
                }
            }
            Assert.True(doneBranchIndex > doneCheckIndex, "Expected bne.un branch after get_CurrentIncompletePass().");
            Assert.True(doneSkipTargetIndex > doneBranchIndex, "Expected bne.un branch target past the Done block.");

            var displayClassNewobjs = new List<(int Index, MethodReference Ctor)>();
            for (int i = 0; i < instructions.Count; i++)
            {
                if (instructions[i].OpCode.Code == Code.Newobj
                    && instructions[i].Operand is MethodReference ctor
                    && ctor.DeclaringType.Name.Contains("DisplayClass", StringComparison.Ordinal))
                {
                    displayClassNewobjs.Add((i, ctor));
                }
            }

            Assert.NotEmpty(displayClassNewobjs);
            Assert.All(displayClassNewobjs, entry => Assert.True(
                entry.Index > doneBranchIndex && entry.Index < doneSkipTargetIndex,
                $"Closure allocation '{entry.Ctor.DeclaringType.FullName}' at instruction {entry.Index} must sit strictly inside the Done branch ({doneBranchIndex}..{doneSkipTargetIndex})."));

            // Verify the cloned closure body preserves both mainThreadLoadChunkColumn and elementsByIndex.Remove.
            string closureTypeName = displayClassNewobjs[0].Ctor.DeclaringType.Name;
            TypeDefinition closureType = supplyChunks.NestedTypes.Single(t => t.Name == closureTypeName);
            MethodDefinition closureBody = closureType.Methods.Single(
                m => m.Name.StartsWith("<loadOrGenerateChunkColumn_OnChunkThread>", StringComparison.Ordinal));
            Assert.Contains(closureBody.Body.Instructions, ins =>
                ins.Operand is MethodReference mr && mr.Name == "mainThreadLoadChunkColumn");
            Assert.Contains(closureBody.Body.Instructions, ins =>
                ins.Operand is FieldReference fr && fr.Name == "elementsByIndex");

            // Verify GetUpdateInterval reads optimumIdleQueue and OnSeparateThreadTick / OnBeginGameReady update it.
            MethodDefinition getInterval = supplyChunks.Methods.Single(m => m.Name == "GetUpdateInterval" && m.Parameters.Count == 0);
            Assert.Contains(getInterval.Body.Instructions, ins =>
                ins.OpCode.Code == Code.Ldfld && ins.Operand is FieldReference fr && fr.Name == "optimumIdleQueue");

            MethodDefinition onTick = supplyChunks.Methods.Single(m => m.Name == "OnSeparateThreadTick" && m.Parameters.Count == 0);
            Assert.Contains(onTick.Body.Instructions, ins =>
                ins.OpCode.Code == Code.Stfld && ins.Operand is FieldReference fr && fr.Name == "optimumIdleQueue");

            MethodDefinition onBeginReady = supplyChunks.Methods.Single(m => m.Name == "OnBeginGameReady" && m.Parameters.Count == 1);
            Assert.Contains(onBeginReady.Body.Instructions, ins =>
                ins.OpCode.Code == Code.Stfld && ins.Operand is FieldReference fr && fr.Name == "optimumIdleQueue");
        }
        finally
        {
            TryDeleteTempFile(tempPatchedPath);
        }
    }

    [Fact]
    public void PatchedTickAndGetUpdateIntervalYieldWhenQueueMakesNoProgress()
    {
        string patchedPath = BuildLivePatchedVintagestoryLib(out string tempPatchedPath);
        string repoRoot = Path.GetDirectoryName(PatchReader.FindRepositoryFile("VintageStory.slnx"))!;
        string tempDataDir = Path.Combine(Path.GetTempPath(), $"optimum-supplychunks-data-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDataDir);

        // Load VintagestoryAPI inside the isolated ALC so GamePaths.DataPath is private to this test
        // and cannot race with parallel xUnit tests that mutate GamePaths.DataPath in the default ALC.
        var loadContext = new PatchedServerLoadContext(repoRoot);
        try
        {
            Assembly patchedLib = loadContext.LoadFromAssemblyPath(patchedPath);
            Assembly isolatedApi = loadContext.LoadFromAssemblyName(new AssemblyName("VintagestoryAPI"));
            Type gamePathsType = isolatedApi.GetType("Vintagestory.API.Config.GamePaths", throwOnError: true)!;
            gamePathsType.GetField("DataPath", BindingFlags.Static | BindingFlags.Public)!.SetValue(null, tempDataDir);

            Type supplyChunksType = patchedLib.GetType("Vintagestory.Server.ServerSystemSupplyChunks", throwOnError: true)!;
            Type serverSystemType = patchedLib.GetType("Vintagestory.Server.ServerSystem", throwOnError: true)!;
            Type serverMainType = patchedLib.GetType("Vintagestory.Server.ServerMain", throwOnError: true)!;
            Type serverConfigType = patchedLib.GetType("Vintagestory.Server.ServerConfig", throwOnError: true)!;
            Type serverWorldMapType = patchedLib.GetType("Vintagestory.Server.ServerWorldMap", throwOnError: true)!;
            Type chunkThreadType = patchedLib.GetType("Vintagestory.Server.ChunkServerThread", throwOnError: true)!;
            Type requestType = patchedLib.GetType("Vintagestory.Server.ChunkColumnLoadRequest", throwOnError: true)!;
            Type magicNumType = patchedLib.GetType("Vintagestory.Server.MagicNum", throwOnError: true)!;
            Type runPhaseType = isolatedApi.GetType("Vintagestory.API.Server.EnumServerRunPhase", throwOnError: true)!;

            FieldInfo tickTimeField = magicNumType.GetField("ChunkThreadTickTime", BindingFlags.Static | BindingFlags.Public)!;
            int tickTime = (int)tickTimeField.GetValue(null)!;
            if (tickTime <= 0)
            {
                tickTime = 5;
                tickTimeField.SetValue(null, tickTime);
            }
            FieldInfo colsPerTickField = magicNumType.GetField("ChunkColumnsToGeneratePerThreadTick", BindingFlags.Static | BindingFlags.Public)!;
            if ((int)colsPerTickField.GetValue(null)! <= 0)
            {
                colsPerTickField.SetValue(null, 15);
            }

            object server = RuntimeHelpers.GetUninitializedObject(serverMainType);
            InitFieldWithNewInstance(serverMainType, server, "deleteChunkColumns");
            InitFieldWithNewInstance(serverMainType, server, "deleteMapRegions");
            InitFieldWithNewInstance(serverMainType, server, "requestedChunkColumnsLock");
            InitFieldWithNewInstance(serverMainType, server, "requestedChunkColumns");
            InitFieldWithNewInstance(serverMainType, server, "fastChunkQueue");
            InitFieldWithNewInstance(serverMainType, server, "simpleLoadRequests");
            InitFieldWithNewInstance(serverMainType, server, "peekChunkColumnQueue");
            InitFieldWithNewInstance(serverMainType, server, "testChunkExistsQueue");
            serverMainType.GetField("WorldMap", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(server, RuntimeHelpers.GetUninitializedObject(serverWorldMapType));
            serverMainType.GetField("Config", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(server, RuntimeHelpers.GetUninitializedObject(serverConfigType));

            object chunkThread = RuntimeHelpers.GetUninitializedObject(chunkThreadType);
            FieldInfo reqQueueField = chunkThreadType.GetField("requestedChunkColumns", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!;
            object reqQueue = Activator.CreateInstance(reqQueueField.FieldType, 8, 1)!;
            reqQueueField.SetValue(chunkThread, reqQueue);
            FieldInfo additionalThreadsField = chunkThreadType.GetField("additionalWorldGenThreadsCount", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

            object supplyChunks = RuntimeHelpers.GetUninitializedObject(supplyChunksType);
            serverSystemType.GetField("server", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.SetValue(supplyChunks, server);
            supplyChunksType.GetField("chunkthread", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(supplyChunks, chunkThread);
            supplyChunksType.GetField("optimumSafetyChecked", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(supplyChunks, true);

            FieldInfo is8CoreField = supplyChunksType.GetField("is8Core", BindingFlags.Instance | BindingFlags.NonPublic)!;
            FieldInfo idleQueueField = supplyChunksType.GetField("optimumIdleQueue", BindingFlags.Instance | BindingFlags.NonPublic)!;
            FieldInfo pauseWorldgenField = supplyChunksType.GetField("pauseAllWorldgenThreads", BindingFlags.Instance | BindingFlags.NonPublic)!;
            FieldInfo runPhaseField = serverMainType.GetField("RunPhase", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;

            MethodInfo getUpdateInterval = supplyChunksType.GetMethod("GetUpdateInterval", BindingFlags.Instance | BindingFlags.Public)!;
            MethodInfo onSeparateThreadTick = supplyChunksType.GetMethod("OnSeparateThreadTick", BindingFlags.Instance | BindingFlags.Public)!;

            // 1. Empty queue -> ChunkThreadTickTime even on 8-core serial.
            is8CoreField.SetValue(supplyChunks, true);
            idleQueueField.SetValue(supplyChunks, false);
            additionalThreadsField.SetValue(chunkThread, 0);
            Assert.Equal(tickTime, (int)getUpdateInterval.Invoke(supplyChunks, null)!);

            // Enqueue one pending column request into requestedChunkColumns.
            object dummyRequest = RuntimeHelpers.GetUninitializedObject(requestType);
            MethodInfo enqueueMethod = reqQueueField.FieldType.GetMethod("Enqueue", BindingFlags.Instance | BindingFlags.Public)!;
            enqueueMethod.Invoke(reqQueue, new[] { dummyRequest });

            // 2. Non-empty queue, 8-core, serial, before idle transition -> -1 (full speed).
            Assert.Equal(-1, (int)getUpdateInterval.Invoke(supplyChunks, null)!);

            // 3. Execute real OnSeparateThreadTick outside RunGame -> sets optimumIdleQueue = true -> yields ChunkThreadTickTime.
            runPhaseField.SetValue(server, Enum.Parse(runPhaseType, "LoadGame"));
            onSeparateThreadTick.Invoke(supplyChunks, null);
            Assert.True((bool)idleQueueField.GetValue(supplyChunks)!);
            Assert.Equal(tickTime, (int)getUpdateInterval.Invoke(supplyChunks, null)!);

            // 4. Execute real OnSeparateThreadTick in RunGame with a non-empty queue that makes zero progress
            // (pauseAllWorldgenThreads = 1 forces tryLoadOrGenerateChunkColumnsInQueue() -> false) -> yields ChunkThreadTickTime.
            idleQueueField.SetValue(supplyChunks, false);
            Assert.Equal(-1, (int)getUpdateInterval.Invoke(supplyChunks, null)!);
            runPhaseField.SetValue(server, Enum.Parse(runPhaseType, "RunGame"));
            pauseWorldgenField.SetValue(supplyChunks, 1);
            onSeparateThreadTick.Invoke(supplyChunks, null);
            Assert.True((bool)idleQueueField.GetValue(supplyChunks)!);
            Assert.Equal(tickTime, (int)getUpdateInterval.Invoke(supplyChunks, null)!);

            // 5. Non-empty queue, 8-core, parallel worldgen workers active -> ChunkThreadTickTime even when optimumIdleQueue is false.
            idleQueueField.SetValue(supplyChunks, false);
            additionalThreadsField.SetValue(chunkThread, 2);
            Assert.Equal(tickTime, (int)getUpdateInterval.Invoke(supplyChunks, null)!);

            // 6. Non-empty queue, <8-core -> ChunkThreadTickTime.
            additionalThreadsField.SetValue(chunkThread, 0);
            is8CoreField.SetValue(supplyChunks, false);
            Assert.Equal(tickTime, (int)getUpdateInterval.Invoke(supplyChunks, null)!);
        }
        finally
        {
            loadContext.Unload();
            TryDeleteTempFile(tempPatchedPath);
            TryDeleteTempDir(tempDataDir);
        }
    }

    [Fact]
    public void SelfConsistencyVerifierResolvesGenericInstanceFieldsAndRejectsMismatches()
    {
        using AssemblyDefinition asm = AssemblyDefinition.CreateAssembly(
            new AssemblyNameDefinition("GenericFieldVerify", new Version(1, 0)),
            "GenericFieldVerify",
            ModuleKind.Dll);
        ModuleDefinition mod = asm.MainModule;

        // Define generic Wrapper<TKey, TValue> and Pair<TKey, TValue> with T-typed and nested generic-typed fields.
        var wrapperType = new TypeDefinition("TestNs", "Wrapper`2", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class, mod.TypeSystem.Object);
        wrapperType.GenericParameters.Add(new GenericParameter("TKey", wrapperType));
        wrapperType.GenericParameters.Add(new GenericParameter("TValue", wrapperType));
        mod.Types.Add(wrapperType);

        var pairType = new TypeDefinition("TestNs", "Pair`2", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class, mod.TypeSystem.Object);
        var pairT0 = new GenericParameter("TKey", pairType);
        var pairT1 = new GenericParameter("TValue", pairType);
        pairType.GenericParameters.Add(pairT0);
        pairType.GenericParameters.Add(pairT1);

        var directField = new FieldDefinition("First", Mono.Cecil.FieldAttributes.Public, pairT0);
        var nestedFieldType = new GenericInstanceType(wrapperType);
        nestedFieldType.GenericArguments.Add(mod.TypeSystem.Int64);
        nestedFieldType.GenericArguments.Add(pairT1);
        var nestedField = new FieldDefinition("Map", Mono.Cecil.FieldAttributes.Public, nestedFieldType);
        pairType.Fields.Add(directField);
        pairType.Fields.Add(nestedField);
        mod.Types.Add(pairType);

        var callerType = new TypeDefinition("TestNs", "Caller", Mono.Cecil.TypeAttributes.Public | Mono.Cecil.TypeAttributes.Class, mod.TypeSystem.Object);
        mod.Types.Add(callerType);

        var selfScope = new AssemblyNameReference("GenericFieldVerify", new Version(1, 0));
        var openPairRef = new TypeReference("TestNs", "Pair`2", mod, selfScope);
        var refNamedT0 = new GenericParameter("TKey", openPairRef);
        var refNamedT1 = new GenericParameter("TValue", openPairRef);
        openPairRef.GenericParameters.Add(refNamedT0);
        openPairRef.GenericParameters.Add(refNamedT1);

        var closedPairRef = new GenericInstanceType(openPairRef);
        closedPairRef.GenericArguments.Add(mod.TypeSystem.Int64);
        closedPairRef.GenericArguments.Add(mod.TypeSystem.String);

        var openWrapperRef = new TypeReference("TestNs", "Wrapper`2", mod, selfScope);
        openWrapperRef.GenericParameters.Add(new GenericParameter("K", openWrapperRef));
        openWrapperRef.GenericParameters.Add(new GenericParameter("V", openWrapperRef));

        var testMethod = new MethodDefinition("Read", Mono.Cecil.MethodAttributes.Public | Mono.Cecil.MethodAttributes.Static, mod.TypeSystem.Object);
        testMethod.Parameters.Add(new ParameterDefinition(closedPairRef));
        var il = testMethod.Body.GetILProcessor();
        il.Emit(OpCodes.Ldarg_0);
        var ldfldInstr = il.Create(OpCodes.Ldfld, new FieldReference("First", refNamedT0, closedPairRef));
        il.Append(ldfldInstr);
        il.Emit(OpCodes.Box, mod.TypeSystem.Int64);
        il.Emit(OpCodes.Ret);
        callerType.Methods.Add(testMethod);

        // 1. Named GenericParameter on direct T0 field -> passes.
        Assert.Empty(SelfConsistencyVerifier.VerifySelfReferences(mod));

        // 2. Renamed GenericParameter ("TItem0", "TItem1") and real PE-reloaded positional (!0, !1)
        // on direct and nested Wrapper<long, !1> fields -> passes.
        var renamedPairRef = new TypeReference("TestNs", "Pair`2", mod, selfScope);
        var renamedT0 = new GenericParameter("TItem0", renamedPairRef);
        var renamedT1 = new GenericParameter("TItem1", renamedPairRef);
        renamedPairRef.GenericParameters.Add(renamedT0);
        renamedPairRef.GenericParameters.Add(renamedT1);
        var renamedClosedPair = new GenericInstanceType(renamedPairRef);
        renamedClosedPair.GenericArguments.Add(mod.TypeSystem.Int64);
        renamedClosedPair.GenericArguments.Add(mod.TypeSystem.String);

        ldfldInstr.Operand = new FieldReference("First", renamedT0, renamedClosedPair);
        Assert.Empty(SelfConsistencyVerifier.VerifySelfReferences(mod));

        var renamedNested = new GenericInstanceType(openWrapperRef);
        renamedNested.GenericArguments.Add(mod.TypeSystem.Int64);
        renamedNested.GenericArguments.Add(renamedT1);
        ldfldInstr.Operand = new FieldReference("Map", renamedNested, renamedClosedPair);
        Assert.Empty(SelfConsistencyVerifier.VerifySelfReferences(mod));

        // Round-trip through PE metadata so Cecil deserializes MemberRef field signatures with
        // unnamed positional GenericParameters (!0, !1), matching real on-disk patched assemblies.
        using (var peStream = new MemoryStream())
        {
            asm.Write(peStream);
            peStream.Position = 0;
            using AssemblyDefinition reloaded = AssemblyDefinition.ReadAssembly(peStream);
            MethodDefinition reloadedRead = reloaded.MainModule.GetType("TestNs.Caller")!.Methods.Single(m => m.Name == "Read");
            FieldReference reloadedFieldRef = (FieldReference)reloadedRead.Body.Instructions[1].Operand;
            Assert.Contains("!1", reloadedFieldRef.FieldType.FullName, StringComparison.Ordinal);
            Assert.Empty(SelfConsistencyVerifier.VerifySelfReferences(reloaded.MainModule));
        }

        // 3. Closed/instantiated type arg (System.String instead of open !1) in MemberRef field signature -> rejected.
        var closedNested = new GenericInstanceType(openWrapperRef);
        closedNested.GenericArguments.Add(mod.TypeSystem.Int64);
        closedNested.GenericArguments.Add(mod.TypeSystem.String);
        ldfldInstr.Operand = new FieldReference("Map", closedNested, closedPairRef);
        List<string> closedErrors = SelfConsistencyVerifier.VerifySelfReferences(mod);
        Assert.Single(closedErrors);
        Assert.Contains("mismatched type", closedErrors[0]);

        // 4. Wrong generic parameter position (TKey/!0 instead of TValue/!1 on Pair<TKey, TValue>.Map) -> rejected.
        var swappedNested = new GenericInstanceType(openWrapperRef);
        swappedNested.GenericArguments.Add(mod.TypeSystem.Int64);
        swappedNested.GenericArguments.Add(refNamedT0);
        ldfldInstr.Operand = new FieldReference("Map", swappedNested, closedPairRef);
        List<string> swappedErrors = SelfConsistencyVerifier.VerifySelfReferences(mod);
        Assert.Single(swappedErrors);
        Assert.Contains("mismatched type", swappedErrors[0]);

        // 5. Missing field on generic instance -> rejected.
        ldfldInstr.Operand = new FieldReference("NoSuchField", refNamedT0, closedPairRef);
        List<string> missingErrors = SelfConsistencyVerifier.VerifySelfReferences(mod);
        Assert.Single(missingErrors);
        Assert.Contains("missing field", missingErrors[0]);

        // 6. Wrong generic argument count on declaring GenericInstanceType (1 arg vs 2 params) -> rejected.
        var wrongArityPair = new GenericInstanceType(openPairRef);
        wrongArityPair.GenericArguments.Add(mod.TypeSystem.Int64);
        ldfldInstr.Operand = new FieldReference("First", refNamedT0, wrongArityPair);
        List<string> arityErrors = SelfConsistencyVerifier.VerifySelfReferences(mod);
        Assert.Single(arityErrors);
        Assert.Contains("generic-arity-mismatched", arityErrors[0]);
    }

    private static void InitFieldWithNewInstance(Type declaringType, object target, string fieldName)
    {
        FieldInfo field = declaringType.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!;
        field.SetValue(target, Activator.CreateInstance(field.FieldType));
    }

    private static string BuildLivePatchedVintagestoryLib(out string tempPatchedPath)
    {
        string buildLibDir = Path.GetDirectoryName(PatchReader.FindRepositoryFile("build/VintagestoryLib/VintagestoryLib.csproj"))!;
        string? compiledLibPath = new[] { "Release", "Debug" }
            .Select(config => Path.GetFullPath(Path.Combine(buildLibDir, "bin", config, "net10.0", "VintagestoryLib.dll")))
            .Where(File.Exists)
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();
        Assert.NotNull(compiledLibPath);

        string? vanillaLibPath = new[]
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
        Assert.NotNull(vanillaLibPath);

        tempPatchedPath = Path.Combine(Path.GetTempPath(), $"optimum-supplychunks-893-{Guid.NewGuid():N}.dll");
        int exitCode = Optimum.Patcher.Program.Run(new[] { vanillaLibPath!, compiledLibPath!, tempPatchedPath });
        Assert.Equal(0, exitCode);
        return tempPatchedPath;
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteTempDir(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class PatchedServerLoadContext : AssemblyLoadContext
    {
        private readonly string[] probeDirs;

        public PatchedServerLoadContext(string repoRoot)
            : base($"OptimumSupplyChunks893-{Guid.NewGuid():N}", isCollectible: true)
        {
            probeDirs = new[]
            {
                Path.Combine(repoRoot, "bin", "Release", "net10.0"),
                Path.Combine(repoRoot, "bin", "Debug", "net10.0"),
                Path.Combine(repoRoot, ".vanilla", "linux-x64", "vintagestory"),
                Path.Combine(repoRoot, ".vanilla", "linux-x64", "vintagestory", "Lib"),
                Path.Combine(repoRoot, ".vanilla", "linux-arm64", "vintagestory"),
                Path.Combine(repoRoot, ".vanilla", "linux-arm64", "vintagestory", "Lib"),
                Path.Combine(repoRoot, ".vanilla", "win-x64", "vintagestory"),
                Path.Combine(repoRoot, ".vanilla", "win-x64", "vintagestory", "Lib"),
                Path.Combine(repoRoot, ".vanilla", "osx-arm64", "vintagestory"),
                Path.Combine(repoRoot, ".vanilla", "osx-arm64", "vintagestory", "Lib"),
                Path.Combine(repoRoot, ".vanilla", "osx-x64", "vintagestory"),
                Path.Combine(repoRoot, ".vanilla", "osx-x64", "vintagestory", "Lib"),
            };
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            foreach (string dir in probeDirs)
            {
                string candidate = Path.Combine(dir, assemblyName.Name + ".dll");
                if (File.Exists(candidate))
                {
                    return LoadFromAssemblyPath(candidate);
                }
            }
            return null;
        }
    }
}
