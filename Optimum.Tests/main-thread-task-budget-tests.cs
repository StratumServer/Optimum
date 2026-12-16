using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Mono.Cecil;
using Vintagestory.API.Common;
using Vintagestory.API.Config;
using Xunit;

namespace Optimum.Tests;

[Collection("OptimumConfig")]
public class MainThreadTaskBudgetTests
{
    private static string RepoRoot()
    {
        return Path.GetFullPath(Path.Combine(
            Path.GetDirectoryName(PatchReader.FindRepositoryFile("Optimum.Patcher/Program.cs"))!,
            ".."));
    }

    private static Assembly? TryLoadDonorVintagestoryLib()
    {
        string repoRoot = RepoRoot();
        foreach (string config in new[] { "Release", "Debug" })
        {
            string candidate = Path.Combine(repoRoot, "build", "VintagestoryLib", "bin", config, "net10.0", "VintagestoryLib.dll");
            if (File.Exists(candidate))
            {
                return Assembly.LoadFrom(candidate);
            }
        }
        return null;
    }

    private static string? TryFindPatchedVintagestoryLib()
    {
        string repoRoot = RepoRoot();
        foreach (string config in new[] { "Release", "Debug" })
        {
            string candidate = Path.Combine(repoRoot, "build", "VintagestoryLib", "bin", config, "net10.0", "VintagestoryLib-patched.dll");
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }
        return null;
    }

    private sealed class ClientMainHarness
    {
        public object Instance { get; }
        private readonly Type clientMainType;
        private readonly Type screenManagerType;
        private readonly MethodInfo executeMethod;
        private readonly MethodInfo enqueueMttMethod;
        private readonly MethodInfo enqueueLaunchMethod;
        private readonly FieldInfo frameProfilerField;

        public ClientMainHarness(Assembly libAsm, bool inWorld)
        {
            clientMainType = libAsm.GetType("Vintagestory.Client.NoObf.ClientMain")!;
            screenManagerType = libAsm.GetType("Vintagestory.Client.ScreenManager")!;
            Type clientTaskType = libAsm.GetType("ClientTask")!;
            Type queueOfClientTask = typeof(Queue<>).MakeGenericType(clientTaskType);

            Instance = RuntimeHelpers.GetUninitializedObject(clientMainType);
            SetField("GameLaunchTasks", Activator.CreateInstance(queueOfClientTask)!);
            SetField("MainThreadTasks", Activator.CreateInstance(queueOfClientTask)!);
            SetField("MainThreadTasksLock", Activator.CreateInstance(typeof(Lock))!);
            SetField("reversedQueue", Activator.CreateInstance(queueOfClientTask)!);
            SetField("holdingQueue", Activator.CreateInstance(queueOfClientTask)!);
            SetField("BlocksReceivedAndLoaded", inWorld);
            SetField("Spawned", inWorld);
            var inWorldSw = new Stopwatch();
            if (inWorld)
            {
                inWorldSw.Start();
            }
            SetField("InWorldStopwatch", inWorldSw);
            SetField("IsPaused", false);
            SetField("exitToMainMenu", false);
            SetField("exitToDisconnectScreen", false);
            SetField("disposed", false);
            SetField("KillNextFrame", false);
            SetField("SuspendMainThreadTasks", false);

            executeMethod = clientMainType.GetMethod("ExecuteMainThreadTasks", new[] { typeof(float) })!;
            enqueueMttMethod = clientMainType.GetMethod("EnqueueMainThreadTask", new[] { typeof(Action), typeof(string) })!;
            enqueueLaunchMethod = clientMainType.GetMethod("EnqueueGameLaunchTask", new[] { typeof(Action), typeof(string) })!;
            frameProfilerField = screenManagerType.GetField("FrameProfiler", BindingFlags.Public | BindingFlags.Static)!;
        }

        public void SetField(string name, object value)
        {
            FieldInfo? field = clientMainType.GetField(name, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.NotNull(field);
            field!.SetValue(Instance, value);
        }

        public int GetQueueCount(string fieldName)
        {
            FieldInfo? field = clientMainType.GetField(fieldName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.NotNull(field);
            var collection = (ICollection)field!.GetValue(Instance)!;
            return collection.Count;
        }

        public void Execute(float dt = 0.016f) => executeMethod.Invoke(Instance, new object[] { dt });
        public void EnqueueMainThreadTask(Action action, string code) => enqueueMttMethod.Invoke(Instance, new object[] { action, code });
        public void EnqueueGameLaunchTask(Action action, string code) => enqueueLaunchMethod.Invoke(Instance, new object[] { action, code });

        public object? SwapFrameProfiler(object? next)
        {
            object? prev = frameProfilerField.GetValue(null);
            frameProfilerField.SetValue(null, next);
            return prev;
        }
    }

    private static void BusyWaitMs(double ms)
    {
        long target = Stopwatch.GetTimestamp() + (long)(ms * Stopwatch.Frequency / 1000.0);
        while (Stopwatch.GetTimestamp() < target)
        {
            Thread.SpinWait(64);
        }
    }

    private static void WithTestClient(bool inWorld, Action<ClientMainHarness> body)
    {
        Assembly? libAsm = TryLoadDonorVintagestoryLib();
        if (libAsm == null)
        {
            return;
        }

        bool prevMttEnabled = OptimumConfig.MainThreadTaskBudgetEnabled;
        int prevMttMs = OptimumConfig.MainThreadTaskBudgetMs;
        bool prevLaunchEnabled = OptimumConfig.LaunchTaskBudgetEnabled;
        int prevLaunchMs = OptimumConfig.LaunchTaskBudgetMs;

        var harness = new ClientMainHarness(libAsm, inWorld);
        object? prevProfiler = harness.SwapFrameProfiler(new FrameProfilerUtil(_ => { }) { Enabled = false });
        OptimumDiagnostics.ResetGameLaunchTasks();
        OptimumDiagnostics.ResetMainThreadTasks();
        try
        {
            body(harness);
        }
        finally
        {
            harness.SwapFrameProfiler(prevProfiler);
            OptimumConfig.MainThreadTaskBudgetEnabled = prevMttEnabled;
            OptimumConfig.MainThreadTaskBudgetMs = prevMttMs;
            OptimumConfig.LaunchTaskBudgetEnabled = prevLaunchEnabled;
            OptimumConfig.LaunchTaskBudgetMs = prevLaunchMs;
            OptimumDiagnostics.ResetGameLaunchTasks();
            OptimumDiagnostics.ResetMainThreadTasks();
        }
    }

    [Fact]
    public void InWorldBudgetDefersWorkAndPreservesStrictFifoWithConcurrentProducers()
    {
        WithTestClient(inWorld: true, client =>
        {
            OptimumConfig.MainThreadTaskBudgetEnabled = true;
            OptimumConfig.MainThreadTaskBudgetMs = 2;

            var executed = new List<int>(30);
            for (int i = 0; i < 15; i++)
            {
                int id = i;
                client.EnqueueMainThreadTask(() =>
                {
                    BusyWaitMs(1.2);
                    executed.Add(id);
                }, "initial-" + id);
            }

            client.Execute();
            int afterFrame1 = executed.Count;
            Assert.True(afterFrame1 >= 1 && afterFrame1 < 15,
                $"Expected partial budgeted drain on frame 1, got {afterFrame1}/15");

            using var workerStarted = new ManualResetEventSlim(false);
            var worker = new Thread(() =>
            {
                workerStarted.Set();
                for (int i = 15; i < 30; i++)
                {
                    int id = i;
                    client.EnqueueMainThreadTask(() =>
                    {
                        BusyWaitMs(0.5);
                        executed.Add(id);
                    }, "worker-" + id);
                    Thread.Yield();
                }
            });
            worker.Start();
            workerStarted.Wait();

            int guardFrames = 0;
            while ((executed.Count < 30 || worker.IsAlive) && guardFrames < 100)
            {
                client.Execute();
                guardFrames++;
            }
            worker.Join(TimeSpan.FromSeconds(5));
            while (executed.Count < 30 && guardFrames < 150)
            {
                client.Execute();
                guardFrames++;
            }

            Assert.Equal(Enumerable.Range(0, 30).ToArray(), executed.ToArray());

            string summary = OptimumDiagnostics.GetMainThreadTaskSummary();
            Assert.Contains("tasks=30", summary);
            Assert.DoesNotContain("deferredFrames=0", summary);
        });
    }

    [Fact]
    public void SingleOversizedTaskAlwaysMakesForwardProgress()
    {
        WithTestClient(inWorld: true, client =>
        {
            OptimumConfig.MainThreadTaskBudgetEnabled = true;
            OptimumConfig.MainThreadTaskBudgetMs = 1;

            var executed = new List<string>();
            client.EnqueueMainThreadTask(() =>
            {
                BusyWaitMs(5.0);
                executed.Add("heavy");
            }, "heavy");
            client.EnqueueMainThreadTask(() => executed.Add("second"), "second");

            client.Execute();
            Assert.Equal(new[] { "heavy" }, executed);

            client.Execute();
            Assert.Equal(new[] { "heavy", "second" }, executed);
        });
    }

    [Theory]
    [InlineData("loading")]
    [InlineData("unspawned")]
    [InlineData("beforeLevelFinalize")]
    [InlineData("paused")]
    [InlineData("exitToMainMenu")]
    [InlineData("exitToDisconnectScreen")]
    [InlineData("disabled")]
    public void BudgetIsBypassedDuringNonActiveGameplayStates(string mode)
    {
        WithTestClient(inWorld: true, client =>
        {
            OptimumConfig.MainThreadTaskBudgetEnabled = mode != "disabled";
            OptimumConfig.MainThreadTaskBudgetMs = 1;

            switch (mode)
            {
                case "loading": client.SetField("BlocksReceivedAndLoaded", false); break;
                case "unspawned": client.SetField("Spawned", false); break;
                case "beforeLevelFinalize": client.SetField("InWorldStopwatch", new Stopwatch()); break;
                case "paused": client.SetField("IsPaused", true); break;
                case "exitToMainMenu": client.SetField("exitToMainMenu", true); break;
                case "exitToDisconnectScreen": client.SetField("exitToDisconnectScreen", true); break;
            }

            int ran = 0;
            for (int i = 0; i < 4; i++)
            {
                client.EnqueueMainThreadTask(() =>
                {
                    BusyWaitMs(1.2);
                    ran++;
                }, "bypass-" + i);
            }

            client.Execute();
            Assert.Equal(4, ran);
        });
    }

    [Fact]
    public void JoinBatchDrainsPlayerDataAndLevelFinalizeTogetherBeforeBudgetActivates()
    {
        WithTestClient(inWorld: false, client =>
        {
            OptimumConfig.MainThreadTaskBudgetEnabled = true;
            OptimumConfig.MainThreadTaskBudgetMs = 1;
            client.SetField("BlocksReceivedAndLoaded", true);
            var sw = new Stopwatch();
            client.SetField("InWorldStopwatch", sw);

            var ran = new List<string>();
            client.EnqueueMainThreadTask(() =>
            {
                BusyWaitMs(3.0);
                client.SetField("Spawned", true);
                ran.Add("playerData");
            }, "readpacket41");
            client.EnqueueMainThreadTask(() =>
            {
                BusyWaitMs(3.0);
                sw.Start();
                ran.Add("levelFinalize");
            }, "readpacket45");
            client.EnqueueMainThreadTask(() =>
            {
                ran.Add("postFinalizeJoinTask");
            }, "readpacket46");

            // Entire join batch must drain in the same frame even though Spawned flips mid-batch.
            client.Execute();
            Assert.Equal(new[] { "playerData", "levelFinalize", "postFinalizeJoinTask" }, ran);

            // Next frame is active in-world: budget must now defer excess tasks.
            int activeRan = 0;
            for (int i = 0; i < 5; i++)
            {
                client.EnqueueMainThreadTask(() =>
                {
                    BusyWaitMs(1.5);
                    activeRan++;
                }, "active-" + i);
            }
            client.Execute();
            Assert.True(activeRan >= 1 && activeRan < 5,
                $"Expected active in-world budget to defer after LevelFinalize, got {activeRan}/5");
        });
    }

    [Fact]
    public void MidLoopDisposeStopsImmediatelyAndClearsRemainingTasks()
    {
        WithTestClient(inWorld: true, client =>
        {
            OptimumConfig.MainThreadTaskBudgetEnabled = true;
            OptimumConfig.MainThreadTaskBudgetMs = 4;

            var ran = new List<string>();
            client.EnqueueMainThreadTask(() =>
            {
                ran.Add("disconnect");
                client.SetField("disposed", true);
                client.SetField("exitToDisconnectScreen", true);
            }, "disconnect");
            client.EnqueueMainThreadTask(() => ran.Add("should-not-run"), "stale");

            client.Execute();
            Assert.Equal(new[] { "disconnect" }, ran);
            Assert.Equal(0, client.GetQueueCount("reversedQueue"));
        });
    }

    [Fact]
    public void MidLoopSuspendRequeuesRemainingTasksAheadOfNewArrivalsInFifoOrder()
    {
        WithTestClient(inWorld: true, client =>
        {
            OptimumConfig.MainThreadTaskBudgetEnabled = true;
            OptimumConfig.MainThreadTaskBudgetMs = 50;

            var ran = new List<int>();
            client.EnqueueMainThreadTask(() =>
            {
                ran.Add(1);
                client.SetField("SuspendMainThreadTasks", true);
                client.EnqueueMainThreadTask(() => ran.Add(4), "t4");
            }, "t1");
            client.EnqueueMainThreadTask(() => ran.Add(2), "t2");
            client.EnqueueMainThreadTask(() => ran.Add(3), "t3");

            client.Execute();
            Assert.Equal(new[] { 1 }, ran);
            Assert.Equal(0, client.GetQueueCount("reversedQueue"));
            Assert.Equal(3, client.GetQueueCount("MainThreadTasks"));

            client.SetField("SuspendMainThreadTasks", false);
            client.Execute();
            Assert.Equal(new[] { 1, 2, 3, 4 }, ran);
        });
    }

    [Fact]
    public void DefaultConfigDrainsWorldJoinBurstWithoutDeferringAcrossFrames()
    {
        WithTestClient(inWorld: true, client =>
        {
            var defaults = new OptimumConfigData();
            OptimumConfig.MainThreadTaskBudgetEnabled = defaults.MainThreadTaskBudgetEnabled;
            OptimumConfig.MainThreadTaskBudgetMs = defaults.MainThreadTaskBudgetMs;

            var ran = new List<string>();
            client.EnqueueMainThreadTask(() => { BusyWaitMs(2.0); ran.Add("loadchunk-1"); }, "loadchunk");
            client.EnqueueMainThreadTask(() => { BusyWaitMs(2.0); ran.Add("createnewatlas"); }, "createnewatlas");
            client.EnqueueMainThreadTask(() => { BusyWaitMs(2.0); ran.Add("setblocksminimal"); }, "setblocksminimal");
            client.EnqueueMainThreadTask(() => { BusyWaitMs(2.0); ran.Add("loadchunk-2"); }, "loadchunk");

            client.Execute();
            Assert.Equal(new[] { "loadchunk-1", "createnewatlas", "setblocksminimal", "loadchunk-2" }, ran);
            Assert.Equal(0, client.GetQueueCount("reversedQueue"));
            Assert.Contains("deferredFrames=0", OptimumDiagnostics.GetMainThreadTaskSummary());
        });
    }

    [Fact]
    public void ExceptionAfterSuspendOrDisposeStillRestoresQueueInvariants()
    {
        WithTestClient(inWorld: true, client =>
        {
            OptimumConfig.MainThreadTaskBudgetEnabled = true;
            OptimumConfig.MainThreadTaskBudgetMs = 50;

            var ran = new List<string>();
            client.EnqueueMainThreadTask(() =>
            {
                ran.Add("throws-after-suspend");
                client.SetField("SuspendMainThreadTasks", true);
                client.EnqueueMainThreadTask(() => ran.Add("arrived-later"), "later");
                throw new InvalidOperationException("boom");
            }, "first");
            client.EnqueueMainThreadTask(() => ran.Add("remaining"), "second");

            Assert.Throws<TargetInvocationException>(() => client.Execute());
            Assert.Equal(0, client.GetQueueCount("reversedQueue"));
            Assert.Equal(2, client.GetQueueCount("MainThreadTasks"));

            client.SetField("SuspendMainThreadTasks", false);
            client.Execute();
            Assert.Equal(new[] { "throws-after-suspend", "remaining", "arrived-later" }, ran);
        });

        WithTestClient(inWorld: true, client =>
        {
            OptimumConfig.MainThreadTaskBudgetEnabled = true;
            OptimumConfig.MainThreadTaskBudgetMs = 50;

            client.EnqueueMainThreadTask(() =>
            {
                client.SetField("disposed", true);
                throw new InvalidOperationException("boom-dispose");
            }, "first");
            client.EnqueueMainThreadTask(() => { }, "stale");

            Assert.Throws<TargetInvocationException>(() => client.Execute());
            Assert.Equal(0, client.GetQueueCount("reversedQueue"));
        });
    }

    [Fact]
    public void GameLaunchTasksCoalesceFastChainYieldOnSelfPollingAndAttributeMaxCode()
    {
        WithTestClient(inWorld: false, client =>
        {
            OptimumConfig.LaunchTaskBudgetEnabled = true;
            OptimumConfig.LaunchTaskBudgetMs = 50;

            var ran = new List<string>();
            int pollCalls = 0;

            void PollUntilReady()
            {
                pollCalls++;
                ran.Add("poll-" + pollCalls);
                if (pollCalls < 3)
                {
                    client.EnqueueGameLaunchTask(new Action(PollUntilReady), "BlockTesselation");
                }
            }

            client.EnqueueGameLaunchTask(() =>
            {
                ran.Add("step9");
                client.EnqueueGameLaunchTask(() =>
                {
                    BusyWaitMs(4.0);
                    ran.Add("step10-heavy");
                    client.EnqueueGameLaunchTask(PollUntilReady, "blockTesselation");
                }, "slowLaunchStage");
            }, "step9");

            client.Execute();
            Assert.Equal(new[] { "step9", "step10-heavy", "poll-1" }, ran);
            Assert.Equal(1, pollCalls);

            client.Execute();
            Assert.Equal(2, pollCalls);

            client.Execute();
            Assert.Equal(3, pollCalls);
            Assert.Equal(0, client.GetQueueCount("GameLaunchTasks"));

            string summary = OptimumDiagnostics.GetGameLaunchTaskSummary();
            Assert.Contains("frames=3", summary);
            Assert.Contains("tasks=5", summary);
            Assert.Contains("maxCode=slowLaunchStage", summary);
        });
    }

    [Fact]
    public void LaunchTaskDiagnosticsFallbackAndResetMaxCode()
    {
        OptimumDiagnostics.ResetGameLaunchTasks();
        try
        {
            Assert.Contains("maxCode=none", OptimumDiagnostics.GetGameLaunchTaskSummary());

            OptimumDiagnostics.RecordGameLaunchTaskFrame();
            OptimumDiagnostics.RecordGameLaunchTask(1000, 2);
            Assert.Contains("maxCode=unknown", OptimumDiagnostics.GetGameLaunchTaskSummary());

            OptimumDiagnostics.RecordGameLaunchTask(5000, 1, "HandleServerAssets_Step11");
            Assert.Contains("maxCode=HandleServerAssets_Step11", OptimumDiagnostics.GetGameLaunchTaskSummary());

            OptimumDiagnostics.RecordGameLaunchTask(2000, 1, "shortTask");
            Assert.Contains("maxCode=HandleServerAssets_Step11", OptimumDiagnostics.GetGameLaunchTaskSummary());

            OptimumDiagnostics.ResetGameLaunchTasks();
            Assert.Contains("maxCode=none", OptimumDiagnostics.GetGameLaunchTaskSummary());
        }
        finally
        {
            OptimumDiagnostics.ResetGameLaunchTasks();
        }
    }

    [Fact]
    public void ConfigLoadClampsLaunchAndMainThreadTaskBudgets()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "optimum-mtt-cfg-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempDir, "ModConfig"));
        string cfgPath = Path.Combine(tempDir, "ModConfig", "optimum.json");
        string backupPath = Path.Combine(tempDir, "ModConfig", "optimum.backup.json");
        OptimumConfig.SetDataPath(tempDir);
        OptimumConfig.Save();
        File.Copy(cfgPath, backupPath, overwrite: true);
        try
        {
            File.WriteAllText(cfgPath, """
                {
                  "LaunchTaskBudgetEnabled": false,
                  "LaunchTaskBudgetMs": 9999,
                  "MainThreadTaskBudgetEnabled": false,
                  "MainThreadTaskBudgetMs": -5
                }
                """);

            OptimumConfig.Load();
            Assert.False(OptimumConfig.LaunchTaskBudgetEnabled);
            Assert.Equal(OptimumConfig.MaxLaunchTaskBudgetMs, OptimumConfig.LaunchTaskBudgetMs);
            Assert.False(OptimumConfig.MainThreadTaskBudgetEnabled);
            Assert.Equal(OptimumConfig.MinMainThreadTaskBudgetMs, OptimumConfig.MainThreadTaskBudgetMs);

            File.WriteAllText(cfgPath, """
                {
                  "ConfigVersion": 1,
                  "LaunchTaskBudgetEnabled": true,
                  "LaunchTaskBudgetMs": 0,
                  "MainThreadTaskBudgetEnabled": true,
                  "MainThreadTaskBudgetMs": 999
                }
                """);
            OptimumConfig.Load();
            Assert.True(OptimumConfig.LaunchTaskBudgetEnabled);
            Assert.Equal(OptimumConfig.MinLaunchTaskBudgetMs, OptimumConfig.LaunchTaskBudgetMs);
            Assert.True(OptimumConfig.MainThreadTaskBudgetEnabled);
            Assert.Equal(OptimumConfig.MaxMainThreadTaskBudgetMs, OptimumConfig.MainThreadTaskBudgetMs);
        }
        finally
        {
            File.Copy(backupPath, cfgPath, overwrite: true);
            OptimumConfig.Load();
            OptimumConfig.SetDataPath(null!);
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void LegacyConfigWithoutConfigVersionMigratesMainThreadTaskBudgetToDisabledOnce()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "optimum-mtt-migrate-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(tempDir, "ModConfig"));
        string cfgPath = Path.Combine(tempDir, "ModConfig", "optimum.json");
        bool origMtt = OptimumConfig.MainThreadTaskBudgetEnabled;
        int origMttMs = OptimumConfig.MainThreadTaskBudgetMs;
        int origCfgVer = OptimumConfig.ConfigVersion;
        try
        {
            OptimumConfig.SetDataPath(tempDir);

            // Simulate an existing v0.4.7 / v0.4.8 optimum.json without ConfigVersion
            // where MainThreadTaskBudgetEnabled was persisted as true by default.
            File.WriteAllText(cfgPath, """
                {
                  "LaunchTaskBudgetEnabled": true,
                  "LaunchTaskBudgetMs": 12,
                  "MainThreadTaskBudgetEnabled": true,
                  "MainThreadTaskBudgetMs": 4
                }
                """);

            OptimumConfig.Load();
            Assert.False(OptimumConfig.MainThreadTaskBudgetEnabled);
            Assert.Equal(OptimumConfig.CurrentConfigVersion, OptimumConfig.ConfigVersion);

            string migratedJson = File.ReadAllText(cfgPath);
            Assert.Contains("\"ConfigVersion\": 1", migratedJson, StringComparison.Ordinal);
            Assert.Contains("\"MainThreadTaskBudgetEnabled\": false", migratedJson, StringComparison.Ordinal);

            // Once migrated (ConfigVersion >= 1), explicitly opting back in must stick.
            File.WriteAllText(cfgPath, migratedJson.Replace(
                "\"MainThreadTaskBudgetEnabled\": false",
                "\"MainThreadTaskBudgetEnabled\": true",
                StringComparison.Ordinal));
            OptimumConfig.Load();
            Assert.True(OptimumConfig.MainThreadTaskBudgetEnabled);
            Assert.Equal(OptimumConfig.CurrentConfigVersion, OptimumConfig.ConfigVersion);
        }
        finally
        {
            OptimumConfig.SetDataPath(null!);
            OptimumConfig.MainThreadTaskBudgetEnabled = origMtt;
            OptimumConfig.MainThreadTaskBudgetMs = origMttMs;
            OptimumConfig.ConfigVersion = origCfgVer;
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void ShippedPatchedClientMainContainsBudgetAndLockedLaunchTasks()
    {
        string? patchedPath = TryFindPatchedVintagestoryLib();
        if (patchedPath == null)
        {
            return;
        }

        using var asm = AssemblyDefinition.ReadAssembly(patchedPath);
        TypeDefinition? clientMain = asm.MainModule.GetType("Vintagestory.Client.NoObf.ClientMain");
        Assert.NotNull(clientMain);

        MethodDefinition? exec = clientMain!.Methods.SingleOrDefault(
            m => m.Name == "ExecuteMainThreadTasks" && m.Parameters.Count == 1);
        Assert.NotNull(exec);

        var execCalls = exec!.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).FullName)
            .ToList();

        Assert.Contains(execCalls, c => c.Contains("OptimumDiagnostics::RecordMainThreadTaskFrame("));
        Assert.Contains(execCalls, c => c.Contains("OptimumDiagnostics::RecordGameLaunchTask(System.Int64,System.Int32,System.String)"));
        Assert.Contains(execCalls, c => c.Contains("System.Threading.Monitor::Enter("));

        MethodDefinition? enqueueLaunch = clientMain.Methods.SingleOrDefault(
            m => m.Name == "EnqueueGameLaunchTask" && m.Parameters.Count == 2);
        Assert.NotNull(enqueueLaunch);

        var enqueueCalls = enqueueLaunch!.Body.Instructions
            .Where(i => i.Operand is MethodReference)
            .Select(i => ((MethodReference)i.Operand).FullName)
            .ToList();
        Assert.Contains(enqueueCalls, c => c.Contains("System.Threading.Monitor::Enter("));
    }
}
