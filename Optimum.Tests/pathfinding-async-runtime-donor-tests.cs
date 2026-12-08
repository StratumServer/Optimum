#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Mono.Cecil;
using Mono.Cecil.Cil;
using Vintagestory.API.Common;
using Vintagestory.API.MathTools;
using Vintagestory.API.Server;
using Xunit;

namespace Optimum.Tests;

/// <summary>
/// Issue #831: the shipped VSEssentials is the vanilla mod rewritten by ModPatcher, so the
/// PathfindingAsync queue fixes must hold in the assembled runtime donor, not only in the fork.
/// </summary>
public sealed class PathfindingAsyncRuntimeDonorTests
{
    private const string RuntimePatch = "patches/runtime/VSEssentials/Vintagestory/Essentials/PathfindingAsync.cs.patch";

    [Fact]
    public void RuntimePatch_ChecksTheLimitBeforeDequeuingInBothLoops()
    {
        string patch = File.ReadAllText(PatchReader.FindRepositoryFile(RuntimePatch));
        string[] added = patch.Split('\n').Where(line => line.StartsWith('+') && !line.StartsWith("+++")).ToArray();

        Assert.Contains(added, line => line.Contains("if (count <= 5)"));
        Assert.Contains(added, line => line.Contains("int num = 2;"));
        Assert.Contains(added, line => line.Contains("while (num > 0 && (pathfinderTask = Next()) != null)"));
        Assert.Contains(added, line => line.Contains("while (maxCount > 0 && (pathfinderTask = Next()) != null)"));
        Assert.Contains(added, line => line.Contains("pathfinderTask.CreatureType);"));
        Assert.Contains(added, line => line.Contains("Exception thrown during main thread pathfinding"));
    }

    [Fact]
    public void AssembledRuntimeDonor_OffThreadBatchLimit_LeavesTheNextTaskQueued()
    {
        WithPatchedEssentials((asm, _) =>
        {
            var (system, queue, _) = CreateSystem(asm);
            List<PathfinderTask> tasks = Enqueue(queue, 101);

            // A null AStar makes every search throw inside the try, which still marks the task finished.
            MethodInfo processQueue = system.GetType().GetMethod("ProcessQueue")!;
            processQueue.Invoke(system, new object?[] { null, 100 });

            Assert.All(tasks.Take(100), task => Assert.True(task.Finished));
            Assert.False(tasks[100].Finished);
            Assert.True(queue.TryPeek(out PathfinderTask? next));
            Assert.Same(tasks[100], next);
        });
    }

    [Fact]
    public void AssembledRuntimeDonor_MainThreadOverflow_SkipsWhenFiveOrFewerQueued()
    {
        WithPatchedEssentials((asm, _) =>
        {
            var (system, queue, errors) = CreateSystem(asm);
            List<PathfinderTask> tasks = Enqueue(queue, 5);

            MethodInfo onMainThreadTick = system.GetType().GetMethod("OnMainThreadTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
            onMainThreadTick.Invoke(system, new object[] { 0.02f });

            Assert.All(tasks, task => Assert.False(task.Finished));
            Assert.Equal(5, queue.Count);
            Assert.Empty(errors);
        });
    }

    [Fact]
    public void AssembledRuntimeDonor_MainThreadOverflow_LeavesTheNextTaskQueuedAndLogsSearchErrors()
    {
        WithPatchedEssentials((asm, _) =>
        {
            var (system, queue, errors) = CreateSystem(asm);
            List<PathfinderTask> tasks = Enqueue(queue, 7);

            MethodInfo onMainThreadTick = system.GetType().GetMethod("OnMainThreadTick", BindingFlags.Instance | BindingFlags.NonPublic)!;
            onMainThreadTick.Invoke(system, new object[] { 0.02f });

            Assert.All(tasks.Take(2), task => Assert.True(task.Finished));
            Assert.All(tasks.Skip(2), task => Assert.False(task.Finished));
            Assert.Equal(5, queue.Count);
            Assert.Equal(2, errors.Count);
            Assert.All(errors, message => Assert.StartsWith("Exception thrown during main thread pathfinding", message));
        });
    }

    [Fact]
    public void AssembledRuntimeDonor_MainThreadOverflow_PassesTheTaskCreatureType()
    {
        WithPatchedEssentials((_, patchedPath) =>
        {
            using var module = ModuleDefinition.ReadModule(patchedPath);
            MethodDefinition method = module.GetType("Vintagestory.Essentials.PathfindingAsync").Methods.Single(m => m.Name == "OnMainThreadTick");
            Instruction[] body = method.Body.Instructions.ToArray();

            int call = Array.FindIndex(body, i => i.OpCode.Code is Code.Callvirt or Code.Call && i.Operand is MethodReference { Name: "FindPathAsWaypoints" });
            Assert.True(call > 0, "OnMainThreadTick must call FindPathAsWaypoints");
            Instruction creatureArgument = body[call - 1];
            Assert.Equal(Code.Ldfld, creatureArgument.OpCode.Code);
            Assert.Equal("CreatureType", ((FieldReference)creatureArgument.Operand).Name);
            Assert.Contains(method.Body.ExceptionHandlers, handler => handler.HandlerType == ExceptionHandlerType.Catch);
        });
    }

    private static void WithPatchedEssentials(Action<Assembly, string> test)
    {
        string root = Path.GetDirectoryName(PatchReader.FindRepositoryFile("VintageStory.slnx"))!;
        string vanillaPath = Path.Combine(root, ".vanilla/win-x64/runtime-donors/Mods/VSEssentials.dll");
        string compiledPath = Path.Combine(root, ".build/runtime-donors/VSEssentials/bin/Release/net10.0/VSEssentials.dll");
        if (!File.Exists(vanillaPath) || !File.Exists(compiledPath))
        {
            return;
        }

        string output = Path.Combine(Path.GetTempPath(), $"optimum_pathfinding_831_{Guid.NewGuid():N}.dll");
        PatchedEssentialsLoadContext? alc = null;
        try
        {
            Assert.True(Optimum.Patcher.ModPatcher.Patch("vsessentials", vanillaPath, compiledPath, output));
            alc = new PatchedEssentialsLoadContext(output);
            test(alc.LoadFromAssemblyPath(output), output);
        }
        finally
        {
            alc?.Unload();
            try { File.Delete(output); } catch (IOException) { }
        }
    }

    private static (object System, ConcurrentQueue<PathfinderTask> Queue, List<string> Errors) CreateSystem(Assembly asm)
    {
        Type type = asm.GetType("Vintagestory.Essentials.PathfindingAsync")!;
        object system = Activator.CreateInstance(type)!;
        var errors = new List<string>();

        ILogger logger = HighImpactBugFixRegressionTests.StubProxy<ILogger>.Create((method, args) =>
        {
            if (method.Name == "Error" && args.Length > 0 && args[0] is string format)
            {
                errors.Add(args.Length > 1 && args[1] is object[] formatArgs ? string.Format(format, formatArgs) : format);
            }
            return null!;
        });
        var profiler = new FrameProfilerUtil(_ => { });
        IServerWorldAccessor world = HighImpactBugFixRegressionTests.StubProxy<IServerWorldAccessor>.Create((method, _) => method.Name switch
        {
            "get_Logger" => logger,
            "get_FrameProfiler" => profiler,
            _ => null!,
        });
        ICoreServerAPI api = HighImpactBugFixRegressionTests.StubProxy<ICoreServerAPI>.Create((method, _) => method.Name == "get_World" ? world : null!);

        type.GetField("api", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(system, api);
        var queue = (ConcurrentQueue<PathfinderTask>)type.GetField("PathfinderTasks")!.GetValue(system)!;
        return (system, queue, errors);
    }

    private static List<PathfinderTask> Enqueue(ConcurrentQueue<PathfinderTask> queue, int count)
    {
        var box = new Cuboidf(0, 0, 0, 1, 1, 1);
        var tasks = new List<PathfinderTask>(count);
        for (int i = 0; i < count; i++)
        {
            var task = new PathfinderTask(new BlockPos(0, 0, 0), new BlockPos(i + 1, 0, 0), 0, 3, 1, box, 10, 0, EnumAICreatureType.Humanoid);
            tasks.Add(task);
            queue.Enqueue(task);
        }
        return tasks;
    }

    private sealed class PatchedEssentialsLoadContext : AssemblyLoadContext
    {
        private readonly string patchedPath;

        public PatchedEssentialsLoadContext(string patchedPath) : base(isCollectible: true)
        {
            this.patchedPath = patchedPath;
        }

        protected override Assembly? Load(AssemblyName assemblyName)
        {
            return string.Equals(assemblyName.Name, "VSEssentials", StringComparison.OrdinalIgnoreCase)
                ? LoadFromAssemblyPath(patchedPath)
                : null;
        }
    }
}
