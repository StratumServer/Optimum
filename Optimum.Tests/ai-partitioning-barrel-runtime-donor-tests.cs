#nullable enable
using System;
using System.Collections;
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
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Datastructures;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// Issue #836: verifies that AiTaskManager invocation-list enumeration, AiTaskSeekFoodAndEat(R)
/// search phase dispersion and jitter, EntityPartitioning chunk pooling / RePartitionPlayer /
/// closure-free nearest queries, and BlockEntityBarrel dirty-gated recipe matching are shipped
/// in ModPatcher's runtime-patched VSEssentials.dll and VSSurvivalMod.dll.
/// </summary>
public sealed class AiPartitioningBarrelRuntimeDonorTests
{
    private static string RepoRoot()
    {
        return Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(PatchReader.FindRepositoryFile("Optimum.Patcher/mod-patcher.cs"))!,
            ".."));
    }

    private static void WithPatchedMod(string modKey, string modProject, Action<Assembly, string> test)
    {
        string root = RepoRoot();
        string vanillaPath = Path.Combine(root, ".vanilla", "win-x64", "runtime-donors", "Mods", $"{modProject}.dll");
        string compiledPath = Path.Combine(root, ".build", "runtime-donors", modProject, "bin", "Release", "net10.0", $"{modProject}.dll");
        if (!File.Exists(vanillaPath) || !File.Exists(compiledPath))
        {
            return;
        }

        string output = Path.Combine(Path.GetTempPath(), $"optimum_836_{modKey}_{Guid.NewGuid():N}.dll");
        PatchedModLoadContext? alc = null;
        try
        {
            Assert.True(Optimum.Patcher.ModPatcher.Patch(modKey, vanillaPath, compiledPath, output));
            alc = new PatchedModLoadContext(modProject, output);
            test(alc.LoadFromAssemblyPath(output), output);
        }
        finally
        {
            alc?.Unload();
            try { File.Delete(output); } catch (IOException) { }
        }
    }

    [Fact]
    public void ShippedVSEssentials_ContainsAiTaskAndEntityPartitioningOptimizationsInIL()
    {
        WithPatchedMod("vsessentials", "VSEssentials", (_, patchedPath) =>
        {
            using var module = ModuleDefinition.ReadModule(patchedPath);

            // 1. AiTaskManager uses Delegate.EnumerateInvocationList, never GetInvocationList or LINQ Cast.
            TypeDefinition aiManager = module.GetType("Vintagestory.GameContent.AiTaskManager")!;
            MethodDefinition shouldExec = aiManager.Methods.Single(m => m.Name == "ShouldExecuteTask" && m.Parameters.Count == 1);
            MethodDefinition execTask = aiManager.Methods.Single(m => m.Name == "ExecuteTask" && m.Parameters.Count == 2);

            foreach (var method in new[] { shouldExec, execTask })
            {
                var calls = method.Body.Instructions
                    .Where(i => i.OpCode.Code is Code.Call or Code.Callvirt && i.Operand is MethodReference)
                    .Select(i => ((MethodReference)i.Operand).Name)
                    .ToList();
                Assert.Contains("EnumerateInvocationList", calls);
                Assert.DoesNotContain("GetInvocationList", calls);
                Assert.DoesNotContain("Cast", calls);
            }

            // 2. AiTaskSeekFoodAndEat & AiTaskSeekFoodAndEatR randomize initial phase and apply jitter.
            foreach (string typeName in new[]
            {
                "Vintagestory.GameContent.AiTaskSeekFoodAndEat",
                "Vintagestory.GameContent.AiTaskSeekFoodAndEatR",
            })
            {
                TypeDefinition foodType = module.GetType(typeName)!;
                MethodDefinition afterInit = foodType.Methods.Single(m => m.Name == "AfterInitialize" && m.Parameters.Count == 0);
                MethodDefinition shouldFood = foodType.Methods.Single(m => m.Name == "ShouldExecute" && m.Parameters.Count == 0);

                Assert.Contains(afterInit.Body.Instructions, i => i.Operand is MethodReference { Name: "Next" });
                Assert.Contains(shouldFood.Body.Instructions, i => i.Operand is MethodReference { Name: "Next" });
            }

            // 3. EntityPartitionChunk.Clear (internal) and EntityPartitioning pool / RePartitionPlayer / FindNearestEntityInternal.
            TypeDefinition chunkType = module.GetType("Vintagestory.GameContent.EntityPartitionChunk")!;
            MethodDefinition clearMethod = chunkType.Methods.Single(m => m.Name == "Clear" && m.Parameters.Count == 0);
            Assert.True(clearMethod.IsAssembly, "EntityPartitionChunk.Clear should be internal");

            TypeDefinition partType = module.GetType("Vintagestory.GameContent.EntityPartitioning")!;
            Assert.Contains(partType.Fields, f => f.Name == "chunkPool");
            Assert.Contains(partType.Methods, m => m.Name == "PartitionSingleEntity" && m.Parameters.Count == 1);
            Assert.Contains(partType.Methods, m => m.Name == "FindNearestEntityInternal" && m.Parameters.Count == 5);

            MethodDefinition rePart = partType.Methods.Single(m => m.Name == "RePartitionPlayer" && m.Parameters.Count == 1);
            var rePartCalls = rePart.Body.Instructions
                .Where(i => i.Operand is MethodReference)
                .Select(i => ((MethodReference)i.Operand).Name)
                .ToList();
            Assert.Contains("PartitionSingleEntity", rePartCalls);
            Assert.DoesNotContain("PartitionEntities", rePartCalls);

            MethodDefinition getNearest = partType.Methods.Single(m => m.Name == "GetNearestEntity" && m.Parameters.Count == 4);
            MethodDefinition getNearestInteract = partType.Methods.Single(m => m.Name == "GetNearestInteractableEntity" && m.Parameters.Count == 3);
            MethodDefinition findNearest = partType.Methods.Single(m => m.Name == "FindNearestEntityInternal" && m.Parameters.Count == 5);
            foreach (var method in new[] { getNearest, getNearestInteract })
            {
                Assert.True(method.NoInlining, $"{method.Name} must keep NoInlining for Harmony patch compatibility");
                Assert.DoesNotContain(method.Body.Instructions, i => i.OpCode.Code == Code.Newobj);
                Assert.Contains(method.Body.Instructions, i => i.Operand is MethodReference { Name: "FindNearestEntityInternal" });
            }
            Assert.DoesNotContain(findNearest.Body.Instructions, i => i.OpCode.Code == Code.Newobj);
        });
    }

    [Fact]
    public void ShippedVSSurvivalMod_ContainsBlockEntityBarrelDirtyGateInIL()
    {
        WithPatchedMod("vssurvivalmod", "VSSurvivalMod", (_, patchedPath) =>
        {
            using var module = ModuleDefinition.ReadModule(patchedPath);
            TypeDefinition barrel = module.GetType("Vintagestory.GameContent.BlockEntityBarrel")!;

            Assert.Contains(barrel.Fields, f => f.Name == "optimumRecipeChecked");
            MethodDefinition markDirty = barrel.Methods.Single(m => m.Name == "MarkDirty" && m.Parameters.Count == 2);
            Assert.True(markDirty.Parameters[0].HasConstant, "MarkDirty redrawOnClient must preserve ECMA-335 Constant row");
            Assert.Equal(false, markDirty.Parameters[0].Constant);
            Assert.True(markDirty.Parameters[1].HasConstant, "MarkDirty skipPlayer must preserve ECMA-335 Constant row");
            Assert.Null(markDirty.Parameters[1].Constant);

            foreach (string methodName in new[] { "OnEvery3Second", "FindMatchingRecipe", "Inventory_SlotModified", "OnBlockPlaced", "MarkDirty" })
            {
                MethodDefinition method = barrel.Methods.Single(m => m.Name == methodName && (methodName == "MarkDirty" ? m.Parameters.Count == 2 : m.Parameters.Count == 1));
                Assert.Contains(method.Body.Instructions, i => i.Operand is FieldReference { Name: "optimumRecipeChecked" });
            }
        });
    }

    [Fact]
    public void ShippedAiTaskManager_EvaluatesAllSubscribersWithZeroSteadyStateAllocations()
    {
        WithPatchedMod("vsessentials", "VSEssentials", (asm, _) =>
        {
            Type managerType = asm.GetType("Vintagestory.GameContent.AiTaskManager")!;
            Type aiTaskType = asm.GetType("Vintagestory.API.Common.IAiTask")!;
            object manager = Activator.CreateInstance(managerType, new object?[] { null })!;

            int firstCalls = 0;
            int secondCalls = 0;
            EventInfo shouldEvent = managerType.GetEvent("OnShouldExecuteTask")!;
            Delegate first = CreateTaskPredicateDelegate(shouldEvent.EventHandlerType!, aiTaskType, () => { firstCalls++; return false; });
            Delegate second = CreateTaskPredicateDelegate(shouldEvent.EventHandlerType!, aiTaskType, () => { secondCalls++; return true; });

            shouldEvent.AddEventHandler(manager, first);
            shouldEvent.AddEventHandler(manager, second);

            MethodInfo shouldExec = managerType.GetMethod("ShouldExecuteTask", BindingFlags.Instance | BindingFlags.NonPublic)!;
            System.Func<bool> shouldCall = Expression.Lambda<System.Func<bool>>(
                Expression.Call(Expression.Constant(manager), shouldExec, Expression.Constant(null, aiTaskType))).Compile();

            // Vanilla &= evaluates every subscriber and returns false if any vetoed.
            Assert.False(shouldCall());
            Assert.Equal(1, firstCalls);
            Assert.Equal(1, secondCalls);

            // Warm up, then verify zero managed allocations across 200 steady-state checks.
            for (int i = 0; i < 10; i++) shouldCall();
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++)
            {
                Assert.False(shouldCall());
            }
            long after = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0, after - before);

            shouldEvent.RemoveEventHandler(manager, first);
            int secondBefore = secondCalls;
            Assert.True(shouldCall());
            Assert.Equal(secondBefore + 1, secondCalls);

            shouldEvent.RemoveEventHandler(manager, second);
            Assert.True(shouldCall());

            // Verify OnExecuteTask evaluates all subscribers, vetoes StartExecute, and allocates zero bytes.
            EventInfo execEvent = managerType.GetEvent("OnExecuteTask")!;
            int execFirst = 0;
            int execSecond = 0;
            Delegate vetoHandler1 = CreateExecuteVetoDelegate(execEvent.EventHandlerType!, aiTaskType, () => { execFirst++; return false; });
            Delegate vetoHandler2 = CreateExecuteVetoDelegate(execEvent.EventHandlerType!, aiTaskType, () => { execSecond++; return true; });
            execEvent.AddEventHandler(manager, vetoHandler1);
            execEvent.AddEventHandler(manager, vetoHandler2);

            MethodInfo execMethod = managerType.GetMethod("ExecuteTask", new[] { aiTaskType, typeof(int) })!;
            Action execCall = Expression.Lambda<Action>(
                Expression.Call(Expression.Constant(manager), execMethod, Expression.Constant(null, aiTaskType), Expression.Constant(0))).Compile();

            // Passing null task would NRE if veto did not return early.
            execCall();
            Assert.Equal(1, execFirst);
            Assert.Equal(1, execSecond);

            long execBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 200; i++)
            {
                execCall();
            }
            long execAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0, execAfter - execBefore);
            Assert.Equal(201, execFirst);
            Assert.Equal(201, execSecond);
        });
    }

    [Fact]
    public void ShippedAiTaskSeekFoodAndEat_DispersesInitialPhaseAndJittersCooldownAtRuntime()
    {
        WithPatchedMod("vsessentials", "VSEssentials", (asm, _) =>
        {
            var rng = new Random(12345);
            long elapsedMs = 50_000;
            IGameCalendar calendar = HighImpactBugFixRegressionTests.StubProxy<IGameCalendar>.Create((method, _) => method.Name switch
            {
                "get_TotalHours" => 100.0,
                "get_HourOfDay" => 12.0f,
                _ => null!,
            });
            IWorldAccessor world = HighImpactBugFixRegressionTests.StubProxy<IWorldAccessor>.Create((method, _) => method.Name switch
            {
                "get_Rand" => rng,
                "get_ElapsedMilliseconds" => elapsedMs,
                "get_Side" => EnumAppSide.Server,
                "get_Calendar" => calendar,
                _ => null!,
            });

            Type poiRegistryType = asm.GetType("Vintagestory.GameContent.POIRegistry")!;
            object poiRegistry = Activator.CreateInstance(poiRegistryType)!;

            // 1. Legacy AiTaskSeekFoodAndEat: AfterInitialize phase dispersion + ShouldExecute jitter.
            Type legacyType = asm.GetType("Vintagestory.GameContent.AiTaskSeekFoodAndEat")!;
            FieldInfo legacyLastSearch = legacyType.GetField("lastPOISearchTotalMs", BindingFlags.Instance | BindingFlags.NonPublic)!;
            FieldInfo legacyEntityField = FindInstanceField(legacyType, "entity");
            FieldInfo legacyWorldField = FindInstanceField(legacyType, "world");
            FieldInfo legacyDietField = legacyType.GetField("Diet", BindingFlags.Instance | BindingFlags.Public)!;
            FieldInfo legacyPoiField = legacyType.GetField("porregistry", BindingFlags.Instance | BindingFlags.NonPublic)!;
            FieldInfo legacyEatLooseField = legacyType.GetField("eatLooseItems", BindingFlags.Instance | BindingFlags.NonPublic)!;
            FieldInfo legacyExecChance = FindInstanceField(legacyType, "ExecutionChance");
            MethodInfo legacyAfterInit = legacyType.GetMethod("AfterInitialize", BindingFlags.Instance | BindingFlags.Public)!;
            MethodInfo legacyShouldExec = legacyType.GetMethod("ShouldExecute", BindingFlags.Instance | BindingFlags.Public)!;

            var legacySamples = new HashSet<long>();
            for (int i = 0; i < 40; i++)
            {
                object task = RuntimeHelpers.GetUninitializedObject(legacyType);
                legacyEntityField.SetValue(task, CreateMinimalAgent(world));
                legacyAfterInit.Invoke(task, null);
                long value = (long)legacyLastSearch.GetValue(task)!;
                Assert.InRange(value, elapsedMs - 14_999, elapsedMs);
                legacySamples.Add(value);
            }
            Assert.True(legacySamples.Count > 20, $"Expected dispersed initial search phases, got {legacySamples.Count} unique values.");

            var legacyJitterSamples = new HashSet<long>();
            object legacyJitterTask = RuntimeHelpers.GetUninitializedObject(legacyType);
            legacyEntityField.SetValue(legacyJitterTask, CreateMinimalAgent(world));
            legacyWorldField.SetValue(legacyJitterTask, world);
            legacyDietField.SetValue(legacyJitterTask, Activator.CreateInstance(asm.GetType("Vintagestory.GameContent.CreatureDiet")!));
            legacyPoiField.SetValue(legacyJitterTask, poiRegistry);
            legacyEatLooseField.SetValue(legacyJitterTask, false);
            legacyExecChance.SetValue(legacyJitterTask, 1.0);
            FindInstanceField(legacyType, "EntityLightLevels").SetValue(legacyJitterTask, new int[] { 0, 32 });
            for (int i = 0; i < 30; i++)
            {
                legacyLastSearch.SetValue(legacyJitterTask, elapsedMs - 20_000);
                bool result = (bool)legacyShouldExec.Invoke(legacyJitterTask, null)!;
                Assert.False(result);
                long stamped = (long)legacyLastSearch.GetValue(legacyJitterTask)!;
                Assert.InRange(stamped, elapsedMs - 1500, elapsedMs + 1500);
                legacyJitterSamples.Add(stamped);
            }
            Assert.True(legacyJitterSamples.Count > 15, $"Expected jittered cooldown stamps, got {legacyJitterSamples.Count} unique values.");

            // 2. Refactored AiTaskSeekFoodAndEatR: AfterInitialize phase dispersion + ShouldExecute jitter + zero-cooldown guard.
            Type refType = asm.GetType("Vintagestory.GameContent.AiTaskSeekFoodAndEatR")!;
            Type configType = asm.GetType("Vintagestory.GameContent.AiTaskSeekFoodAndEatConfig")!;
            FieldInfo refLastSearch = refType.GetField("lastPOISearchTotalMs", BindingFlags.Instance | BindingFlags.NonPublic)!;
            FieldInfo refEntityField = FindInstanceField(refType, "entity");
            FieldInfo refWorldField = FindInstanceField(refType, "world");
            FieldInfo refConfigField = FindInstanceField(refType, "baseConfig");
            FieldInfo refPoiField = refType.GetField("poiRegistry", BindingFlags.Instance | BindingFlags.NonPublic)!;
            FieldInfo initializedField = FindInstanceField(configType, "initialized");
            MethodInfo refAfterInit = refType.GetMethod("AfterInitialize", BindingFlags.Instance | BindingFlags.Public)!;
            MethodInfo refShouldExec = refType.GetMethod("ShouldExecute", BindingFlags.Instance | BindingFlags.Public)!;

            var refSamples = new HashSet<long>();
            for (int i = 0; i < 40; i++)
            {
                object task = RuntimeHelpers.GetUninitializedObject(refType);
                object config = Activator.CreateInstance(configType)!;
                initializedField.SetValue(config, true);
                refEntityField.SetValue(task, CreateMinimalAgent(world));
                refConfigField.SetValue(task, config);
                refAfterInit.Invoke(task, null);
                long value = (long)refLastSearch.GetValue(task)!;
                Assert.InRange(value, elapsedMs - 14_999, elapsedMs);
                refSamples.Add(value);
            }
            Assert.True(refSamples.Count > 20, $"Expected dispersed refactored search phases, got {refSamples.Count} unique values.");

            var refJitterSamples = new HashSet<long>();
            object refJitterTask = RuntimeHelpers.GetUninitializedObject(refType);
            object jitterConfig = Activator.CreateInstance(configType)!;
            initializedField.SetValue(jitterConfig, true);
            configType.GetField("EatLooseItems")!.SetValue(jitterConfig, false);
            configType.GetField("EatFoodSources")!.SetValue(jitterConfig, false);
            configType.GetField("ExecutionChance")!.SetValue(jitterConfig, 1.0f);
            refEntityField.SetValue(refJitterTask, CreateMinimalAgent(world));
            refWorldField.SetValue(refJitterTask, world);
            refConfigField.SetValue(refJitterTask, jitterConfig);
            refPoiField.SetValue(refJitterTask, poiRegistry);
            for (int i = 0; i < 30; i++)
            {
                refLastSearch.SetValue(refJitterTask, elapsedMs - 20_000);
                Assert.False((bool)refShouldExec.Invoke(refJitterTask, null)!);
                long stamped = (long)refLastSearch.GetValue(refJitterTask)!;
                Assert.InRange(stamped, elapsedMs - 1500, elapsedMs + 1500);
                refJitterSamples.Add(stamped);
            }
            Assert.True(refJitterSamples.Count > 15, $"Expected jittered refactored cooldown stamps, got {refJitterSamples.Count} unique values.");

            // Zero cooldown config must not add phase shift or jitter delay.
            object zeroTask = RuntimeHelpers.GetUninitializedObject(refType);
            object zeroConfig = Activator.CreateInstance(configType)!;
            initializedField.SetValue(zeroConfig, true);
            configType.GetField("PoiSearchCooldown")!.SetValue(zeroConfig, 0);
            configType.GetField("EatLooseItems")!.SetValue(zeroConfig, false);
            configType.GetField("EatFoodSources")!.SetValue(zeroConfig, false);
            configType.GetField("ExecutionChance")!.SetValue(zeroConfig, 1.0f);
            refEntityField.SetValue(zeroTask, CreateMinimalAgent(world));
            refWorldField.SetValue(zeroTask, world);
            refConfigField.SetValue(zeroTask, zeroConfig);
            refPoiField.SetValue(zeroTask, poiRegistry);
            refAfterInit.Invoke(zeroTask, null);
            Assert.Equal(0L, (long)refLastSearch.GetValue(zeroTask)!);
            Assert.False((bool)refShouldExec.Invoke(zeroTask, null)!);
            Assert.Equal(elapsedMs, (long)refLastSearch.GetValue(zeroTask)!);
        });
    }

    [Fact]
    public void ShippedEntityPartitioning_PoolsChunksCapsCapacityAndPreservesEntitiesOnRePartition()
    {
        WithPatchedMod("vsessentials", "VSEssentials", (asm, _) =>
        {
            Type partType = asm.GetType("Vintagestory.GameContent.EntityPartitioning")!;
            object partitioning = Activator.CreateInstance(partType)!;

            IBlockAccessor blockAccessor = HighImpactBugFixRegressionTests.StubProxy<IBlockAccessor>.Create((method, _) => method.Name switch
            {
                "get_MapSizeX" => 1024,
                "get_MapSizeY" => 256,
                "get_MapSizeZ" => 1024,
                _ => null!,
            });
            IWorldAccessor world = HighImpactBugFixRegressionTests.StubProxy<IWorldAccessor>.Create((method, _) =>
                method.Name == "get_BlockAccessor" ? blockAccessor : null!);
            ICoreAPI api = HighImpactBugFixRegressionTests.StubProxy<ICoreAPI>.Create((method, _) => method.Name switch
            {
                "get_World" => world,
                "get_Side" => EnumAppSide.Server,
                _ => null!,
            });

            partType.GetField("api", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(partitioning, api);
            var partitions = (IDictionary)partType.GetField("Partitions")!.GetValue(partitioning)!;
            MethodInfo partitionEntities = partType.GetMethod("PartitionEntities", BindingFlags.Instance | BindingFlags.NonPublic)!;
            MethodInfo rePartitionPlayer = partType.GetMethod("RePartitionPlayer", BindingFlags.Instance | BindingFlags.Public)!;
            Type searchEnumType = asm.GetType("Vintagestory.GameContent.EnumEntitySearchType")!;
            MethodInfo getNearest = partType.GetMethod("GetNearestEntity", new[]
            {
                typeof(Vec3d),
                typeof(double),
                typeof(ActionConsumable<Entity>),
                searchEnumType,
            })!;
            MethodInfo getNearestInteractable = partType.GetMethod("GetNearestInteractableEntity", new[]
            {
                typeof(Vec3d),
                typeof(double),
                typeof(ActionConsumable<Entity>),
            })!;
            object creaturesEnum = Enum.Parse(searchEnumType, "Creatures");

            Entity creatureNear = CreateEntityAt(100, 100, 100, isCreature: true, interactable: true);
            Entity creatureFar = CreateEntityAt(106, 100, 100, isCreature: true, interactable: true);
            Entity creatureNonInteract = CreateEntityAt(99, 100, 100, isCreature: true, interactable: false);
            var player = CreatePlayerAt(102, 100, 100);
            var allEntities = new List<Entity> { creatureNear, creatureFar, creatureNonInteract, player };

            // First rebuild populates Partitions.
            partitionEntities.Invoke(partitioning, new object[] { allEntities });
            Assert.Single(partitions);
            object firstChunkInstance = partitions.Values.Cast<object>().Single();

            // Second rebuild must reuse the pooled EntityPartitionChunk instance.
            partitionEntities.Invoke(partitioning, new object[] { allEntities });
            object secondChunkInstance = partitions.Values.Cast<object>().Single();
            Assert.Same(firstChunkInstance, secondChunkInstance);

            // RePartitionPlayer moves the player to another chunk WITHOUT wiping other entities.
            player.Pos.SetPos(200, 100, 200);
            rePartitionPlayer.Invoke(partitioning, new object[] { player });
            Assert.Equal(2, partitions.Count);

            var searchPos = new Vec3d(100, 100, 100);
            Entity? nearestInteractable = (Entity?)getNearestInteractable.Invoke(partitioning, new object?[] { searchPos, 16.0, null });
            Assert.Same(creatureNear, nearestInteractable);

            Entity? nearestAny = (Entity?)getNearest.Invoke(partitioning, new object?[] { searchPos, 16.0, (ActionConsumable<Entity>)(_ => true), creaturesEnum });
            Assert.Same(creatureNear, nearestAny);

            // Player must now be found at its new chunk and not at the old position.
            Entity? foundPlayer = (Entity?)getNearest.Invoke(partitioning, new object?[] { new Vec3d(200, 100, 200), 4.0, (ActionConsumable<Entity>)(e => ReferenceEquals(e, player)), creaturesEnum });
            Assert.Same(player, foundPlayer);

            // Null player guard must not throw.
            rePartitionPlayer.Invoke(partitioning, new object?[] { null });

            // EntityPartitionChunk.Clear drops oversized lists (Capacity > 64) to prevent unbounded pool retention.
            Type chunkType = asm.GetType("Vintagestory.GameContent.EntityPartitionChunk")!;
            object bigChunk = Activator.CreateInstance(chunkType)!;
            var entitiesArr = (List<Entity>[])chunkType.GetField("Entities")!.GetValue(bigChunk)!;
            entitiesArr[0] = new List<Entity>(128) { creatureNear };
            entitiesArr[1] = new List<Entity>(8) { creatureFar };
            chunkType.GetMethod("Clear", BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(bigChunk, null);
            Assert.Null(entitiesArr[0]);
            Assert.NotNull(entitiesArr[1]);
            Assert.Empty(entitiesArr[1]);

            // Verify chunkPool cap at 512.
            var spreadEntities = new List<Entity>(600);
            for (int i = 0; i < 600; i++)
            {
                int cx = (i % 30) * 32 + 4;
                int cz = (i / 30) * 32 + 4;
                spreadEntities.Add(CreateEntityAt(cx, 64, cz, isCreature: true, interactable: true));
            }
            partitionEntities.Invoke(partitioning, new object[] { spreadEntities });
            partitionEntities.Invoke(partitioning, new object[] { Array.Empty<Entity>() });
            object pool = partType.GetField("chunkPool", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(partitioning)!;
            int poolCount = (int)pool.GetType().GetProperty("Count")!.GetValue(pool)!;
            Assert.Equal(512, poolCount);
        });
    }

    [Fact]
    public void ShippedBlockEntityBarrel_HandlesDirtyInvalidationPlacementMarkDirtyByPlayerAndSealedWait()
    {
        WithPatchedMod("vssurvivalmod", "VSSurvivalMod", (asm, _) =>
        {
            Type barrelType = asm.GetType("Vintagestory.GameContent.BlockEntityBarrel")!;
            Type recipeType = asm.GetType("Vintagestory.GameContent.BarrelRecipe")!;
            Type registryType = asm.GetType("Vintagestory.GameContent.RecipeRegistrySystem")!;

            object registry = RuntimeHelpers.GetUninitializedObject(registryType);
            object emptyRecipes = Activator.CreateInstance(typeof(List<>).MakeGenericType(recipeType))!;
            registryType.GetField("BarrelRecipes")!.SetValue(registry, emptyRecipes);

            int recipeLookups = 0;
            double totalHours = 10.0;
            IGameCalendar calendar = HighImpactBugFixRegressionTests.StubProxy<IGameCalendar>.Create((method, _) =>
                method.Name == "get_TotalHours" ? totalHours : null!);
            IBlockAccessor blockAccessor = HighImpactBugFixRegressionTests.StubProxy<IBlockAccessor>.Create((_, _) => null!);
            IServerWorldAccessor world = HighImpactBugFixRegressionTests.StubProxy<IServerWorldAccessor>.Create((method, _) => method.Name switch
            {
                "get_BlockAccessor" => blockAccessor,
                "get_Calendar" => calendar,
                _ => null!,
            });
            IModLoader modLoader = HighImpactBugFixRegressionTests.StubProxy<IModLoader>.Create((method, _) =>
            {
                if (method.Name == "GetModSystem")
                {
                    recipeLookups++;
                    return registry;
                }
                return null!;
            });
            ICoreServerAPI api = HighImpactBugFixRegressionTests.StubProxy<ICoreServerAPI>.Create((method, _) => method.Name switch
            {
                "get_Side" => EnumAppSide.Server,
                "get_ModLoader" => modLoader,
                "get_World" => world,
                _ => null!,
            });

            object barrel = RuntimeHelpers.GetUninitializedObject(barrelType);
            var inventory = new InventoryGeneric(2, "barrel-0", null);
            inventory[0].Itemstack = new ItemStack();
            typeof(BlockEntity).GetField("Api", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(barrel, api);
            typeof(BlockEntity).GetField("Pos", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(barrel, new BlockPos(0, 0, 0));
            typeof(BlockEntity).GetField("Behaviors", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!.SetValue(barrel, new List<BlockEntityBehavior>());
            FindInstanceField(barrelType, "inventory").SetValue(barrel, inventory);

            FieldInfo checkedField = barrelType.GetField("optimumRecipeChecked", BindingFlags.Instance | BindingFlags.NonPublic)!;
            FieldInfo currentRecipeField = barrelType.GetField("CurrentRecipe", BindingFlags.Instance | BindingFlags.Public)!;
            FieldInfo sealedField = barrelType.GetField("Sealed", BindingFlags.Instance | BindingFlags.Public)!;
            FieldInfo sealedSinceField = barrelType.GetField("SealedSinceTotalHours", BindingFlags.Instance | BindingFlags.Public)!;
            MethodInfo onEvery3Second = barrelType.GetMethod("OnEvery3Second", BindingFlags.Instance | BindingFlags.NonPublic)!;
            MethodInfo findMatching = barrelType.GetMethod("FindMatchingRecipe", BindingFlags.Instance | BindingFlags.NonPublic, null, new[] { typeof(IPlayer) }, null)!;
            MethodInfo slotModified = barrelType.GetMethod("Inventory_SlotModified", BindingFlags.Instance | BindingFlags.NonPublic)!;
            MethodInfo onBlockPlaced = barrelType.GetMethod("OnBlockPlaced", BindingFlags.Instance | BindingFlags.Public)!;
            MethodInfo markDirty = barrelType.GetMethod("MarkDirty", new[] { typeof(bool), typeof(IPlayer) })!;

            // 1. Default CLR state is unchecked (false), so first 3s tick performs one recipe scan.
            Assert.False((bool)checkedField.GetValue(barrel)!);
            onEvery3Second.Invoke(barrel, new object[] { 3.0f });
            Assert.Equal(1, recipeLookups);
            Assert.True((bool)checkedField.GetValue(barrel)!);

            // 2. Subsequent 3s ticks must NOT re-scan while inventory is unchanged.
            for (int i = 0; i < 10; i++)
            {
                onEvery3Second.Invoke(barrel, new object[] { 3.0f });
            }
            Assert.Equal(1, recipeLookups);

            // 3. Inventory_SlotModified(0) and (1) re-trigger recipe lookup and re-mark checked.
            slotModified.Invoke(barrel, new object[] { 0 });
            Assert.Equal(2, recipeLookups);
            Assert.True((bool)checkedField.GetValue(barrel)!);
            slotModified.Invoke(barrel, new object[] { 1 });
            Assert.Equal(3, recipeLookups);
            Assert.True((bool)checkedField.GetValue(barrel)!);
            onEvery3Second.Invoke(barrel, new object[] { 3.0f });
            Assert.Equal(3, recipeLookups);

            // Unrelated slot id does not dirty or re-scan.
            slotModified.Invoke(barrel, new object[] { 2 });
            Assert.Equal(3, recipeLookups);
            Assert.True((bool)checkedField.GetValue(barrel)!);

            // 4. MarkDirty(true) (used by partial TakeOut / BlockCrock / BlockLinen / SetContent) invalidates cache.
            markDirty.Invoke(barrel, new object?[] { true, null });
            Assert.False((bool)checkedField.GetValue(barrel)!);
            onEvery3Second.Invoke(barrel, new object[] { 3.0f });
            Assert.Equal(4, recipeLookups);
            Assert.True((bool)checkedField.GetValue(barrel)!);

            // 5. OnBlockPlaced runs after Initialize and must reset optimumRecipeChecked = false.
            Assert.True((bool)checkedField.GetValue(barrel)!);
            onBlockPlaced.Invoke(barrel, new object?[] { null });
            Assert.False((bool)checkedField.GetValue(barrel)!);
            onEvery3Second.Invoke(barrel, new object[] { 3.0f });
            Assert.Equal(5, recipeLookups);
            Assert.True((bool)checkedField.GetValue(barrel)!);

            // 6. FindMatchingRecipe(byPlayer != null) when ALREADY checked must clear optimumRecipeChecked
            // so a player-scoped rejection does not suppress OnEvery3Second recovery.
            string libPath = Path.Combine(RepoRoot(), "build", "VintagestoryLib", "bin", "Release", "net10.0", "VintagestoryLib.dll");
            if (!File.Exists(libPath))
            {
                libPath = Path.Combine(RepoRoot(), ".vanilla", "win-x64", "vintagestory", "VintagestoryLib.dll");
            }
            Assert.True(File.Exists(libPath), $"Expected VintagestoryLib.dll at {libPath}");
            Assert.True((bool)checkedField.GetValue(barrel)!);
            Type concretePlayerType = Assembly.LoadFrom(libPath).GetTypes()
                .First(t => !t.IsAbstract && typeof(IPlayer).IsAssignableFrom(t));
            IPlayer player = (IPlayer)RuntimeHelpers.GetUninitializedObject(concretePlayerType);
            findMatching.Invoke(barrel, new object?[] { player });
            Assert.Equal(6, recipeLookups);
            Assert.False((bool)checkedField.GetValue(barrel)!);
            onEvery3Second.Invoke(barrel, new object[] { 3.0f });
            Assert.Equal(7, recipeLookups);
            Assert.True((bool)checkedField.GetValue(barrel)!);

            // 7. Sealed barrel waiting for SealHours skips TryCraftNow and allocates no ItemSlot[2] array.
            object sealRecipe = Activator.CreateInstance(recipeType)!;
            recipeType.GetProperty("SealHours")!.SetValue(sealRecipe, 24.0);
            currentRecipeField.SetValue(barrel, sealRecipe);
            sealedField.SetValue(barrel, true);
            sealedSinceField.SetValue(barrel, 5.0); // only 5h elapsed out of 24h
            onEvery3Second.Invoke(barrel, new object[] { 3.0f });
            Assert.True((bool)sealedField.GetValue(barrel)!);
        });
    }

    private static Delegate CreateTaskPredicateDelegate(Type delegateType, Type aiTaskType, System.Func<bool> callback)
    {
        ParameterExpression taskParam = Expression.Parameter(aiTaskType, "task");
        return Expression.Lambda(delegateType, Expression.Invoke(Expression.Constant(callback)), taskParam).Compile();
    }

    private static Delegate CreateExecuteVetoDelegate(Type delegateType, Type aiTaskType, System.Func<bool> callback)
    {
        ParameterExpression taskParam = Expression.Parameter(aiTaskType, "taskToExecute");
        ParameterExpression activeParam = Expression.Parameter(aiTaskType, "activeTask");
        return Expression.Lambda(delegateType, Expression.Invoke(Expression.Constant(callback)), taskParam, activeParam).Compile();
    }

    private sealed class MinimalEntity : Entity
    {
        private readonly bool creature;
        private readonly bool interactable;

        public MinimalEntity(bool creature, bool interactable)
        {
            this.creature = creature;
            this.interactable = interactable;
            Properties = new EntityProperties();
        }

        public override bool IsCreature => creature;
        public override bool IsInteractable => interactable;
    }

    private sealed class MinimalAgent : EntityAgent
    {
        public MinimalAgent(IWorldAccessor world)
        {
            World = world;
            Properties = new EntityProperties
            {
                Server = new EntityServerProperties(
                    Array.Empty<JsonObject>(),
                    new Dictionary<string, JsonObject>()),
            };
        }
    }

    private static FieldInfo FindInstanceField(Type type, string name)
    {
        for (Type? current = type; current != null; current = current.BaseType)
        {
            FieldInfo? field = current.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly);
            if (field != null) return field;
        }
        throw new InvalidOperationException($"Field {name} not found on {type.FullName}");
    }

    private static EntityAgent CreateMinimalAgent(IWorldAccessor world) => new MinimalAgent(world);

    private static Entity CreateEntityAt(double x, double y, double z, bool isCreature, bool interactable)
    {
        var entity = new MinimalEntity(isCreature, interactable);
        entity.Pos.SetPos(x, y, z);
        return entity;
    }

    private static EntityPlayer CreatePlayerAt(double x, double y, double z)
    {
        var player = new EntityPlayer();
        player.Pos.SetPos(x, y, z);
        return player;
    }

    private sealed class PatchedModLoadContext : AssemblyLoadContext
    {
        private readonly string modName;
        private readonly string patchedPath;

        public PatchedModLoadContext(string modName, string patchedPath) : base(isCollectible: true)
        {
            this.modName = modName;
            this.patchedPath = patchedPath;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            return string.Equals(assemblyName.Name, modName, StringComparison.OrdinalIgnoreCase)
                ? LoadFromAssemblyPath(patchedPath)
                : null;
        }
    }
}
